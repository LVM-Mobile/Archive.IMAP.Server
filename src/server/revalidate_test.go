package main

import (
	"context"
	"encoding/binary"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

func TestRevalidationCLI(t *testing.T) {
	for _, scope := range []string{"pending", "failed", "all"} {
		if revalidationAction([]string{"--scope", scope}) != scope {
			t.Fatal(scope)
		}
	}
	for _, action := range []string{"status", "pause", "resume", "cancel"} {
		if revalidationAction([]string{"--" + action, "--json"}) != action {
			t.Fatal(action)
		}
	}
	for _, args := range [][]string{nil, {"--all"}, {"--scope", "status"}, {"--scope", "one"}, {"--scope", "failed", "extra"}, {"--json"}} {
		if revalidationAction(args) != "" {
			t.Fatal(args)
		}
	}
}

func TestRevalidationNegotiation(t *testing.T) {
	for _, enabled := range []bool{false, true} {
		c, peer := net.Pipe()
		defer c.Close()
		defer peer.Close()
		r := &remote{}
		r.attach(c)
		go func() {
			defer peer.Close()
			for i, op := range []uint32{0, 10, 9} {
				var request [8]byte
				if _, err := io.ReadFull(peer, request[:]); err != nil {
					return
				}
				if binary.BigEndian.Uint32(request[:4]) != 0 || binary.BigEndian.Uint32(request[4:]) != op {
					t.Errorf("unexpected op %x", request)
					return
				}
				reply := `{"accepted":true,"job":{"validity":2,"scope":"pending","state":"running","total":5,"completed":1,"verified":1,"startedAt":"2026-01-02T03:04:05Z","extra":"private"}}`
				if i == 0 {
					reply = `{"Version":2,"Validity":2,"Next":1,"Conditional":true,"RevalidateV1":` + map[bool]string{true: "true", false: "false"}[enabled] + `}`
				} else if i == 2 {
					reply = strings.Replace(reply, `"verified":1`, `"verified":6`, 1)
				}
				binary.Write(peer, binary.BigEndian, uint32(len(reply)))
				peer.Write([]byte(reply))
			}
		}()
		req := httptest.NewRequest(http.MethodPost, "/revalidate/v1/pending", nil)
		req.SetPathValue("action", "pending")
		w := httptest.NewRecorder()
		r.handleRevalidation(w, req)
		if !enabled {
			if w.Code != http.StatusNotImplemented {
				t.Fatal(w.Code)
			}
			continue
		}
		if w.Code != http.StatusOK || strings.Contains(w.Body.String(), "private") || !strings.Contains(w.Body.String(), `"completed":1`) {
			t.Fatal(w.Body.String())
		}
		if _, code := r.revalidate(context.Background(), 9); code != http.StatusServiceUnavailable {
			t.Fatal(code)
		}
		next, other := net.Pipe()
		r.attach(next)
		next.Close()
		other.Close()
		if r.revalidateV1 {
			t.Fatal("capability carried across reconnect")
		}
	}
}

func TestRevalidationAfterCachedReconnect(t *testing.T) {
	conn, peer := net.Pipe()
	defer conn.Close()
	defer peer.Close()
	committed := &index{Version: 2, Validity: 2, Next: 1, Conditional: true, RevalidateV1: true}
	r := &remote{committed: committed}
	r.attach(conn)
	done := make(chan error, 1)
	go func() {
		defer peer.Close()
		for _, expected := range []uint64{1, 9} {
			var request uint64
			if err := binary.Read(peer, binary.BigEndian, &request); err != nil {
				done <- err
				return
			}
			if request != expected {
				done <- fmt.Errorf("request %d, want %d", request, expected)
				return
			}
			reply := []byte{1}
			if expected == 9 {
				reply = []byte(`{"accepted":true,"job":{"validity":2,"scope":"none","state":"idle","total":0}}`)
			}
			if err := binary.Write(peer, binary.BigEndian, uint32(len(reply))); err != nil {
				done <- err
				return
			}
			if _, err := peer.Write(reply); err != nil {
				done <- err
				return
			}
		}
		done <- nil
	}()
	if _, code := r.revalidate(context.Background(), 9); code != http.StatusOK {
		t.Fatal(code)
	}
	if err := <-done; err != nil {
		t.Fatal(err)
	}
}

func TestRevalidationBreakdown(t *testing.T) {
	job := revalidationStatus{Validity: 1, State: "completed", Scope: "pending", StartedAt: time.Now(),
		Total: 5, Completed: 5, Verified: 1, Skipped: 4, AlreadyVerified: 1, Changed: 1, Deferred: 1, Retired: 1, Replaced: 1}
	if !job.valid() {
		t.Fatal("valid replacement and skipped outcomes rejected")
	}
	job.Changed++
	if job.valid() {
		t.Fatal("excess skipped outcomes accepted")
	}
	job.Changed--
	job.Replaced = 6
	if job.valid() {
		t.Fatal("excess replacements accepted")
	}
}
