# Kimi review request · OLK15 IMAP · 29 December 2026

Please review the attached working-tree patch against Olk15.IMAP.Server
`0a55316`. Report findings only. Review all three tracks together, including
the pre-existing uncommitted keyword changes. No change to Olk15.Reader or
Mail-Archiver is required to exercise this patch. Use only generated test data.
Do not start a live reader, contact a mailbox, change a deployed image, or
request message data. The local offline replay is summarized below.

## Follow-up after the first review

The updated candidate separates markers from the descriptor index via
(0, 7). The new frame must match both UIDVALIDITY and IssuesRevision. The
relay holds the last sent frame even if a heartbeat publishes a newer view.
A 165,000-marker test, exact 32 MiB descriptor boundary tests and stale
revision checks cover the original availability failure. A full descriptor
index takes precedence over optional diagnostics.

Retry migration now shares publication and warm restore transactions.
Failed catalog startup and forced validation failures leave retry rows intact.
Future checkpoints count as overdue and take priority in the sweep. The
1,101-row regression cleared 1,100 on the first pass and one on the next.
The rollback rehearsal ran the previous GUID-based bridge between two
candidate runs. See [the rollback instructions](ReaderRetries.md#returning-to-a-guid-based-retry-reader).
Inventory now reports version 6. Do not accept previously rejected payloads.

## Decision requested

Give separate pass, revise or block decisions for IMAP keyword visibility,
retry scheduling, metadata publication and inventory diagnostics. Treat
automatic acceptance of size mismatches as blocked. For each finding include
severity, file and line, a minimal reproducer, actual and expected behavior,
and a focused regression test. Label untested hypotheses. Identify any
compatibility or migration issue before suggesting performance work.

## 1. Read-only recovery keywords

Trace the retry map from Ledger.RecoveryIssues through Generation.Issues,
Mailbox.Encode, ReaderRelay and the Go index partition into SELECT, FETCH FLAGS,
KEYWORD and UNKEYWORD. Review src/server/recovery_flags.go, src/server/provider.go and src/server/session.go.

1. Verify one UID can carry a reason and $Olk15Error. Changed and Discovery
   carry only their reason. Busy, Recovering and unknown names cannot invent
   an error or erase a prior marker. Successful verified content clears it.
2. Confirm keyword comparisons ignore case and intersect correctly with UID,
   date and negative filters. A flags-only fetch must never request content.
   Mutation stays denied. Test a non-OLK15 provider and an older bridge.
3. Exercise simultaneous same-UID fetches. The per-item mutex orders results
   through digest validation. Atomic reads let SEARCH proceed. Check lock
   order relative to the relay mutex and foreground slot limit.
4. Force a cold failure, reconnect, reselect, then repair. The published
   generation carries persisted issues. Background updates become visible
   on publication and reselection. Check the 32 MiB index ceiling with many
   errors. No new payload, path or Message-ID belongs in the map.

## 2. Retry policy and metadata work

Inspect src/bridge/RetryLedger.cs, Mailbox.cs and Ledger.cs.

1. Migrate a legacy GUID fingerprint on startup. A compatible policy must
   retain the catalog and revision suffix, attempts, timestamps, quarantine
   and deadline. Different versions use part-v1, structure-v1 or general-v1
   as applicable. Verify a changed rule advances only its class within
   UID modulo 300 seconds. Earlier deadlines win. Changed has an empty key.
   Review the maintenance requirement to bump versions with parser changes.
2. Confirm MissingPart remains the public error. Inspect retry_reasons for
   direction, inline reference, attachment count and missing dependency.
   After a repeated size mismatch with the same fingerprint, use the final
   configured missing delay with jitter. Missing files, inline dependencies,
   discovery, transient I/O and timeouts must retain their schedules.
   Exercise a manual retry, cleanup after success and an old row without detail.
3. On 5,302 quarantined records with no due work, expect four batches of
   1,100 and a fifth of 902. The overdue count is sampled before selection.
   Above 1,100 records a 1,350-second cooldown prevents immediate repeat
   checks. Up to 100 due rows join the sweep with duplicates removed.
   Check fairness when new failures arrive, clock changes, restart during
   preparation, and sustained background load. Changed catalog entries and
   explicit invalidations still get pinned. New arrivals precede backfill.
4. Verify the unchanged path compares full entries and file stamps against
   the latest committed bindings. Reordering catalog rows must preserve the
   UID mapping. Inject a failure during checkpointing and during an ordinary
   changed publication. The old view must remain available, the sweep must
   not advance on rollback, and a stale UID must never return replacement
   bytes. Confirm UIDVALIDITY is stable and UIDNEXT never decreases.
5. The record limit is not a shared I/O throttle. Review large attachment
   groups, discovery overlap and the 30-minute coverage target under slow
   storage. A failed or delayed scan can extend that interval. Unchanged
   views still serialize an index so marker changes can reach clients.

## 3. MissingPart evidence and stopping point

Trace src/bridge/Profile/NativeRecovery.cs, ResourceAudit.cs, ShadowFraming.cs
and RecoveryInventory.cs. The new check runs only in the offline mismatch
path. Match exact delimiter lines in the order expected from the parsed
multipart tree. Check nested terminators, repeated boundaries, CR-only
messages, transport padding, maximum depth and marker limits. The filter
can reject a candidate conservatively. It cannot certify completeness.

- Preserve the original first failure when later validation fails. Check
  invalid padding, shorter and longer declarations, absent and duplicate
  sizes, a whole missing Base64 quartet, missing and repeated CIDs,
  percent decoding exactly once, ambiguous owners and protected siblings.
- Count first failures per message separately from affected parts. Require
  the sum of NativeSizeEvidence to match NeedsIndependentEvidence. No
  provider is configured, so all candidates remain unavailable. A matching
  size estimate, valid encoding or another parse cannot prove completeness.
- Before any future promotion, require a trusted independent binding to
  account, immutable message version and logical part, with matching length
  and digest for every disputed part. Reject conflicts, rerun remaining
  validation, recheck pinned inputs and compare exact output bytes before
  considering a separately reviewed, disabled-by-default rule.

### Local evidence

The partial offline fixture has 80,085 rows. Comparing baseline and the initial
pre-version-bump candidate inventory JSON yielded one added aggregate, NativeSizeEvidence with 20
NoReferenceProvider observations. All existing fields matched. There were
22 native DeclaredLarger failures across 55 affected resources. Two messages
also failed structure checks. The remaining 20 had no independent reference.
The version 6 replay compared record-to-output SHA-256 mappings in memory
using temporary instrumented builds of both revisions. All 256 successful
outputs matched and all other common aggregate fields were unchanged.
Zero new messages were accepted. These measurements do not establish time
to repair or production recovery rates.

The generated sweep covered 5,302 distinct failures across five warm
restarts. The unchanged-item update trigger did not fire. Five full scans
would have selected 26,510 records. The observed selection count was 80%
lower. This measures record selections on a generated fixture with missing
cache paths. It does not measure storage calls, production latency or RSS.

### Verification record

| Check | Result |
| --- | --- |
| Go vet and race suite, Debug and Release bridge builds | Passed |
| Inventory including live capture of a generated WAL database | 25 passed |
| Retry migration and backoff | Passed, including a simulated rule change and legacy GUID |
| Repair of the generated native size mismatch | New UID served, old UID refused, old reason cleared |
| Sweep and unchanged-row guard | All 5,302 covered on five restarts |
| Retry rollback | Candidate to previous DLL to candidate retained schedules, quarantine and UID bindings |
| Clock regression | 1,101 future checkpoints covered over two passes |
| Index limit | 165,000 markers and 32 MiB minus one, exact and plus one cases passed |
| Oversized marker response | Generated ledger with oversized synthetic reason omitted markers and served verified mail |
| Previous proxy | Isolated Docker build of 0a55316 passed restart, FETCH and UID replacement against the candidate bridge |
| Fast processing | Passed arrival ordering, restart, relocation and stale UID checks |
| Reader health | Passed failed checkpoint rollback, degraded recovery and busy-loop retry |
| Docker IMAPS | Passed keyword search, flags, warm restart and verified cache behavior |

The original desktop test picked up a separate installed verified binary.
The test now points both modes at the candidate Release output inside its
temporary directory. The local Docker run used a separate review tag.
One repeat run failed the UID replacement assertion under the original
150-poll limit. That failure did not capture the actual UID list. The final
test uses a 60-second monotonic deadline to cover discovery backoff, reports
the failing state and passed. Please repeat under load to check timing.

## Reproduction and release gates

Use a disposable macOS checkout with Go, .NET 10, Python and Docker Desktop.
Run the following from the server root. The Python bridge harness uses Debug.
The IMAPS fixture maps both reader modes to the candidate Release output.
Use an isolated Docker context or a separate review tag consistently in
the disposable copies of src/desktop/desktop.py and tests/python/test_verified_cache.py.

```sh
make test
dotnet build src/bridge
dotnet run --project tests/Recovery -c Release
python3 -m tests.python.test_retry_rollback "$PREVIOUS_BRIDGE"
dotnet build src/bridge -c Release -o .local/inventory-build
python3 -m tests.python.test_inventory
python3 -m tests.python.test_retry_sweep
python3 -m tests.python.test_retries
python3 -m tests.python.test_fast_processing
python3 -m tests.python.test_reader_health
make desktop-image
python3 -m tests.python.test_verified_cache
```

Record the exact test that failed, any exclusions and the affected release
decision. Prioritize incorrect bytes, lost UID history, hidden failures or
unbounded retries over optimization suggestions. Before deployment measure
foreground FETCH p95 and overdue counts on representative storage, compare
successful output bytes with baseline, and test a matched proxy and reader
rollback on a disposable ledger. Never restore an older UID database.
Use the documented offline conversion before running the old build to preserve retry deadlines.
Do not ship a recovery exception without independent evidence.
