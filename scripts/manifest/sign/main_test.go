package main

import (
	"bytes"
	"crypto/rand"
	"encoding/base64"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"

	"github.com/sysward/windows-agent-source/manifest"
)

func TestOperator(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("offline signer uses POSIX file permissions")
	}
	path := filepath.Join(t.TempDir(), "seed")
	seed := make([]byte, 32)
	if _, err := rand.Read(seed); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, seed, 0600); err != nil {
		t.Fatal(err)
	}
	var out bytes.Buffer
	if err := run([]string{"-seed", path, "-public"}, &out); err != nil {
		t.Fatal(err)
	}
	pub, err := manifest.Public(out.Bytes())
	if err != nil {
		t.Fatal(err)
	}
	r := manifest.Release{Version: "1.0.8", SHA256: strings.Repeat("d", 64), Channel: "canary"}
	args := []string{"-seed", path, "-version", r.Version, "-sha256", r.SHA256, "-channel", r.Channel}
	out.Reset()
	if err := run(args, &out); err != nil {
		t.Fatal(err)
	}
	sig, err := base64.StdEncoding.DecodeString(out.String())
	if err != nil {
		t.Fatal(err)
	}
	raw, err := r.Encode()
	if err != nil || manifest.Verify(pub, raw, sig) != nil {
		t.Fatal("invalid signer output")
	}
	out.Reset()
	if err := run(append(args, "-public"), &out); err == nil || out.Len() != 0 {
		t.Fatal("ambiguous command accepted")
	}
	if err := os.Chmod(path, 0644); err != nil {
		t.Fatal(err)
	}
	if err := run(args, &out); err == nil || out.Len() != 0 {
		t.Fatal("world-readable seed accepted")
	}
}
