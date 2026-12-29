package main

import (
	"log"
	"os"
)

// These aliases are part of the deployed desktop and IMAP client contracts.
const legacyKeywordPrefix = "$Olk15"

func desktopSetting(key string) (string, string) {
	if value, set := os.LookupEnv("ARCHIVE_" + key); set {
		return "ARCHIVE_" + key, value
	}
	legacy := "OLK15_" + key
	return legacy, os.Getenv(legacy)
}

func requireReadOnly() {
	for _, key := range []string{"ARCHIVE_READ_ONLY", "OLK15_READ_ONLY"} {
		if value, set := os.LookupEnv(key); set && value != "true" {
			log.Fatal(key + " must be true")
		}
	}
}
