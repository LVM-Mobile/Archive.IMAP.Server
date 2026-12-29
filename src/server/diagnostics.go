package main

import (
	"encoding/json"
	"errors"
	"regexp"
	"strconv"
	"strings"
	"time"

	"github.com/emersion/go-imap/v2"
)

const unavailableJSON = `{"version":1,"state":"reader-unavailable","counters":null}`

var errInvalidRetryCounters = errors.New("invalid retry counters")

func parseRetryCounters(raw string) (map[string]uint64, error) {
	if len(raw) == 0 || len(raw) > 1024 {
		return nil, errInvalidRetryCounters
	}
	for i := range len(raw) {
		if raw[i] > 0x7f {
			return nil, errInvalidRetryCounters
		}
	}

	counters := make(map[string]uint64, 16)
	for _, field := range strings.Split(raw, " ") {
		key, value, ok := strings.Cut(field, "=")
		if !ok || key == "" || value == "" || strings.Contains(value, "=") {
			return nil, errInvalidRetryCounters
		}
		switch key {
		case "active", "verified", "pending", "deferred", "quarantined",
			"oldest_seconds", "due", "cache_hits", "retries", "recovered", "failures",
			"draining", "recovering", "generation", "validation_age_seconds", "degraded":
		default:
			return nil, errInvalidRetryCounters
		}
		if _, exists := counters[key]; exists {
			return nil, errInvalidRetryCounters
		}
		for i := range len(value) {
			if value[i] < '0' || value[i] > '9' {
				return nil, errInvalidRetryCounters
			}
		}
		n, err := strconv.ParseUint(value, 10, 64)
		if err != nil {
			return nil, errInvalidRetryCounters
		}
		counters[key] = n
	}
	return counters, nil
}

// Re-encode known fields only. Reader diagnostics never forward arbitrary JSON.
type readerInfo struct {
	Name    string `json:"name"`
	Version string `json:"version"`
	Format  string `json:"format"`
}

type readerCounts struct {
	Total       *uint64 `json:"total"`
	Published   *uint64 `json:"published"`
	Verified    *uint64 `json:"verified"`
	Unsupported *uint64 `json:"unsupported"`
	Failed      *uint64 `json:"failed"`
}

type readerProgress struct {
	Phase     string    `json:"phase"`
	Completed uint64    `json:"completed"`
	Total     *uint64   `json:"total"`
	StartedAt time.Time `json:"startedAt"`
}

type readerSnapshot struct {
	State      string          `json:"state"`
	Activity   string          `json:"activity"`
	Generation uint64          `json:"generation"`
	Counts     readerCounts    `json:"counts"`
	Progress   *readerProgress `json:"progress"`
}

type diagnosticSample struct {
	response diagnosticResponse
	at       time.Time
}

type diagnosticResponse struct {
	Cached           *bool             `json:"cached,omitempty"`
	SampleAgeSeconds *int64            `json:"sample_age_seconds,omitempty"`
	Version          int               `json:"version"`
	State            string            `json:"state"`
	Counters         map[string]uint64 `json:"counters"`
	Info             *readerInfo       `json:"info,omitempty"`
	Status           *readerSnapshot   `json:"status,omitempty"`
}

var statusToken = regexp.MustCompile(`^[A-Za-z0-9][A-Za-z0-9._-]{0,47}$`)

func parseStatusFrame(raw []byte) (*readerInfo, *readerSnapshot, string, bool) {
	var frame struct {
		Version     int
		Info        readerInfo
		Status      readerSnapshot
		Diagnostics string
	}
	if len(raw) > 1024 || json.Unmarshal(raw, &frame) != nil || frame.Version != 1 {
		return nil, nil, "", false
	}
	i, s := &frame.Info, &frame.Status
	c := s.Counts
	if !statusToken.MatchString(i.Name) || !statusToken.MatchString(i.Version) || !statusToken.MatchString(i.Format) ||
		s.Generation == 0 || (s.State != "Ready" && s.State != "Degraded") ||
		c.Published == nil || c.Verified != nil && *c.Verified > *c.Published ||
		c.Total != nil && *c.Total < *c.Published ||
		c.Failed != nil && c.Unsupported != nil && *c.Failed > *c.Unsupported {
		return nil, nil, "", false
	}
	switch s.Activity {
	case "Idle", "Scanning", "Refreshing", "Reading", "Recovering", "Revalidating":
	default:
		return nil, nil, "", false
	}
	if p := s.Progress; p != nil && (!statusToken.MatchString(p.Phase) || p.StartedAt.IsZero() ||
		p.Total != nil && p.Completed > *p.Total) {
		return nil, nil, "", false
	}
	return i, s, frame.Diagnostics, true
}

// A single background sampler queues behind a busy FETCH. HTTP callers
// never queue and never refresh the health timestamp from cached data.
func (r *remote) refreshDiagnostics() {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.conn == nil || !r.statusV1 {
		return
	}
	if last := r.lastDiagnostics.Load(); last != nil && time.Since(last.at) < healthInterval/2 {
		return
	}
	_ = r.sampleDiagnostics()
}

func (r *remote) diagnostics() ([]byte, bool) {
	var response diagnosticResponse
	cached := !r.mu.TryLock()
	if !cached {
		defer r.mu.Unlock()
		if r.conn != nil {
			if err := r.sampleDiagnostics(); err != nil {
				return []byte(unavailableJSON), false
			}
		}
	}
	sample := r.lastDiagnostics.Load()
	now := time.Now()
	status := r.healthStatus(now)
	if sample != nil {
		response = sample.response
		age := int64(now.Sub(sample.at) / time.Second)
		response.Cached = &cached
		response.SampleAgeSeconds = &age
	}
	response.Version = 1
	response.State = status.String()
	out, err := json.Marshal(response)
	// Reserve the last byte for the HTTP handler's newline. Prefer reader
	// status over optional legacy counters if the combined response is large.
	if len(out) >= 1024 && response.Status != nil && response.Counters != nil {
		response.Counters = nil
		out, err = json.Marshal(response)
	}
	if err != nil || len(out) >= 1024 {
		return []byte(unavailableJSON), false
	}
	return out, (response.Status != nil || response.Counters != nil) && status == readerReady
}

// Called with the connection lock. Older readers retain the exact operation 5 contract.
func (r *remote) sampleDiagnostics() error {
	var response diagnosticResponse
	op := imap.UID(5)
	if r.statusV1 {
		op = 8
	}
	raw, err := r.exchangeLockedTimeout(0, op, 1024, readerReadyTimeout)
	if err != nil {
		return err
	}
	counters := string(raw)
	status := readerReady
	if r.statusV1 {
		var ok bool
		response.Info, response.Status, counters, ok = parseStatusFrame(raw)
		if !ok {
			return errInvalidRetryCounters
		}
		if response.Status.State == "Degraded" {
			status = readerDegraded
		}
	}
	if parsed, ok := validatedCounters(counters); ok {
		degraded := parsed["degraded"] == 1
		if response.Status == nil {
			if degraded {
				status = readerDegraded
			}
			response.Counters = parsed
		} else if parsed["generation"] == response.Status.Generation && degraded == (status == readerDegraded) {
			response.Counters = parsed
		}
	} else if response.Status == nil {
		r.lastDiagnostics.Store(nil)
		return nil
	}
	r.setStatus(status)
	r.lastDiagnostics.Store(&diagnosticSample{response: response, at: time.Now()})
	return nil
}

func validatedCounters(raw string) (map[string]uint64, bool) {
	counters, err := parseRetryCounters(raw)
	degraded, hasState := counters["degraded"]
	_, hasAge := counters["validation_age_seconds"]
	return counters, err == nil && counters["generation"] > 0 && hasState && degraded <= 1 && hasAge
}
