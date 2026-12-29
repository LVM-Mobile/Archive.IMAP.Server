# Multiple archive readers for the read-only IMAP server

Design • updated 2026-12-29 • [PST pilot](Pst.md) • [MSG pilot](Msg.md) • [OLM pilot](Olm.md)

**Status.** Classic Outlook for Mac, offline PST and OST, Outlook MSG, and Outlook for Mac OLM are implemented as separate .NET executables. They reference `src/shared/Archive.Shared.csproj` and connect to the format-independent Go provider. OLK15 uses a SQLite UID and retry ledger. PST, MSG and OLM use immutable snapshots and atomic identity manifests. Remaining work includes broader independent-fixture compatibility evidence and release readiness for each reader.

## Decision and scope

Keep separate reader executables and compiled-in format-specific dependencies. Each deployment selects one archive and exposes one IMAP login. Multiple deployments may run concurrently with distinct endpoints, credentials, certificates and state directories.

This preserves dependency isolation, keeps source files on the reader host and retains protocol 2 with negotiated extensions. EML directories and uncompressed MBOX remain possible future readers. Live PST/OST synchronization, writable mailboxes, runtime assembly discovery and a unified cross-archive login are outside the current scope.

| Option | Decision |
|---|---|
| Separate OLK15, PST, MSG and OLM executables using one shared library | Implemented |
| Go provider per archive format | Rejected; the Go fixture remains demo-only |
| Generic module registry, format factory or unified reader CLI | Deferred until a concrete consumer requires it |
| Dynamically loaded assemblies | Deferred because distribution, trust and versioning requirements are unmet |
| Shared relay class library | Implemented in `src/shared` |
| Multiple independent deployments | Implemented; simultaneous operation remains a release gate |

## Implemented call paths and ownership

| Area | Current implementation and ownership |
|---|---|
| Go frontend | `src/server/main.go` selects `fixtureSource` or `remote`. `src/server/session.go` calls `provider.Index()` and `provider.Payload(uint32, item)`. `src/server/provider.go` partitions indexes into folders and shares resolved bindings for unresolved items. |
| OLK15 entry point | `src/bridge/Program.cs` opens the ledger, constructs `TestMailbox` or `Mailbox`, primes the index and calls `ReaderRelay.RunAsync`. Construction remains in this composition root. |
| PST entry point | `src/pst/Program.cs` constructs and owns `PstMailbox`, performs probe or manifest binding, then calls `ReaderRelay.RunAsync` for `serve`. |
| MSG entry point | `src/msg/Program.cs` constructs `MsgMailbox` for one file or a directory tree, performs probe or manifest binding, then calls `ReaderRelay.RunAsync` for `serve`. |
| OLM entry point | `src/olm/Program.cs` constructs `OlmMailbox` from a pinned archive, performs probe or manifest binding, then calls `ReaderRelay.RunAsync` for `serve`. |
| Shared relay | `src/shared/ReaderRelay.cs` owns outbound pinned TLS, protocol negotiation, framing, reconnects and serialized mailbox operations. It resolves optional `ILiveArchiveReader` once while reading mutable capabilities on demand. |
| Mailbox contracts | `src/shared/IArchiveReader.cs` defines `IArchiveReader` and `ILiveArchiveReader`. `Mailbox` implements live recovery and diagnostics; `TestMailbox`, `PstMailbox`, `MsgMailbox` and `OlmMailbox` implement the base contract. Callers retain resource ownership. |
| Outlook catalog | `Olk15.Profile.LiveProfile.ReadCatalogAsync` captures the catalog and calculates fingerprints. The library owns file pinning and eligibility. The adapter maps records to IMAP folders and publishes through the ledger. |
| Outlook content | `LiveProfile.Read` handles guarded reads, native and cached reconstruction and attachment discovery. `Mailbox.FetchAsync` applies timeouts, retry policy and verification against published bindings. |
| OLK15 persistence | `Ledger` and its retry partials own catalog/account binding, UID allocation, verification evidence, revision mappings and retry state. |
| PST persistence | `PstMailbox.Bind` owns archive and renderer binding, validity, arrival, ordered descriptors and the manifest. No PST SQLite inventory exists. |
| MSG persistence | `MsgMailbox.Bind` owns the ordered source digest list, renderer binding, validity, arrival, path-ranked UIDs and the manifest. |
| OLM persistence | `OlmMailbox.Bind` owns the archive and renderer binding, validity, arrival, source-item-ranked UIDs and the manifest. |
| Parser sources | The Olk15.Reader repository owns both OLK15 libraries. Only the OLK15 adapter references them. The Go demo reads an already materialized MIME fixture. Clients may use `$Archive*` or legacy `$Olk15*` recovery keywords. |

Mail-Archiver is an interoperability consumer, not part of the reader architecture. Validate it through ordinary IMAP synchronization without importing its provider or queue abstractions into the reader.

## Mailbox and generation contracts

The executables compile their adapters from `src/adapters/{olk15,pst,msg,olm}`. The MSG adapter also uses the PST adapter’s MAPI renderer. The shared assembly has no parser dependencies.

- `IArchiveReader.Info` identifies the reader, executable version and format. The relay samples `Status` without disk access. Counts describe the published generation. Optional progress describes a separate phase of work.

- `IArchiveReader.IndexAsync()` returns immutable generation JSON and reuses the same array instance while unchanged. Conditional index responses rely on reference identity.
- `IArchiveReader.FetchAsync()` returns nonempty MIME bytes on success. Empty memory represents stale or unavailable content; live OLK15 can additionally supply classified failure frames.
- `IRevalidationReader` supplies a resumable UID pass. Selection belongs to the adapter. The live reader schedules guarded reads on its recovery worker, and the shared relay serializes snapshot checks.
- `ILiveArchiveReader` adds `Validity`, scheduling, degraded state, diagnostics, retry status, issue frames and classified failure details. PST, MSG, OLM and test-data readers do not advertise these capabilities.
- The relay serializes mailbox operations. The executable that constructs a mailbox or ledger retains ownership and disposal responsibility.
- `IndexAsync()` returns published index bytes. Selected folder membership and descriptors remain pinned in the Go session, while unresolved bindings may resolve and recovery markers may change. A conflicting later binding returns stale rather than substituting newer content.
- Execute OLK15 publication and binding on the single RPC owner. Acknowledge heartbeat requests before refresh work. Tag background results with their generation and discard obsolete results.

A future operation-local `FetchResult` may distinguish success, stale content and classified failures without shared mutable last-error state. Treat that as an independent compatibility change with dedicated protocol tests, not as a prerequisite for the current readers.

## Protocol 2 compatibility matrix

Requests are big-endian `(validity, uid)` pairs. Responses are length-prefixed. Control requests use validity zero.

| UID | Operation | Base mailbox | Live OLK15 requirements |
| ---:| --- | --- | --- |
| 0 | Full index | Supported | Publish current generation and pin its issue revision for the connection |
| 1 | Conditional index | Supported; unchanged uses reference identity | The current .NET relay returns a full index on its first conditional request after reconnect |
| 2 | Readiness | `0x82` | `0x83` while degraded; heartbeat acknowledgement precedes refresh |
| 3 | Retry status | Empty | Bounded current status |
| 4 | Detailed-failure opt-in | Empty | Enables high-bit detailed failure responses for this connection |
| 5 | Diagnostics | Empty | Bounded allowlisted diagnostics |
| 6 | Progress opt-in | Empty | Enables connection-local progress words during FETCH |
| 7 | Recovery issue frame | Empty | Returns the frame pinned to the connection's last index, even if a heartbeat advances the live generation |
| 8 | Reader status | Request only after an index advertises `StatusV1` on this connection | Same snapshot plus optional retry diagnostics |
| 9–15 | Revalidation | After `RevalidateV1`, use status, pending, failed, all, pause, resume and cancel respectively | The same controls use the live retry worker |

Preserve these invariants:

- Validate version 2, nonzero validity and next UID, strictly increasing positive UIDs below next, nonempty folders and at most 32 MiB of index JSON.
- Verified descriptors have a wire length from one byte through 64 MiB and an exact size and SHA-256 digest. Unresolved descriptors have zero size and an empty digest.
- Successful reader FETCH responses include the 32-byte digest prefix. Never send bytes before verifying the requested binding.
- Recovery issue frames are revision-matched, bounded to 16 MiB and may omit oversized issue sets. Go publishes recovery keywords only after validating the frame against the selected generation.
- Detailed failure responses use the high-bit flag and at most 4096 bytes. Legacy and detailed failure text remains bounded and classified.
- Progress words are connection-local and valid only during FETCH. They do not extend Go's RPC deadline. Reset negotiation and sent-index state for each .NET relay connection.
- Go retains the committed provider snapshot across reconnects while clearing connection-local negotiation. Preserve compatible unchanged-index handling covered by relay tests.
- Keep existing read-only IMAP behavior, UIDVALIDITY, UIDNEXT, arrival times and payload hashes stable across compatible upgrades.

## Identity, persistence and rollback

### OLK15

Preserve the original ledger path, catalog-newline-account binding, numeric record IDs, UID allocation, validation evidence and retry policy. Never migrate numeric identities through lossy string hashes.

Retry fingerprints use versioned recovery rules and policy, including `part-v1`, `structure-v1` and `general-v1`; they do not use the module version ID. Compatible upgrades retain deadlines, attempts and quarantine. Downgrade to a GUID-based reader uses the explicit offline `RetryRollback` procedure with the exact previous binary and an unused backup path.

Stop the desktop agent, reader and proxy before rollback. Keep the original ledger and backup intact. Identity-state loss requires fresh client enrollment and a full resync.

### PST

The manifest binds the archive SHA-256, renderer identity, validity, arrival and ordered descriptor mapping. UIDs are globally unique ranks of sorted folder/message node pairs because FETCH carries only validity and UID.

Preserve binary node identities, global UID uniqueness and the complete mapping across restart. Reject missing, corrupt or incompatible bindings. Archive or renderer replacement requires a new instance, client account and full synchronization. Existing manifests must never be silently reinterpreted or migrated into a different identity scheme.

A future SQLite inventory is justified only by measured startup or scale limits. It requires either an identity-preserving migration or explicit fresh enrollment and is not part of the current plan.

## PST and OST pilot boundaries

Meziantou.Framework.Email 1.0.4 and MimeKit implement the experimental reader. Their dependencies remain isolated from the default Bridge build. Other PST libraries are alternatives only if concrete fidelity, licensing or feasibility gates fail.

The current pilot provides these guarantees and limitations:

- Reads the archive into memory, verifies a second read and serves only that active snapshot. Later changes to the original path cannot alter the running view; startup revalidates the archive and manifest.
- Performs a complete scan at startup and retains parsed message objects. FETCH re-renders synchronously and verifies exact size and digest before returning content.
- Uses flat hexadecimal folder names and an empty synthetic INBOX. It does not preserve the original folder hierarchy or confirm a default inbox mapping.
- Reports aggregate accepted, unsupported, conversion-failure and search-folder counts. It does not yet provide a complete per-message exclusion report.
- Reconstructs supported MIME conservatively. It does not certify original message bytes, signature validity or complete recovery of protected, embedded or unsupported content.
- Implements only `IArchiveReader`; it has no live degraded state, background retries or detailed recovery diagnostics.
- Uses bounded MIME buffers and archive/item limits, but synchronous parser execution is not cancelled by an RPC timeout.

Distinguish transport deadlines from parser and shutdown guarantees. OLK15 has timed reads and tracked unfinished work; Go applies a 90-second RPC deadline. A transport timeout does not prove that parser execution stopped, and an unconditional drain could make shutdown unbounded. Larger archives, process isolation and stronger cancellation require separate measurements and design.

## Remaining work

### P0 — Preserve cross-reader compatibility

Current gates include held IMAP selection across relay reconnect and publication in `tests/python/integration.py`, operation 7 pinning in `tests/python/test_issue_pinning.py`, simultaneous reader isolation in `tests/python/test_multi_reader.py`, reconnect/negotiation tests in Go, and protocol-size checks in Recovery.

Keep these gates and extend coverage for:

- Holding an IMAP selection across publication and relay reconnect, then fetching old verified and unresolved UIDs independently.
- Operation 7 issue-frame pinning when a heartbeat advances the generation between index retrieval and issue retrieval.
- Issue omission and detailed-failure boundaries, progress negotiation and reconnect reset behavior.
- Simultaneous OLK15 and PST deployments with independent startup, reconnect, shutdown, credential isolation and failure containment.
- Stable index reference identity, UIDVALIDITY, UIDNEXT, global PST UIDs and OLK15 record-to-UID mappings.

### P1 — Establish PST release readiness

- Use independent Outlook-exported PST fixtures in addition to generated fixtures created and read by the same library.
- Reconcile source counts, accepted messages and every exclusion category. Compare decoded bodies, dates, addresses, attachment hashes and expected folder coverage.
- Run golden rendering comparisons across locales, time zones, fresh processes and restarts. Require renderer drift to reject the old manifest.
- Exercise duplicate starts, partial-mode consent, interrupted first binding, missing credentials, corrupt state and changed archives.
- Measure cold startup, peak memory and FETCH latency on representative archives, including Apple Silicon. Publish measured limits rather than promising arbitrary scale.
- Keep embedded messages, protected content, original-MIME recovery and complex related resources optional until independent fixtures prove their fidelity.

### P2 — Refactor only with a demonstrated need

Consider operation-local fetch results or shared validation when duplication or mutable failure state causes a concrete defect. Preserve protocol transcripts and identity fixtures during any extraction.

Defer a generic module registry, unified CLI, broad health/retry interface splitting, `IAsyncDisposable`, PST SQLite inventory and streaming parser abstraction until a consumer and measurable benefit exist.

## Deployment and rollback

Keep current deployment commands and state layouts:

- OLK15 uses the existing desktop launcher, `OLK15_DESKTOP_LEDGER`, `OLK15_BRIDGE_PORT` and `OLK15_DESKTOP_RECONNECT` behavior.
- PST uses `Pst probe`, `Pst bind` and `Pst serve`, `python3 -m src.tools.init --pst INSTANCE` and `compose.pst.yaml`.
- MSG uses `Msg probe`, `Msg bind` and `Msg serve`, `python3 -m src.tools.init --msg INSTANCE` and `compose.msg.yaml`.
- OLM uses `Olm probe`, `Olm bind` and `Olm serve`, `python3 -m src.tools.init --olm INSTANCE` and `compose.olm.yaml`.
- Preserve instance-specific state roots, relay and IMAPS ports, certificates and locks. PST, MSG and OLM own their instance `reader.lock`; OLK15 desktop and test-data modes retain their existing lock scopes.
- Mount only each deployment's server configuration in its container. Do not share writable state or credentials between instances.

For OLK15 rollback, use its documented stopped-ledger procedure. For PST rollback, stop only the affected instance and retain its manifest for diagnosis. Never point a PST client at an OLK15 ledger or replace an incompatible PST manifest in place.

## Verification and release checklist

Run the existing executable gates with generated data:

| Gate | Command |
|---|---|
| Go and Bridge baseline | `make test` |
| Python unit suites | `python3 -m unittest discover -s tests/python -p 'test_*.py'` |
| Recovery and publication | `dotnet run --project tests/Recovery -c Release` |
| OLK15 integration | `make integration` |
| Demo fixture | `make up`, `make smoke`, then `make down` |
| Generated and native PST/OST regression | `make test-pst` |
| PST Docker restart | `make integration-pst` |
| Generated and native MSG regression | `make test-msg` |
| MSG Docker restart | `make integration-msg` |
| Native OLM regression | `make test-olm` |
| OLM Docker restart | `make integration-olm` |
| Simultaneous reader isolation | `make test-multi-reader` |
| External PST fixture | `make test-external-pst PST_FIXTURE=/path/to/archive.pst` |

Run the relevant standalone Python regressions with their documented prerequisites: `test_reader_health`, `test_retries`, `test_retry_sweep`, `test_retry_rollback`, `test_fast_processing`, `test_verified_cache`, `test_issue_pinning` and `test_desktop_agent`. Build the required Debug, Release, inventory and verified-cache Bridge artifacts explicitly; `make test` does not produce all of them.

Before release, add and pass the P0 cross-reader gates and applicable P1 independent PST checks. Sync two isolated Mail-Archiver accounts twice as a separate interoperability gate. Compare source coverage, expected exclusions, duplicate handling, attachment integrity and incremental behavior. Verify that disconnecting one reader leaves the other usable, and document measured limits, setup, licenses and recovery steps in `README.md`.

## Future unified endpoint

Multiple logins could map each authenticated account to a dedicated provider, relay identity and health state. A single login merging sources would additionally require namespaced folders, persistent composite UID routing, per-source failure policy and partial-outage tests. This work is independent of the low-level PST parser and remains outside the current plan.
