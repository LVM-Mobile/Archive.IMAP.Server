package main

import (
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"os"
	"time"

	"github.com/emersion/go-imap/v2"
)

// Negotiated protocol 2 controls. Only the local management listener exposes these.
var revalidationOps = map[string]imap.UID{
	"status": 9, "pending": 10, "failed": 11, "all": 12, "pause": 13, "resume": 14, "cancel": 15,
}

type revalidationStatus struct {
	Validity        uint32    `json:"validity"`
	State           string    `json:"state"`
	Scope           string    `json:"scope"`
	StartedAt       time.Time `json:"startedAt"`
	Total           uint32    `json:"total"`
	Completed       uint32    `json:"completed"`
	Verified        uint32    `json:"verified"`
	Failed          uint32    `json:"failed"`
	Skipped         uint32    `json:"skipped"`
	AlreadyVerified uint32    `json:"alreadyVerified"`
	Changed         uint32    `json:"changed"`
	Deferred        uint32    `json:"deferred"`
	Retired         uint32    `json:"retired"`
	Replaced        uint32    `json:"replaced"`
}

func (s revalidationStatus) valid() bool {
	if s.Replaced > s.Completed || uint64(s.AlreadyVerified)+uint64(s.Changed)+uint64(s.Deferred)+uint64(s.Retired) > uint64(s.Skipped) {
		return false
	}
	if s.Validity == 0 || s.Completed > s.Total || uint64(s.Verified)+uint64(s.Failed)+uint64(s.Skipped) != uint64(s.Completed) {
		return false
	}
	switch s.State {
	case "error":
		return (s.Scope == "none" && s.Total == 0) || ((s.Scope == "pending" || s.Scope == "failed" || s.Scope == "all") && !s.StartedAt.IsZero())
	case "idle":
		return s.Scope == "none" && s.Total == 0
	case "running", "paused", "completed", "cancelled":
		return (s.Scope == "pending" || s.Scope == "failed" || s.Scope == "all") && !s.StartedAt.IsZero() && (s.Completed == s.Total) == (s.State == "completed")
	}
	return false
}

func (r *remote) revalidate(ctx context.Context, op imap.UID) (any, int) {
	r.mu.Lock()
	defer r.mu.Unlock()
	unavailable := map[string]string{"error": "reader unavailable"}
	if r.conn == nil || ctx.Err() != nil {
		return unavailable, http.StatusServiceUnavailable
	}
	// Negotiate even if no IMAP client has selected a folder since startup or reconnect.
	if !r.revalidateV1 {
		if _, err := r.indexLocked(); err != nil {
			return unavailable, http.StatusServiceUnavailable
		}
	}
	if !r.revalidateV1 {
		return map[string]string{"error": "reader does not support revalidation"}, http.StatusNotImplemented
	}
	if ctx.Err() != nil {
		return unavailable, http.StatusServiceUnavailable
	}
	raw, err := r.exchangeLockedTimeout(0, op, 1024, 10*time.Second)
	var reply struct {
		Accepted bool               `json:"accepted"`
		Job      revalidationStatus `json:"job"`
	}
	if err != nil || json.Unmarshal(raw, &reply) != nil || !reply.Job.valid() {
		return unavailable, http.StatusServiceUnavailable
	}
	if reply.Job.State == "error" {
		return reply, http.StatusInternalServerError
	}
	if !reply.Accepted {
		return reply, http.StatusConflict
	}
	return reply, http.StatusOK
}

func (r *remote) handleRevalidation(w http.ResponseWriter, req *http.Request) {
	op, ok := revalidationOps[req.PathValue("action")]
	if !ok {
		http.Error(w, "invalid action", http.StatusBadRequest)
		return
	}
	// An initial index or an in-flight FETCH can take longer than a health check.
	_ = http.NewResponseController(w).SetWriteDeadline(time.Now().Add(110 * time.Second))
	result, code := r.revalidate(req.Context(), op)
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(code)
	_ = json.NewEncoder(w).Encode(result)
}

func revalidationAction(args []string) string {
	if len(args) > 0 && args[len(args)-1] == "--json" {
		args = args[:len(args)-1]
	}
	if len(args) == 2 && args[0] == "--scope" {
		switch args[1] {
		case "pending", "failed", "all":
			return args[1]
		}
	}
	if len(args) == 1 {
		switch args[0] {
		case "--status", "--pause", "--resume", "--cancel":
			return args[0][2:]
		}
	}
	return ""
}

func runRevalidation(args []string) int {
	action := revalidationAction(args)
	if action == "" {
		fmt.Fprintln(os.Stderr, "Usage: /imap reader-revalidate (--scope pending|failed|all | --status | --pause | --resume | --cancel) [--json]")
		return 2
	}
	client := http.Client{Timeout: 105 * time.Second}
	response, err := client.Post("http://"+readerStatusAddress+"/revalidate/v1/"+action, "application/json", nil)
	if err != nil {
		fmt.Fprintln(os.Stderr, "Revalidation result unknown. Check reader-revalidate --status.")
		return 1
	}
	defer response.Body.Close()
	if _, err = io.Copy(os.Stdout, io.LimitReader(response.Body, 1024)); err != nil || response.StatusCode != http.StatusOK {
		return 1
	}
	return 0
}
