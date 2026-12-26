package manifest

import (
	"bytes"
	"crypto"
	"crypto/mldsa"
	"crypto/rand"
	"encoding/base64"
	"flag"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

var fixture = flag.String("fixture", "", "directory for public Windows test files")

func TestRelease(t *testing.T) {
	k, err := mldsa.GenerateKey(mldsa.MLDSA65())
	if err != nil {
		t.Fatal(err)
	}
	pub := []byte(base64.StdEncoding.EncodeToString(k.PublicKey().Bytes()) + "\r\n")
	pk, err := Public(pub)
	if err != nil {
		t.Fatal(err)
	}
	r := Release{"1.2.3", strings.Repeat("a", 64), "stable"}
	raw, err := r.Encode()
	if err != nil || string(raw) != `{"version":"1.2.3","sha256":"`+r.SHA256+`","channel":"stable"}` {
		t.Fatal("manifest differs from KMS publisher")
	}
	msg, err := Message(raw)
	if err != nil {
		t.Fatal(err)
	}
	sig, err := k.Sign(rand.Reader, msg, crypto.Hash(0))
	if err != nil || Verify(pk, raw, sig) != nil {
		t.Fatal("valid signature rejected")
	}
	for _, changed := range [][]byte{
		bytes.Replace(raw, []byte("stable"), []byte("canary"), 1),
		bytes.Replace(raw, []byte("1.2.3"), []byte("1.2.4"), 1),
		bytes.Replace(raw, []byte("aaaa"), []byte("bbbb"), 1),
		append(bytes.Clone(raw), '\n'), nil,
	} {
		if Verify(pk, changed, sig) == nil {
			t.Fatal("accepted changed manifest")
		}
	}
	if Verify(pk, raw, sig[1:]) == nil {
		t.Fatal("accepted short signature")
	}
	if _, err := Public([]byte("unenrolled")); err == nil {
		t.Fatal("accepted enrollment marker as a key")
	}
	if *fixture != "" {
		for name, data := range map[string][]byte{"manifest-key.txt": pub, "manifest.json": raw, "manifest.mldsa": sig} {
			if err := os.WriteFile(filepath.Join(*fixture, name), data, 0600); err != nil {
				t.Fatal(err)
			}
		}
	}
}
