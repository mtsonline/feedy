// Feedy server: API, web app and background synchronisation in one program.
//
// Environment:
//
//	FEEDY_LISTEN         address to listen on (default ":8080")
//	FEEDY_DATA           folder for the server's own state (default "/data")
//	FEEDY_BASE_URL       public address, e.g. https://feedy.example.com (for notifications)
//	FEEDY_SETUP_CODE     code that is asked once to set the app password (default: random, printed at start)
//	FEEDY_TRUST_PROXY    "1": a reverse proxy in front sets X-Forwarded-For / X-Forwarded-Proto
//	FEEDY_ALLOW_PRIVATE  "1": feeds and article pages in private networks are allowed
//	FEEDY_REDIS_HOST, FEEDY_REDIS_PORT, FEEDY_REDIS_PASSWORD
//	                     first Redis connection (can be changed in the app's settings)
package main

import (
	"context"
	"errors"
	"log/slog"
	"net/http"
	"os"
	"os/signal"
	"strconv"
	"strings"
	"syscall"
	"time"

	"github.com/mtsonline/feedy/internal/data"
	"github.com/mtsonline/feedy/internal/server"
	"github.com/mtsonline/feedy/web"
)

var version = "dev"

func env(key, def string) string {
	if v := strings.TrimSpace(os.Getenv(key)); v != "" {
		return v
	}
	return def
}

// command runs the small maintenance commands (inside the container:
// docker compose exec app /feedy key "Windows-PC").
func command(file *data.File, args []string) int {
	switch {
	case args[0] == "key" && len(args) == 2 && strings.TrimSpace(args[1]) != "":
		key := "fdy_" + data.Token(32)
		k := data.APIKey{ID: data.Token(6), Name: strings.TrimSpace(args[1]), Hash: data.HashToken(key), Created: time.Now().Unix()}
		if err := file.Update(func(x *data.State) { x.Keys = append(x.Keys, k) }); err != nil {
			println("error:", err.Error())
			return 1
		}
		println("API key for \"" + k.Name + "\" (shown only now, keep it safe):")
		println(key)
		return 0
	case args[0] == "keys" && len(args) == 1:
		for _, k := range file.Read().Keys {
			println(k.ID, time.Unix(k.Created, 0).Format("2006-01-02"), k.Name)
		}
		return 0
	case args[0] == "revoke" && len(args) == 2:
		_ = file.Update(func(x *data.State) {
			out := x.Keys[:0:0]
			for _, k := range x.Keys {
				if k.ID != args[1] {
					out = append(out, k)
				}
			}
			x.Keys = out
			ses := x.Sessions[:0:0]
			for _, se := range x.Sessions {
				if se.Key != args[1] {
					ses = append(ses, se)
				}
			}
			x.Sessions = ses
		})
		return 0
	case args[0] == "reset-password" && len(args) == 1:
		// forgets the password and all logins; the next start prints a new setup code
		if err := file.Update(func(x *data.State) { x.PasswordHash, x.Sessions = "", nil }); err != nil {
			println("error:", err.Error())
			return 1
		}
		println("Password removed. Restart the server and use the setup code it prints.")
		return 0
	}
	println("usage: feedy [serve] | key NAME | keys | revoke ID | reset-password | version")
	return 2
}

func main() {
	slog.SetDefault(slog.New(slog.NewTextHandler(os.Stderr, nil)))
	if len(os.Args) > 1 && os.Args[1] == "version" {
		println(version)
		return
	}
	file, err := data.Open(env("FEEDY_DATA", "/data"))
	if err != nil {
		slog.Error("cannot open the data folder", "err", err)
		os.Exit(1)
	}
	if len(os.Args) > 1 && os.Args[1] != "serve" {
		os.Exit(command(file, os.Args[1:]))
	}
	st := file.Read()
	if host := env("FEEDY_REDIS_HOST", ""); host != "" && st.Redis.Host == "" {
		port, _ := strconv.Atoi(env("FEEDY_REDIS_PORT", "6379"))
		if err := file.Update(func(x *data.State) {
			x.Redis = data.Redis{Host: host, Port: port, Password: os.Getenv("FEEDY_REDIS_PASSWORD")}
		}); err != nil {
			slog.Error("cannot save settings", "err", err)
			os.Exit(1)
		}
	}
	code := env("FEEDY_SETUP_CODE", "")
	if st.PasswordHash == "" {
		if code == "" {
			code = data.Token(9)
		}
		// printed only until the password is set; it is useless afterwards
		slog.Info("FIRST START: open the app and enter this setup code to choose your password", "setup_code", code)
	}
	srv := server.New(server.Options{Version: version, Data: file, Static: web.Public(), SetupCode: code,
		AllowPrivate: os.Getenv("FEEDY_ALLOW_PRIVATE") == "1", TrustProxy: os.Getenv("FEEDY_TRUST_PROXY") == "1", BaseURL: env("FEEDY_BASE_URL", "")})

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	go srv.Run(ctx)
	hs := &http.Server{Addr: env("FEEDY_LISTEN", ":8080"), Handler: srv, ReadHeaderTimeout: 10 * time.Second, ReadTimeout: 60 * time.Second,
		WriteTimeout: 120 * time.Second, IdleTimeout: 120 * time.Second, MaxHeaderBytes: 64 << 10}
	go func() {
		<-ctx.Done()
		c, cancel := context.WithTimeout(context.Background(), 10*time.Second)
		defer cancel()
		_ = hs.Shutdown(c)
	}()
	slog.Info("feedy listening", "addr", hs.Addr, "version", version)
	if err := hs.ListenAndServe(); err != nil && !errors.Is(err, http.ErrServerClosed) {
		slog.Error("server stopped", "err", err)
		os.Exit(1)
	}
}
