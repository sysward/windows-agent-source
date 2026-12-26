// Package manifest binds the second signature to the exact RSA-signed bytes.
package manifest

import (
	"bytes"
	"crypto/mldsa"
	"encoding/base64"
	"encoding/json"
	"errors"
	"regexp"
	"strings"
)

type Release struct {
	Version string `json:"version"`
	SHA256  string `json:"sha256"`
	Channel string `json:"channel"`
}

func (r Release) Encode() ([]byte, error) {
	if !regexp.MustCompile(`^[0-9]+\.[0-9]+\.[0-9]+$`).MatchString(r.Version) ||
		!regexp.MustCompile(`^[0-9a-f]{64}$`).MatchString(r.SHA256) ||
		(r.Channel != "stable" && r.Channel != "canary") {
		return nil, errors.New("expected a Windows version, ZIP digest and release channel")
	}
	return json.Marshal(r)
}

func Message(raw []byte) ([]byte, error) {
	var r Release
	if err := json.Unmarshal(raw, &r); err != nil {
		return nil, errors.New("invalid manifest")
	}
	canonical, err := r.Encode()
	if err != nil || !bytes.Equal(raw, canonical) {
		return nil, errors.New("unexpected Windows manifest bytes")
	}
	return append([]byte("SysWard Windows manifest v1\x00"), raw...), nil
}

func Public(data []byte) (*mldsa.PublicKey, error) {
	encoded := strings.TrimSuffix(strings.TrimSuffix(string(data), "\n"), "\r")
	raw, err := base64.StdEncoding.Strict().DecodeString(encoded)
	if err != nil || base64.StdEncoding.EncodeToString(raw) != encoded {
		return nil, errors.New("invalid ML-DSA-65 public key")
	}
	return mldsa.NewPublicKey(mldsa.MLDSA65(), raw)
}

func Verify(key *mldsa.PublicKey, raw, sig []byte) error {
	message, err := Message(raw)
	if err != nil {
		return err
	}
	return mldsa.Verify(key, message, sig, nil)
}
