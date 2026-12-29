package main

import (
	"crypto/sha256"
	"errors"
	"io"
	"os"
	"time"
)

type fixtureSource struct {
	path   string
	digest [32]byte
}

var stale = errors.New("unavailable source revision")

// The demo serves one pinned MIME message. Only external readers open archives.
func (s fixtureSource) Read() ([]byte, error) {
	f, err := os.Open(s.path)
	if err != nil {
		return nil, stale
	}
	defer f.Close()
	info, err := f.Stat()
	if err != nil || !info.Mode().IsRegular() || info.Size() <= 0 || info.Size() > 1<<20 {
		return nil, stale
	}
	data, err := io.ReadAll(io.LimitReader(f, info.Size()+1))
	if err != nil || int64(len(data)) != info.Size() || sha256.Sum256(data) != s.digest {
		return nil, stale
	}
	return data, nil
}

var fixtureDate = time.Date(2025, 1, 1, 0, 0, 0, 0, time.UTC)
