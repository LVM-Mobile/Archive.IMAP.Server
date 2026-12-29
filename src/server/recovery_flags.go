package main

import (
	"sort"
	"strings"
	"sync"
	"sync/atomic"

	"github.com/emersion/go-imap/v2"
)

type recoveryMarker struct {
	fetch sync.Mutex
	atomic.Pointer[string]
}

const keywordPrefix = "$Archive"
const recoveryError imap.Flag = keywordPrefix + "Error"

// Only advertise names from the local protocol vocabulary.
var recoveryKeywords = func() []imap.Flag {
	flags := []imap.Flag{recoveryError, legacyKeywordPrefix + "Error"}
	for issue := range recoveryReasons {
		if issue != "Busy" && issue != "Recovering" {
			flags = append(flags, imap.Flag(keywordPrefix+issue), imap.Flag(legacyKeywordPrefix+issue))
		}
	}
	sort.Slice(flags, func(i, j int) bool { return flags[i] < flags[j] })
	return flags
}()

func (m item) setIssue(issue string) {
	if m.issue == nil {
		return
	}
	if issue == "" {
		m.issue.Store(nil)
		return
	}
	if _, ok := recoveryReasons[issue]; ok && issue != "Busy" && issue != "Recovering" {
		m.issue.Store(&issue)
	}
}

func (m item) flags() []imap.Flag {
	if m.issue == nil {
		return nil
	}
	issue := m.issue.Load()
	if issue == nil {
		return nil
	}
	keyword := imap.Flag(keywordPrefix + *issue)
	legacy := imap.Flag(legacyKeywordPrefix + *issue)
	if *issue == "Changed" || *issue == "Discovery" {
		return []imap.Flag{keyword, legacy}
	}
	return []imap.Flag{recoveryError, keyword, legacyKeywordPrefix + "Error", legacy}
}

func (m item) matchesFlags(c *imap.SearchCriteria) bool {
	if len(c.Flag)+len(c.NotFlag) == 0 {
		return true
	}
	flags := m.flags()
	has := func(want imap.Flag) bool {
		for _, flag := range flags {
			if strings.EqualFold(string(want), string(flag)) {
				return true
			}
		}
		return false
	}
	for _, flag := range c.Flag {
		if !has(flag) {
			return false
		}
	}
	for _, flag := range c.NotFlag {
		if has(flag) {
			return false
		}
	}
	return true
}
