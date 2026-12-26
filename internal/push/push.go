// Package push sends notifications to browsers (Web Push: RFC 8030, message
// encryption RFC 8291, server identification VAPID RFC 8292). The crypto in
// crypto.go comes from Tickytally (github.com/mtsonline/tickytally, Apache-2.0).
package push

import (
	"bytes"
	"context"
	"crypto/ecdsa"
	"crypto/rand"
	"encoding/json"
	"errors"
	"log/slog"
	"net/http"
	"net/url"
	"strings"
	"time"

	"github.com/mtsonline/feedy/internal/data"
)

const maxDevices = 20

// pushHosts are the push services of the browsers. Only their addresses are
// accepted as endpoints, so the server never sends requests elsewhere (SSRF).
var pushHosts = []string{
	"fcm.googleapis.com",                // Chrome, Edge on Android, Samsung, Opera
	"updates.push.services.mozilla.com", // Firefox
	".push.apple.com",                   // Safari, iPhone and iPad
	".notify.windows.com",               // Edge on Windows
}

func allowedEndpoint(raw string) bool {
	if len(raw) > 2000 {
		return false
	}
	u, err := url.Parse(raw)
	if err != nil || u.Scheme != "https" || u.User != nil || u.Port() != "" || u.Host == "" {
		return false
	}
	host := strings.ToLower(u.Hostname())
	for _, h := range pushHosts {
		if host == h || (strings.HasPrefix(h, ".") && strings.HasSuffix(host, h)) {
			return true
		}
	}
	return false
}

// Subscription is what the browser reports after the permission.
type Subscription struct {
	Endpoint string `json:"endpoint"`
	Keys     struct {
		P256dh string `json:"p256dh"`
		Auth   string `json:"auth"`
	} `json:"keys"`
}

// Service sends to all registered devices.
type Service struct {
	Data    *data.File
	Client  *http.Client
	Subject string            // contact for the push services (VAPID "sub")
	Allow   func(string) bool // tests only: replaces the host check
}

func (s *Service) allowed(endpoint string) bool {
	if s.Allow != nil {
		return s.Allow(endpoint)
	}
	return allowedEndpoint(endpoint)
}

func (s *Service) key() (*ecdsa.PrivateKey, string, error) {
	st := s.Data.Read()
	if st.VapidPrivate == "" {
		k, err := newKey()
		if err != nil {
			return nil, "", err
		}
		d, err := k.Bytes()
		if err != nil {
			return nil, "", err
		}
		p, err := k.PublicKey.Bytes()
		if err != nil {
			return nil, "", err
		}
		if err := s.Data.Update(func(x *data.State) {
			if x.VapidPrivate == "" { // the first one wins
				x.VapidPrivate, x.VapidPublic = b64.EncodeToString(d), b64.EncodeToString(p)
			}
		}); err != nil {
			return nil, "", err
		}
		st = s.Data.Read()
	}
	d, err := b64.DecodeString(st.VapidPrivate)
	if err != nil {
		return nil, "", err
	}
	k, err := parseKey(d)
	return k, st.VapidPublic, err
}

// PublicKey is the server key for the browser (applicationServerKey).
func (s *Service) PublicKey() (string, error) { _, p, err := s.key(); return p, err }

// Subscribe stores a device.
func (s *Service) Subscribe(sub Subscription) error {
	p, err1 := b64.DecodeString(strings.TrimRight(sub.Keys.P256dh, "="))
	a, err2 := b64.DecodeString(strings.TrimRight(sub.Keys.Auth, "="))
	if !s.allowed(sub.Endpoint) || err1 != nil || err2 != nil || len(p) != 65 || len(a) != 16 {
		return errors.New("push: bad subscription")
	}
	return s.Data.Update(func(x *data.State) {
		out := x.Subs[:0:0]
		for _, d := range x.Subs {
			if d.Endpoint != sub.Endpoint {
				out = append(out, d)
			}
		}
		out = append(out, data.Sub{Endpoint: sub.Endpoint, P256dh: b64.EncodeToString(p), Auth: b64.EncodeToString(a), Created: time.Now().Unix()})
		if len(out) > maxDevices {
			out = out[len(out)-maxDevices:] // the oldest goes first
		}
		x.Subs = out
	})
}

// Unsubscribe removes a device.
func (s *Service) Unsubscribe(endpoint string) error {
	return s.Data.Update(func(x *data.State) {
		out := x.Subs[:0:0]
		for _, d := range x.Subs {
			if d.Endpoint != endpoint {
				out = append(out, d)
			}
		}
		x.Subs = out
	})
}

// Status tells the number of devices and whether endpoint is one of them.
func (s *Service) Status(endpoint string) (n int, this bool) {
	for _, d := range s.Data.Read().Subs {
		n++
		this = this || d.Endpoint == endpoint
	}
	return
}

// Message is what the service worker shows.
type Message struct {
	Title string `json:"title"`
	Body  string `json:"body"`
	URL   string `json:"url"`
	Tag   string `json:"tag,omitempty"`
}

// Send delivers a message to all devices and forgets devices that are gone. It returns how many got it.
func (s *Service) Send(ctx context.Context, m Message) int {
	subs := s.Data.Read().Subs
	if len(subs) == 0 {
		return 0
	}
	key, _, err := s.key()
	if err != nil {
		slog.Warn("push: key", "err", err)
		return 0
	}
	if r := []rune(m.Body); len(r) > 300 {
		m.Body = string(r[:299]) + "…"
	}
	payload, _ := json.Marshal(m)
	sent := 0
	var gone []string
	for _, d := range subs {
		switch s.deliver(ctx, key, d, payload) {
		case 1:
			sent++
		case -1:
			gone = append(gone, d.Endpoint)
		}
	}
	for _, e := range gone {
		_ = s.Unsubscribe(e)
	}
	return sent
}

// deliver: 1 delivered, 0 not now, -1 the device is gone.
func (s *Service) deliver(ctx context.Context, key *ecdsa.PrivateKey, d data.Sub, payload []byte) int {
	if !s.allowed(d.Endpoint) {
		return -1
	}
	p, _ := b64.DecodeString(d.P256dh)
	a, _ := b64.DecodeString(d.Auth)
	body, err := encrypt(p, a, payload, rand.Reader)
	if err != nil {
		return -1
	}
	auth, err := vapid(d.Endpoint, s.Subject, key, time.Now())
	if err != nil {
		slog.Warn("push: vapid", "err", err)
		return 0
	}
	ctx, cancel := context.WithTimeout(ctx, 15*time.Second)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, http.MethodPost, d.Endpoint, bytes.NewReader(body))
	if err != nil {
		return -1
	}
	req.Header.Set("Authorization", auth)
	req.Header.Set("Content-Encoding", "aes128gcm")
	req.Header.Set("Content-Type", "application/octet-stream")
	req.Header.Set("TTL", "86400")
	req.Header.Set("Urgency", "normal")
	res, err := s.Client.Do(req)
	if err != nil {
		slog.Warn("push: not sent", "err", err)
		return 0
	}
	_ = res.Body.Close()
	switch {
	case res.StatusCode >= 200 && res.StatusCode < 300:
		return 1
	case res.StatusCode == http.StatusNotFound || res.StatusCode == http.StatusGone:
		return -1
	}
	slog.Warn("push: refused", "status", res.StatusCode)
	return 0
}
