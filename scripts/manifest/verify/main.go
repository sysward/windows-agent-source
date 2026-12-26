// This is the only executable shipped with enrolled Windows installers.
package main

import (
	"fmt"
	"io"
	"os"

	"github.com/sysward/windows-agent-source/manifest"
)

func read(path string) []byte {
	f, err := os.Open(path)
	if err != nil {
		return nil
	}
	defer f.Close()
	data, err := io.ReadAll(io.LimitReader(f, 4097))
	if err != nil || len(data) > 4096 {
		return nil
	}
	return data
}

func main() {
	if len(os.Args) != 2 && len(os.Args) != 4 {
		os.Exit(2)
	}
	key, err := manifest.Public(read(os.Args[1]))
	if err != nil {
		os.Exit(1)
	}
	if len(os.Args) == 2 {
		fmt.Println("ML-DSA-65 key")
		return
	}
	if manifest.Verify(key, read(os.Args[2]), read(os.Args[3])) != nil {
		os.Exit(1)
	}
	fmt.Println("ML-DSA-65 verified")
}
