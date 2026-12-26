// Command sign is for an offline operator. It never enters an installer.
package main

import (
	"crypto"
	"crypto/mldsa"
	"crypto/rand"
	"encoding/base64"
	"errors"
	"flag"
	"fmt"
	"io"
	"os"

	"github.com/sysward/windows-agent-source/manifest"
)

func run() error {
	seedPath := flag.String("seed", "", "private 32-byte seed file on the offline signer")
	public := flag.Bool("public", false, "export the public key only")
	var r manifest.Release
	flag.StringVar(&r.Version, "version", "", "approved release version")
	flag.StringVar(&r.SHA256, "sha256", "", "approved ZIP digest")
	flag.StringVar(&r.Channel, "channel", "", "canary or stable")
	flag.Parse()
	if flag.NArg() != 0 || (*public && r != (manifest.Release{})) {
		return errors.New("select either public export or release signing")
	}
	f, err := os.Open(*seedPath)
	if err != nil {
		return errors.New("cannot read signing seed")
	}
	defer f.Close()
	st, err := f.Stat()
	if err != nil || !st.Mode().IsRegular() || st.Mode().Perm()&0077 != 0 || st.Size() != 32 {
		return errors.New("use a private 32-byte file with owner-only access")
	}
	seed, err := io.ReadAll(io.LimitReader(f, 33))
	if err != nil || len(seed) != 32 {
		return errors.New("invalid signing seed")
	}
	key, err := mldsa.NewPrivateKey(mldsa.MLDSA65(), seed)
	if err != nil {
		return err
	}
	if *public {
		fmt.Println(base64.StdEncoding.EncodeToString(key.PublicKey().Bytes()))
		return nil
	}
	raw, err := r.Encode()
	if err != nil {
		return err
	}
	message, err := manifest.Message(raw)
	if err != nil {
		return err
	}
	sig, err := key.Sign(rand.Reader, message, crypto.Hash(0))
	if err != nil || manifest.Verify(key.PublicKey(), raw, sig) != nil {
		return errors.New("signature failed validation")
	}
	fmt.Println(base64.StdEncoding.EncodeToString(sig))
	return nil
}

func main() {
	if err := run(); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}
