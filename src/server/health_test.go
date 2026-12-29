package main

import (
	"crypto/sha256"
	"encoding/binary"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"os"
	"sort"
	"sync"
	"testing"
	"time"

	"github.com/emersion/go-imap/v2"
)

func TestIndexDoesNotPromoteHealth(t *testing.T) {
	raw, _ := json.Marshal(index{Version: 2, Validity: 7, Next: 1})
	r := scriptedReader(t, raw, 0)
	r.setStatus(readerDegraded)
	if _, err := r.Index(); err != nil {
		t.Fatal(err)
	}
	if r.healthStatus(time.Now()) != readerDegraded {
		t.Fatal("index promoted health")
	}
	r.setStatus(readerReady)
	if r.healthStatus(time.Now().Add(2*healthInterval+time.Second)) != readerUnavailable {
		t.Fatal("stale green")
	}
}

func TestFetchHealth(t *testing.T) {
	duration, period, count := 30*time.Millisecond, 5*time.Millisecond, 2
	if os.Getenv("OLK15_HEALTH_SOAK") == "1" {
		duration, period, count = 60*time.Second, 2*time.Second, 10
	}
	client, server := net.Pipe()
	defer client.Close()
	defer server.Close()
	r := remote{conn: client, progress: true}
	r.setStatus(readerReady)
	done := make(chan error, 1)
	go func() {
		for i := 0; i < count; i++ {
			if _, err := r.Payload(7, item{UID: 1, State: "unresolved"}); err != nil {
				done <- err
				return
			}
		}
		done <- nil
	}()
	go func() {
		for i := 0; i < count; i++ {
			var request uint64
			if binary.Read(server, binary.BigEndian, &request) != nil || request != 7<<32|1 {
				server.Close()
				return
			}
			until := time.Now().Add(duration)
			for time.Now().Before(until) {
				time.Sleep(period)
				if binary.Write(server, binary.BigEndian, uint32(0x40000082)) != nil {
					return
				}
			}
			sum := sha256.Sum256([]byte("x"))
			if binary.Write(server, binary.BigEndian, uint32(33)) != nil {
				return
			}
			if _, err := server.Write(append(sum[:], 'x')); err != nil {
				return
			}
		}
	}()
	var samples []time.Duration
	tick := time.NewTicker(min(period/2, 100*time.Millisecond))
	defer tick.Stop()
	for {
		select {
		case err := <-done:
			if err != nil {
				t.Fatal(err)
			}
			if len(samples) == 0 {
				t.Fatal("no samples")
			}
			sort.Slice(samples, func(i, j int) bool { return samples[i] < samples[j] })
			p99 := samples[len(samples)*99/100]
			t.Logf("health samples=%d p99=%s", len(samples), p99)
			if p99 > 250*time.Millisecond {
				t.Fatal("slow health")
			}
			return
		case <-tick.C:
			start := time.Now()
			if r.healthStatus(start) != readerReady {
				t.Fatal("false health failure")
			}
			samples = append(samples, time.Since(start))
		}
	}
}

func TestDiagnosticState(t *testing.T) {
	for _, state := range []int{0, 1} {
		raw := fmt.Sprintf("generation=1 validation_age_seconds=10 degraded=%d active=15 recovering=1 draining=0", state)
		r := scriptedReader(t, []byte(raw), 0)
		data, ok := r.diagnostics()
		if !json.Valid(data) || len(data) >= 1024 || ok != (state == 0) {
			t.Fatal(string(data))
		}
	}
	r := scriptedReader(t, []byte("private=123"), 0)
	data, ok := r.diagnostics()
	if ok || string(data) != `{"version":1,"state":"waiting-for-reader","counters":null}` {
		t.Fatal(string(data))
	}
}

func TestNegotiatedProgress(t *testing.T) {
	client, server := net.Pipe()
	defer client.Close()
	r := remote{conn: client}
	go func() {
		defer server.Close()
		var request [8]byte
		raw, _ := json.Marshal(index{Version: 2, Validity: 1, Next: 1, HealthV1: true})
		for i, b := range [][]byte{raw, {0x82}, {0x83}} {
			if _, err := io.ReadFull(server, request[:]); err != nil || request[7] != []byte{0, 6, 2}[i] {
				return
			}
			binary.Write(server, binary.BigEndian, uint32(len(b)))
			server.Write(b)
		}
	}()
	if _, err := r.Index(); err != nil || !r.progress {
		t.Fatal(err)
	}
	if r.readiness() != readerDegraded {
		t.Fatal("missed degraded heartbeat")
	}
}

func TestProgressCannotExtendDeadline(t *testing.T) {
	client, server := net.Pipe()
	defer server.Close()
	defer client.Close()
	r := remote{conn: client, progress: true}
	go func() {
		var req [8]byte
		if _, err := io.ReadFull(server, req[:]); err != nil {
			return
		}
		for i := 0; i < 100; i++ {
			if binary.Write(server, binary.BigEndian, uint32(0x40000082)) != nil {
				return
			}
			time.Sleep(10 * time.Millisecond)
		}
	}()
	start := time.Now()
	_, err := r.exchangeLockedTimeout(7, 1, 100, 80*time.Millisecond)
	if err == nil || r.conn != nil || time.Since(start) > 500*time.Millisecond || r.healthStatus(time.Now()) != readerUnavailable {
		t.Fatal("progress extended the request or retained a dead connection")
	}
}

func TestReconnectClearsNegotiation(t *testing.T) {
	r := remote{progress: true, detailed: true}
	r.setStatus(readerReady)
	client, server := net.Pipe()
	defer client.Close()
	defer server.Close()
	r.attach(client)
	if r.progress || r.detailed || r.healthStatus(time.Now()) != readerChecking {
		t.Fatal("stale session")
	}
	go func() {
		var req [8]byte
		io.ReadFull(server, req[:])
		binary.Write(server, binary.BigEndian, uint32(0x40000082))
		server.Close()
	}()
	if _, err := r.Payload(7, item{UID: 1, State: "unresolved"}); err == nil || r.conn != nil {
		t.Fatal("unnegotiated progress")
	}
}

func TestConcurrentIndexPublication(t *testing.T) {
	client, server := net.Pipe()
	defer client.Close()
	defer server.Close()
	r := remote{conn: client}
	const rounds = 1000
	go func() {
		defer server.Close()
		for i := 1; i <= rounds; i++ {
			var req [8]byte
			if _, err := io.ReadFull(server, req[:]); err != nil {
				return
			}
			uid := imap.UID(i)
			raw, _ := json.Marshal(index{Version: 2, Validity: 7, Next: uid + 2, Conditional: true, Items: []item{
				{UID: uid, State: "unresolved", Folder: "one"},
				{UID: uid + 1, State: "unresolved", Folder: "two"},
			}})
			if binary.Write(server, binary.BigEndian, uint32(len(raw))) != nil {
				return
			}
			if _, err := server.Write(raw); err != nil {
				return
			}
		}
	}()
	views := make(chan *index, rounds)
	var group sync.WaitGroup
	for range 4 {
		group.Add(1)
		go func() {
			defer group.Done()
			for range rounds / 4 {
				idx, err := r.Index()
				if err != nil {
					t.Error(err)
					return
				}
				views <- idx
			}
		}()
	}
	group.Wait()
	close(views)
	seen := map[imap.UID]bool{}
	for view := range views {
		first := view.folders["one"].Items[0]
		second := view.folders["two"].Items[0]
		if first.UID+1 != second.UID || second.UID+1 != view.Next || first.resolved == nil || second.resolved == nil || view.Validity != 7 {
			t.Fatal("partial or mixed generation")
		}
		seen[view.Next] = true
	}
	if len(seen) != rounds {
		t.Fatal("lost generation")
	}
}

func TestReaderStatusNegotiation(t *testing.T) {
	var r remote
	for _, modern := range []bool{true, false} {
		c, peer := net.Pipe()
		r.attach(c)
		if r.statusV1 {
			t.Fatal("status carried across reconnect")
		}
		raw, _ := json.Marshal(index{Version: 2, Validity: 1, Next: 1, StatusV1: modern, Conditional: true})
		go func() {
			defer peer.Close()
			op, reply := uint64(5), "generation=1 validation_age_seconds=1 degraded=0"
			if modern {
				op, reply = 8, snapshotJSON
			}
			for i, data := range [][]byte{raw, []byte(reply)} {
				var req uint64
				if binary.Read(peer, binary.BigEndian, &req) != nil || i == 0 && req > 1 || i == 1 && req != op {
					return
				}
				binary.Write(peer, binary.BigEndian, uint32(len(data)))
				peer.Write(data)
			}
		}()
		if _, err := r.Index(); err != nil || r.statusV1 != modern {
			t.Fatal(err)
		}
		r.mu.Lock()
		_, ok := r.diagnostics()
		r.mu.Unlock()
		if ok {
			t.Fatal("busy reader returned current snapshot")
		}
		data, ok := r.diagnostics()
		var response diagnosticResponse
		if !ok || json.Unmarshal(data, &response) != nil || (response.Status != nil) != modern ||
			(response.Counters != nil) == modern || len(data) >= 1024 {
			t.Fatal(string(data))
		}
		c.Close()
	}
}

func TestBusyDiagnosticCache(t *testing.T) {
	raw := snapshotJSON[:len(snapshotJSON)-1] + `,"diagnostics":"generation=1 validation_age_seconds=4 degraded=0 active=3"}`
	r := scriptedReader(t, []byte(raw), 0)
	r.statusV1 = true
	r.mu.Lock()
	done := make(chan struct{})
	go func() { r.refreshDiagnostics(); close(done) }()
	data, ok := r.diagnostics()
	r.mu.Unlock()
	if ok {
		t.Fatal("did not expect snapshot before first sample", string(data))
	}
	<-done
	last := r.lastDiagnostics.Load()
	if last == nil {
		t.Fatal("no sample")
	}
	r.lastDiagnostics.Store(&diagnosticSample{response: last.response, at: time.Now().Add(-7 * time.Second)})
	r.mu.Lock()
	data, ok = r.diagnostics()
	var result diagnosticResponse
	if !ok || len(data) >= 1024 || json.Unmarshal(data, &result) != nil || result.Cached == nil || !*result.Cached || result.SampleAgeSeconds == nil || *result.SampleAgeSeconds < 7 || result.Status == nil || result.Info == nil || result.Counters["active"] != 3 {
		t.Fatal(string(data))
	}
	r.status.Store(&healthSample{readerReady, time.Now().Add(-3 * healthInterval)})
	if data, ok = r.diagnostics(); ok || r.healthStatus(time.Now()) != readerUnavailable {
		t.Fatal("stale health", string(data))
	}
	r.mu.Unlock()
	c, peer := net.Pipe()
	defer c.Close()
	defer peer.Close()
	r.attach(c)
	if r.lastDiagnostics.Load() != nil {
		t.Fatal("cache crossed reader connection")
	}
}

func TestFreshAndDisconnectedDiagnostics(t *testing.T) {
	r := scriptedReader(t, []byte("generation=1 validation_age_seconds=4 degraded=0 active=3"), 0)
	data, ok := r.diagnostics()
	var result diagnosticResponse
	if !ok || json.Unmarshal(data, &result) != nil || result.Cached == nil || *result.Cached || result.SampleAgeSeconds == nil || *result.SampleAgeSeconds != 0 {
		t.Fatal(string(data))
	}
	r.mu.Lock()
	r.disconnectLocked(r.conn, "test", time.Now(), io.EOF)
	r.mu.Unlock()
	if r.lastDiagnostics.Load() != nil {
		t.Fatal("retained disconnected sample")
	}
}
