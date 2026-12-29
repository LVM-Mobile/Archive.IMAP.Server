package main

import (
	"reflect"
	"strings"
	"testing"
)

func TestParseRetryCounters(t *testing.T) {
	tests := []struct {
		name    string
		raw     string
		want    map[string]uint64
		wantErr bool
	}{
		{"all keys", "active=0 verified=1 pending=2 deferred=3 quarantined=4 oldest_seconds=5 due=6 cache_hits=7 retries=8 recovered=9 failures=10",
			map[string]uint64{"active": 0, "verified": 1, "pending": 2, "deferred": 3, "quarantined": 4, "oldest_seconds": 5, "due": 6, "cache_hits": 7, "retries": 8, "recovered": 9, "failures": 10}, false},
		{"uint64 maximum", "cache_hits=18446744073709551615", map[string]uint64{"cache_hits": ^uint64(0)}, false},
		{"empty", "", nil, true},
		{"oversize", strings.Repeat("a", 1025), nil, true},
		{"overflow", "cache_hits=18446744073709551616", nil, true},
		{"unknown key", "unknown=1", nil, true},
		{"duplicate", "cache_hits=1 cache_hits=2", nil, true},
		{"double space", "cache_hits=1  due=2", nil, true},
		{"leading space", " cache_hits=1", nil, true},
		{"trailing space", "cache_hits=1 ", nil, true},
		{"missing separator", "cache_hits", nil, true},
		{"extra separator", "cache_hits=1=2", nil, true},
		{"empty value", "cache_hits=", nil, true},
		{"empty key", "=1", nil, true},
		{"signed value", "cache_hits=+1", nil, true},
		{"non-ASCII", "cache_hits=1é", nil, true},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			got, err := parseRetryCounters(tt.raw)
			if (err != nil) != tt.wantErr {
				t.Fatalf("error = %v, wantErr %v", err, tt.wantErr)
			}
			if tt.wantErr && err != errInvalidRetryCounters {
				t.Fatalf("non-generic error: %v", err)
			}
			if !reflect.DeepEqual(got, tt.want) {
				t.Fatalf("got %v, want %v", got, tt.want)
			}
		})
	}
}

const snapshotJSON = `{"version":1,"info":{"name":"Snapshot","version":"1.0","format":"MSG"},"status":{"state":"Ready","activity":"Idle","generation":1,"counts":{"published":3,"verified":3,"unsupported":2,"failed":1,"total":5}}}`

func TestSnapshotValidation(t *testing.T) {
	for _, bad := range []string{
		strings.Replace(snapshotJSON, "MSG", "/private/data", 1),
		strings.Replace(snapshotJSON, "Ready", "Unknown", 1),
		strings.Replace(snapshotJSON, "Idle", "private path", 1),
		strings.Replace(snapshotJSON, "published\":3", "published\":2", 1),
		strings.Replace(snapshotJSON, "failed\":1", "failed\":3", 1),
		strings.Replace(snapshotJSON, "total\":5", "total\":2", 1),
		strings.Replace(snapshotJSON, "generation\":1", "generation\":0", 1),
		strings.Replace(snapshotJSON, "version\":1", "version\":2", 1),
		snapshotJSON + strings.Repeat(" ", 1025-len(snapshotJSON)),
	} {
		if _, _, _, ok := parseStatusFrame([]byte(bad)); ok {
			t.Fatal("accepted invalid snapshot")
		}
	}
	if _, _, _, ok := parseStatusFrame([]byte(snapshotJSON + strings.Repeat(" ", 1024-len(snapshotJSON)))); !ok {
		t.Fatal("rejected 1024-byte frame")
	}
}

func TestOptionalCountersCannotInvalidateSnapshot(t *testing.T) {
	for _, extra := range []string{"private=1", "generation=2 degraded=0 validation_age_seconds=1", "generation=1 degraded=1 validation_age_seconds=1"} {
		raw := strings.TrimSuffix(snapshotJSON, "}") + `,"diagnostics":"` + extra + `"}`
		r := scriptedReader(t, []byte(raw), 0)
		r.statusV1 = true
		result, ok := r.diagnostics()
		if !ok || !strings.Contains(string(result), `"counters":null`) || !strings.Contains(string(result), `"published":3`) {
			t.Fatal(string(result))
		}
	}
}

func TestDesktopSettingAliases(t *testing.T) {
	t.Setenv("OLK15_USERNAME", "legacy")
	t.Setenv("ARCHIVE_USERNAME", "generic")
	if _, value := desktopSetting("USERNAME"); value != "generic" {
		t.Fatal(value)
	}
}
