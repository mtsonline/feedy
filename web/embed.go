// Package web holds the web app (PWA), embedded into the program.
package web

import (
	"embed"
	"io/fs"
)

//go:embed public
var files embed.FS

// Public is the folder that is served at "/".
func Public() fs.FS {
	sub, err := fs.Sub(files, "public")
	if err != nil {
		panic(err)
	}
	return sub
}
