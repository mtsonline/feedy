// Package redisx is a small Redis client (RESP2) with pipelining and no
// dependencies. Several commands travel in one round trip; one lock makes
// the connection safe for use from several goroutines.
package redisx

import (
	"bufio"
	"errors"
	"fmt"
	"io"
	"net"
	"strconv"
	"sync"
	"time"
)

// Error is an error reply of the server inside a pipeline.
type Error string

func (e Error) Error() string { return string(e) }

// ErrDown is returned while Redis cannot be reached.
var ErrDown = errors.New("redis: not reachable")

const maxBulk = 512 << 20

// Client is one persistent connection.
type Client struct {
	mu         sync.Mutex
	addr, pass string
	conn       net.Conn
	rd         *bufio.Reader
	retryAfter time.Time
	lastErr    string

	ConnectTimeout, IOTimeout, Backoff time.Duration
}

// New creates a client; nothing is connected yet.
func New(host string, port int, password string) *Client {
	return &Client{addr: net.JoinHostPort(host, strconv.Itoa(port)), pass: password,
		ConnectTimeout: 3 * time.Second, IOTimeout: 8 * time.Second, Backoff: 10 * time.Second}
}

// LastError is the last connection problem (never contains the password), "" when fine.
func (c *Client) LastError() string { c.mu.Lock(); defer c.mu.Unlock(); return c.lastErr }

// ResetBackoff lets the next call try to connect at once.
func (c *Client) ResetBackoff() { c.mu.Lock(); c.retryAfter = time.Time{}; c.mu.Unlock() }

// Close closes the connection.
func (c *Client) Close() { c.mu.Lock(); c.closeLocked(); c.mu.Unlock() }

func (c *Client) closeLocked() {
	if c.conn != nil {
		_ = c.conn.Close()
	}
	c.conn, c.rd = nil, nil
}

func (c *Client) connect() error {
	if c.conn != nil {
		return nil
	}
	conn, err := net.DialTimeout("tcp", c.addr, c.ConnectTimeout)
	if err != nil {
		return err
	}
	c.conn, c.rd = conn, bufio.NewReaderSize(conn, 64<<10)
	if c.pass != "" {
		r, err := c.exchange([][]string{{"AUTH", c.pass}})
		if err != nil {
			return err
		}
		if e, ok := r[0].(Error); ok {
			return authError{"Redis-Anmeldung abgelehnt: " + string(e)}
		}
	}
	return nil
}

type authError struct{ msg string }

func (e authError) Error() string { return e.msg }

func (c *Client) exchange(cmds [][]string) ([]any, error) {
	_ = c.conn.SetDeadline(time.Now().Add(c.IOTimeout + time.Duration(len(cmds))*time.Millisecond))
	buf := make([]byte, 0, 256)
	for _, args := range cmds {
		buf = append(buf, '*')
		buf = strconv.AppendInt(buf, int64(len(args)), 10)
		buf = append(buf, '\r', '\n')
		for _, a := range args {
			buf = append(buf, '$')
			buf = strconv.AppendInt(buf, int64(len(a)), 10)
			buf = append(buf, '\r', '\n')
			buf = append(buf, a...)
			buf = append(buf, '\r', '\n')
		}
	}
	if _, err := c.conn.Write(buf); err != nil {
		return nil, err
	}
	out := make([]any, len(cmds))
	for i := range cmds {
		_ = c.conn.SetReadDeadline(time.Now().Add(c.IOTimeout))
		r, err := c.read(0)
		if err != nil {
			return nil, err
		}
		out[i] = r
	}
	return out, nil
}

func (c *Client) line() (string, error) {
	s, err := c.rd.ReadString('\n')
	if err != nil {
		return "", err
	}
	if len(s) < 3 || s[len(s)-2] != '\r' {
		return "", errors.New("redis: bad reply line")
	}
	return s[:len(s)-2], nil
}

func (c *Client) read(depth int) (any, error) {
	if depth > 8 {
		return nil, errors.New("redis: reply nested too deep")
	}
	l, err := c.line()
	if err != nil {
		return nil, err
	}
	switch l[0] {
	case '+':
		return l[1:], nil
	case '-':
		return Error(l[1:]), nil
	case ':':
		return strconv.ParseInt(l[1:], 10, 64)
	case '$':
		n, err := strconv.Atoi(l[1:])
		if err != nil || n > maxBulk {
			return nil, errors.New("redis: bad bulk length")
		}
		if n < 0 {
			return nil, nil
		}
		b := make([]byte, n+2)
		if _, err := io.ReadFull(c.rd, b); err != nil {
			return nil, err
		}
		return string(b[:n]), nil
	case '*':
		n, err := strconv.Atoi(l[1:])
		if err != nil || n > 1<<26 {
			return nil, errors.New("redis: bad array length")
		}
		if n < 0 {
			return nil, nil
		}
		arr := make([]any, n)
		for i := range arr {
			if arr[i], err = c.read(depth + 1); err != nil {
				return nil, err
			}
		}
		return arr, nil
	}
	return nil, fmt.Errorf("redis: unknown reply type %q", l[0])
}

// Pipeline sends all commands in one round trip. Each reply is a string,
// int64, nil, []any or Error. The error is ErrDown while Redis is unreachable.
func (c *Client) Pipeline(cmds [][]string) ([]any, error) {
	if len(cmds) == 0 {
		return nil, nil
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if time.Now().Before(c.retryAfter) {
		return nil, ErrDown
	}
	for attempt := 0; ; attempt++ {
		wasConnected := c.conn != nil
		err := c.connect()
		if err == nil {
			var r []any
			if r, err = c.exchange(cmds); err == nil {
				c.lastErr = ""
				return r, nil
			}
		}
		c.closeLocked()
		_, isAuth := err.(authError)
		// a second try only helps when an old (maybe stale) connection broke
		if attempt == 1 || !wasConnected || isAuth {
			c.lastErr = err.Error()
			c.retryAfter = time.Now().Add(c.Backoff)
			return nil, ErrDown
		}
	}
}

// Do runs one command; an error reply becomes the error.
func (c *Client) Do(args ...string) (any, error) {
	r, err := c.Pipeline([][]string{args})
	if err != nil {
		return nil, err
	}
	if e, ok := r[0].(Error); ok {
		return nil, e
	}
	return r[0], nil
}

// Int reads an integer reply (also from a string); def when it is none.
func Int(v any, def int64) int64 {
	switch x := v.(type) {
	case int64:
		return x
	case string:
		if n, err := strconv.ParseInt(x, 10, 64); err == nil {
			return n
		}
	}
	return def
}

// Strings reads an array reply of strings.
func Strings(v any) []string {
	arr, _ := v.([]any)
	out := make([]string, 0, len(arr))
	for _, x := range arr {
		if s, ok := x.(string); ok {
			out = append(out, s)
		}
	}
	return out
}
