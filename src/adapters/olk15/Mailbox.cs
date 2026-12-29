using Archive.Shared;
using Attempt = Olk15.Profile.LiveProfile.Attempt;
using CatalogRow = Olk15.Profile.LiveProfile.CatalogRow;
using Olk15.Profile;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

internal sealed record Entry(long RecordId, string Revision, string Digest, int Size, long Sent, string Folder,
    Validation? Validation = null);
internal sealed class EmptyMailboxException : Exception;

internal sealed class Mailbox(string catalog, long account, bool rebuild, Ledger ledger, bool verifiedCache) : ILiveArchiveReader, IRevalidationReader, IDisposable
{
    public RevalidationJob Revalidation { get; } = ledger.CreateRevalidation();
    public ReaderInfo Info { get; } = ReaderInfo.For<Mailbox>("OutlookMac", "OLK15");
    private sealed class PinPhase(int total)
    {
        private readonly DateTimeOffset started = DateTimeOffset.UtcNow;
        public int Completed;
        public ReaderProgress Snapshot() => new("Metadata", Volatile.Read(ref Completed), total, started);
    }
    private PinPhase? pinning;
    private bool closed;
    public void Dispose()
    {
        closed = true;
        profile.Dispose();
    }

    public ReaderStatus Status
    {
        get
        {
            if (closed) return ReaderStatus.Initializing with { State = ReaderState.Closed, Activity = ReaderActivity.Idle };
            if (current == null) return ReaderStatus.Initializing;
            var phase = Volatile.Read(ref pinning)?.Snapshot();
            var activity = refresh != null || phase != null ? ReaderActivity.Refreshing
                : worker != null ? ReaderActivity.Recovering : ReaderActivity.Idle;
            return new(Degraded ? ReaderState.Degraded : ReaderState.Ready, activity, generation,
                new(null, current.Records.Count, current.Verified, null, null), phase);
        }
    }

    public uint Validity => ledger.Validity;
    private readonly string root = Path.GetDirectoryName(catalog)!;
    private readonly string policy = $"verification-v1/native={rebuild}/cache={verifiedCache}";
    private sealed record FetchRecord(CatalogRow Row, Entry Entry, bool Deferred = false);
    private sealed record View(byte[] Index, Dictionary<uint, FetchRecord> Records, byte[] Issues)
    {
        public int Verified { get; set; }
    }
    public ReadOnlyMemory<byte> IssueFrame => current?.Issues ?? [];
    private readonly LiveProfile profile = new(catalog, account, rebuild, verifiedCache, ledger.InventoryPath);
    private View? current;
    private sealed record Batch(List<CatalogRow> Rows, Func<Batch>? Continue = null, HashSet<long>? Checked = null,
        HashSet<long>? Invalidated = null);
    private Task<Batch>? refresh;
    private long expires;
    private bool requested;
    private readonly HashSet<long> changed = [];

    private long validatedAt, generation;
    public bool Degraded { get; private set; }

    private void Validated()
    {
        validatedAt = Environment.TickCount64;
        generation++;
        Degraded = false;
    }

    public string Diagnostics() => FormattableString.Invariant(
        $"generation={generation} validation_age_seconds={(Environment.TickCount64 - validatedAt) / 1000} degraded={(Degraded ? 1 : 0)} ") + RetryStatus();

    // Catalog capture may overlap requests. Only the RPC loop touches SQLite or publishes a view.
    public async Task<byte[]> IndexAsync()
    {
        if (current == null)
        {
            var saved = ledger.ReadPublished();
            // A persisted index is evidence, never a live view until the catalog matches.
            var rows = await profile.ReadCatalogAsync();
            if (saved?.Policy == policy && saved.Rows.Length > 0)
            {
                var byId = rows.ToDictionary(row => row.Record.RecordId);
                var records = new Dictionary<uint, FetchRecord>();
                foreach (var old in saved.Rows)
                {
                    if (!byId.TryGetValue(old.RecordId, out var row) || !profile.Eligible(row.Record) ||
                        old.Validation.Cached != (row.Record.NativeSources == 0) || !MatchesCatalog(old, row))
                        continue;
                    records.Add(old.Descriptor.Uid, new(row, old.AsEntry()));
                }
                Console.Error.WriteLine($"Startup catalog matched={records.Count} restored={saved.Rows.Length}");
                if (records.Count == saved.Rows.Length)
                {
                    current = ledger.Republish(saved, null, value => CreateView(value, records));
                    var failed = ledger.FailedRecords();
                    refresh = Task.Run(() => Prepare(rows, saved, [], failed));
                }
            }
            if (current == null)
            {
                var batch = Prepare(rows, saved, [], ledger.FailedRecords());
                current = Publish(batch, saved);
                expires = Environment.TickCount64 + 300_000;
                if (batch.Continue is { } next) refresh = Task.Run(next);
            }
            Validated();
        }
        else
        {
            try
            {
                if (refresh is { IsCompleted: true } completed)
                {
                    refresh = null;
                    var batch = await completed;
                    current = Publish(batch, ledger.ReadPublished() ?? throw new InvalidDataException("Missing snapshot."));
                    Validated();
                    expires = requested ? 0 : Environment.TickCount64 + 300_000;
                    if (batch.Continue is { } next && !requested) refresh = Task.Run(next);
                }
                if (refresh == null && Environment.TickCount64 >= expires)
                {
                    var saved = ledger.ReadPublished() ?? throw new InvalidDataException("Missing snapshot.");
                    var failed = ledger.FailedRecords();
                    var invalid = changed.ToHashSet();
                    requested = false;
                    refresh = Task.Run(async () =>
                        Prepare(await profile.ReadCatalogAsync(), saved, invalid, failed) with { Invalidated = invalid });
                }
            }
            catch (Exception error)
            {
                Degraded = true;
                Console.Error.WriteLine($"stage=refresh error={error.GetType().Name}");
                expires = Environment.TickCount64 + 10_000;
            }
        }
        return current.Index;
    }

    private Batch Prepare(List<CatalogRow> rows, PublishedMailbox? saved, HashSet<long> invalid, HashSet<long> failed)
    {
        if (saved == null || saved.Policy != policy || saved.Rows.Length == 0)
            return new(PinFiles(rows, [], invalid));

        var prior = saved.Rows.ToDictionary(item => item.RecordId);
        long highId = prior.Keys.Max();
        long latest = saved.Rows.Max(item => item.Descriptor.Sent);
        List<CatalogRow> first = [], older = [];
        int arrivals = 0;
        foreach (var row in rows)
        {
            var record = row.Record;
            if (prior.ContainsKey(record.RecordId)) first.Add(row);
            else if (profile.Eligible(record))
            {
                if (record.RecordId > highId || record.SentUnixSeconds >= latest)
                {
                    first.Add(row);
                    arrivals++;
                }
                else older.Add(row);
            }
        }
        Console.Error.WriteLine($"stage=reconcile arrivals={arrivals} older={older.Count}");
        // Avoid holding new mail behind thousands of remote file checks for old failures.
        // Keep all earlier UIDs in the first view. Re-pin failed records in the next pass.
        if (arrivals > 0 && (older.Count > 0 || failed.Count > 0))
        {
            var pinned = PinFiles(first, prior, invalid);
            return new(pinned, () =>
            {
                var recheck = PinFiles(pinned.Where(r => failed.Contains(r.Record.RecordId) &&
                        !invalid.Contains(r.Record.RecordId) && prior.TryGetValue(r.Record.RecordId, out var old) &&
                        MatchesCatalog(old, r)).ToList(), [], [])
                    .ToDictionary(r => r.Record.RecordId);
                var updated = pinned.Select(r => recheck.GetValueOrDefault(r.Record.RecordId, r));
                return new([..updated, ..PinFiles(older, [], [])], Checked: failed);
            });
        }
        return new(PinFiles(rows, prior, [..invalid, ..failed]), Checked: failed);
    }

    private List<CatalogRow> PinFiles(List<CatalogRow> rows,
        Dictionary<long, PublishedEntry> prior, HashSet<long> invalid)
    {
        var timer = Stopwatch.StartNew();
        var result = rows.ToArray();
        List<int> pending = [];
        for (int i = 0; i < result.Length; i++)
        {
            var row = result[i];
            if (!profile.Eligible(row.Record)) continue;
            if (!invalid.Contains(row.Record.RecordId) &&
                prior.TryGetValue(row.Record.RecordId, out var old) && MatchesCatalog(old, row))
            {
                // Recheck the pinned stamps or bound digest on every content request.
                result[i] = row with { Files = old.Validation.Files };
            }
            else pending.Add(i);
        }
        var phase = new PinPhase(pending.Count);
        Volatile.Write(ref pinning, phase);
        try
        {
            Parallel.ForEach(pending, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i =>
            {
                var row = result[i];
                result[i] = row with { Files = LiveFiles.Candidates(root, row.Record) };
                int done = Interlocked.Increment(ref phase.Completed);
                if (done % 250 == 0 || done == pending.Count)
                    Console.Error.WriteLine($"stage=metadata rows={done}/{pending.Count} elapsed_ms={timer.ElapsedMilliseconds}");
            });
        }
        finally { Volatile.Write(ref pinning, null); }
        return [..result];
    }

    private static bool MatchesCatalog(PublishedEntry old, CatalogRow row) =>
        old.Validation.CatalogHash == row.Hash ||
        !old.Validation.Cached && LiveProfile.MatchesLegacy(row.Record, old.Validation.CatalogHash);

    private View Publish(Batch batch, PublishedMailbox? saved)
    {
        var rows = batch.Rows;
        var prior = saved?.Rows.ToDictionary(item => item.RecordId) ?? [];
        List<FetchRecord> next = [];
        int reused = 0, deferred = 0;
        foreach (var row in rows)
        {
            var record = row.Record;
            prior.TryGetValue(record.RecordId, out var old);
            bool cached = record.NativeSources == 0;
            if (!profile.Eligible(record))
            {
                if (old != null && saved?.Policy == policy)
                {
                    // Keep the UID visible across temporary source loss. Never
                    // allow a deferred mapping to enter the content reader.
                    next.Add(new(row, old.AsEntry(), Deferred: true));
                    deferred++;
                }
                continue;
            }

            string folder = cached ? old?.Validation.Cached == true ? old.Descriptor.Folder : "Recovered/Cache"
                : "Folder-" + record.FolderId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Entry entry;
            if (old != null && old.Validation.Cached == cached && old.Descriptor.Folder == folder &&
                MatchesCatalog(old, row) &&
                batch.Invalidated?.Contains(record.RecordId) != true &&
                old.Descriptor.State == "verified" &&
                (saved?.Policy == policy || !cached && saved?.Policy == $"verification-v1/native={rebuild}/cache={!verifiedCache}") &&
                (old.Validation.Relocated || row.Files.Length < old.Validation.Files.Length ||
                 row.MatchesVerifiedFiles(old.Validation.Files)))
            {
                entry = old.AsEntry() with { Validation = old.Validation with { CatalogHash = row.Hash } };
                reused++;
            }
            else
            {
                var validation = new Validation(row.Hash, row.Files, cached, false);
                var revision = "pending/" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(validation)));
                entry = new(record.RecordId, revision, "", 0, record.SentUnixSeconds ?? 0, folder, validation);
            }
            next.Add(new(row, entry));
        }
        if (next.Count == deferred) throw new EmptyMailboxException();
        // Validate and build the view inside the rollback boundary, publish only after commit.
        View? candidate = null;
        void BuildView(Generation value)
        {
            var records = new Dictionary<uint, FetchRecord>();
            for (int i = 0; i < next.Count; i++)
                records.Add(value.Items[i].Uid, next[i]);
            candidate = CreateView(value, records);
        }
        // Compare with the latest committed bindings, including FETCH during
        // preparation. Generation descriptors are in UID order on restore.
        bool Same(FetchRecord item, PublishedEntry old)
        {
            var evidence = item.Entry.Validation!;
            return item.Entry with { Validation = old.Validation } == old.AsEntry() &&
                evidence with { Files = old.Validation.Files } == old.Validation &&
                evidence.Files.SequenceEqual(old.Validation.Files);
        }
        if (saved?.Policy == policy && saved.Rows.Length == next.Count &&
            next.All(item => prior.TryGetValue(item.Entry.RecordId, out var old) && Same(item, old)))
        {
            var records = next.ToDictionary(item => prior[item.Entry.RecordId].Descriptor.Uid);
            candidate = ledger.Republish(saved, batch.Checked, value => CreateView(value, records));
        }
        else
            ledger.Publish(next.Select(item => item.Entry), policy, BuildView, batch.Checked);
        // FETCH can invalidate more records while this batch is being prepared.
        // Only consume the changes included in the successfully published batch.
        if (batch.Invalidated != null) changed.ExceptWith(batch.Invalidated);
        Console.Error.WriteLine($"Metadata rows={rows.Count} eligible={next.Count} reused={reused} deferred={deferred} reconstructed=0");
        return candidate!;
    }

    private View CreateView(Generation value, Dictionary<uint, FetchRecord> records)
    {
        var (index, issues) = Encode(value, generation + 1);
        return new(index, records, issues) { Verified = value.Items.Count(i => i.Digest.Length != 0) };
    }

    internal static (byte[] Index, byte[] Issues) Encode(Generation generation, long revision)
    {
        var ordered = generation with { FailureDetails = true, HealthV1 = true, Items = generation.Items.OrderBy(item => item.Uid).ToArray() };
        if (ordered.Validity == 0 || ordered.Next == 0 || ordered.Items.Length == 0)
            throw new InvalidDataException("Invalid mailbox generation.");
        uint last = 0;
        foreach (var item in ordered.Items)
        {
            if (item.Uid <= last || item.Uid >= ordered.Next || string.IsNullOrEmpty(item.Folder) ||
                (item.State == "verified" && (item.Digest.Length != 64 || !item.Digest.All(Uri.IsHexDigit))))
                throw new InvalidDataException("Invalid mailbox descriptor.");
            last = item.Uid;
        }
        const int limit = 32 << 20;
        // Never displace descriptors, even when the revision alone would
        // take a previously valid index over the wire limit.
        if (generation.Issues is { Count: > 0 } issues)
        {
            var bytes = (ordered with { IssuesRevision = revision }).EncodeIndex(revalidate: true);
            if (bytes.Length <= limit)
            {
                var frame = JsonSerializer.SerializeToUtf8Bytes(new { generation.Validity, IssuesRevision = revision, Issues = issues });
                if (frame.Length <= 16 << 20) return (bytes, frame);
            }
            Console.Error.WriteLine("stage=issues omitted=limit");
        }
        var descriptors = ordered.EncodeIndex(revalidate: true);
        if (descriptors.Length > limit) throw new InvalidDataException("Index too large.");
        return (descriptors, []);
    }

    private ReadOnlyMemory<byte> Stale()
    {
        requested = true;
        expires = 0;
        return default;
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private long cacheHits, retries, recovered, failures;
    public ReadOnlyMemory<byte> FailureFrame { get; private set; }
    public ReadOnlyMemory<byte> FailureDetails { get; private set; }

    private static string Timestamp(long? seconds) => seconds is >= -62135596800 and <= 253402289999
        ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value).ToOffset(TimeSpan.FromHours(3))
            .ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture)
        : "unknown";

    private void Report(uint uid, FetchRecord item, string issue, RetryFailure? failure = null,
        bool cached = false, long? elapsed = null)
    {
        bool blocked = failure is { NextAt: null };
        var bytes = System.Text.Encoding.ASCII.GetBytes(" " + issue);
        if (bytes.Length > 32) throw new InvalidDataException();
        bytes[0] = (byte)((blocked ? 0xC1 : 0xC2) + (cached ? 2 : 0));
        FailureFrame = bytes;

        var record = item.Row.Record;
        var id = record.DiagnosticMessageId;
        if (id is not { Length: > 0 and <= 320 } || !id.Contains('@') ||
            id.Any(c => c < '!' || c > '~' || c is '"' or '\\')) id = "unknown";
        long now = Now;
        string next = blocked ? "none" : Timestamp(failure?.NextAt);
        Console.Error.WriteLine($"stage=fetch uid={uid} issue={issue} failed_at={Timestamp(now)} " +
            $"message_date={Timestamp(record.SentUnixSeconds)} folder={item.Entry.Folder} message_id={id} " +
            $"attempts={failure?.Attempts ?? 0} next_retry={next} cached={(cached ? "true" : "false")}" +
            (elapsed.HasValue ? $" elapsed_ms={elapsed}" : ""));
        FailureDetails = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Issue = issue, Blocked = blocked, Cached = cached, FailedAt = now,
            Sent = record.SentUnixSeconds, MessageId = id, Attempts = failure?.Attempts ?? 0, NextAt = failure?.NextAt
        });
    }
    public string RetryStatus() => ledger.RetryStats(Now) +
        $" recovering={(worker == null ? 0 : 1)} draining={draining.Count} retries={retries} recovered={recovered} cache_hits={cacheHits} failures={failures}";

    // Version the recovery rules independently of compiler output.
    private string Key(FetchRecord item, string issue)
    {
        var key = $"{Ledger.RetryPrefix(policy, issue)}{item.Row.Hash}/{item.Entry.Revision}";
        // Never start more filesystem calls after a timed-out read.
        if (issue == "Timeout" || item.Entry.Validation is not { Relocated: true } validation) return key;
        var evidence = validation.Files.Select(stamp => stamp.Current(root));
        return key + "/" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(evidence)));
    }

    private sealed record Job(long Generation, uint Uid, FetchRecord Item, Task<Attempt> Work,
        bool Retry, Guid? Pass, uint Original);
    private bool preferRetry;
    private Guid? reconcilingPass;
    private long reconcileAfter;

    private bool CanDispatchManual()
    {
        if (!Revalidation.Reconciling) reconcilingPass = null;
        if (Degraded || !Revalidation.Running) return false;
        if (!Revalidation.Reconciling) return true;
        if (reconcilingPass != Revalidation.Status.Id)
        {
            // Wait for a publication that includes the invalidations in this batch.
            reconcilingPass = Revalidation.Status.Id;
            reconcileAfter = generation + (refresh == null ? 1 : 2);
            Stale();
        }
        return generation >= reconcileAfter;
    }

    private ReadOnlyMemory<byte> FinishJob(Job job, Attempt attempt)
    {
        var result = Finish(job.Uid, job.Item, attempt, job.Retry, out bool stale);
        if (job.Pass == Revalidation.Status.Id && Revalidation.Status.State is "running" or "paused")
            Revalidation.Complete(job.Original, stale ? CheckResult.Changed :
                result.IsEmpty ? CheckResult.Failed : CheckResult.Verified, job.Original != job.Uid);
        return result;
    }
    private Job? worker;
    // Filesystem calls can outlive a deadline. Keep them single-flight and discard late results.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, Task<Attempt>> draining = new();
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(60);

    private async Task<Attempt> TimedRead(uint uid, FetchRecord item)
    {
        var task = Task.Run(() => item.Entry.Digest.Length == 0
            ? profile.ReadPending(item.Row, item.Entry.Validation!.CatalogHash, item.Entry.Validation.Files)
            : profile.Read(item.Row.Record, null));
        try { return await task.WaitAsync(ReadBudget); }
        catch (TimeoutException)
        {
            draining[uid] = task;
            return Attempt.TimedOut(ReadBudget);
        }
    }

    // Only the RPC loop commits results. At most one retry may overlap foreground work.
    public void Schedule(uint? foregroundUid)
    {
        if (!draining.IsEmpty)
        {
            foreach (var (uidKey, task) in draining)
                if (task.IsCompleted && draining.TryRemove(uidKey, out _)) _ = task.Exception;
        }
        if (worker is { } job)
        {
            if (!job.Work.IsCompleted || (job.Uid == foregroundUid && job.Generation == generation)) return;
            worker = null;
            var attempt = job.Work.GetAwaiter().GetResult();
            if (generation == job.Generation && current?.Records.GetValueOrDefault(job.Uid) == job.Item)
                FinishJob(job, attempt);
        }
        // At every RPC boundary, even under sustained load. The foreground
        // request owns its own UID and will apply the same persisted deadline.
        if (!draining.IsEmpty || current == null) return;
        var due = ledger.DueRetry(Now);
        var manual = CanDispatchManual() && (!preferRetry || due == null) ? Revalidation.Next() : null;
        if ((manual ?? due) is not uint original) return;
        preferRetry = manual.HasValue;
        uint uid = original;
        if (manual != null && !current.Records.ContainsKey(uid))
        {
            if (ledger.ActiveUid(original) is not uint replacement)
            {
                Revalidation.Complete(original, CheckResult.Retired);
                return;
            }
            uid = replacement;
        }
        if (uid == foregroundUid) return;
        var item = current.Records.GetValueOrDefault(uid);
        if (item == null || item.Deferred || changed.Contains(item.Row.Record.RecordId))
        {
            if (manual != null)
                Revalidation.Complete(original, item?.Deferred == true ? CheckResult.Deferred : CheckResult.Changed,
                    original != uid);
            else ledger.PostponeRetry(uid, Now + 30);
            Stale();
            return;
        }
        var failure = ledger.Failure(uid);
        if (manual != null)
        {
            // Foreground fetch or normal recovery may already have resolved it.
            var scope = Revalidation.Status.Scope;
            bool pending = failure == null ? item.Entry.Digest.Length == 0 : failure.NextAt <= Now;
            bool verified = failure == null && item.Entry.Digest.Length != 0;
            if ((scope == "failed" && failure == null && uid == original) ||
                (scope == "failed" && verified) || (scope == "pending" && !pending))
            {
                Revalidation.Complete(original, verified ? CheckResult.AlreadyVerified : CheckResult.Deferred, uid != original);
                return;
            }
        }
        if (failure != null) retries++;
        worker = new(generation, uid, item, TimedRead(uid, item), failure != null,
            manual != null ? Revalidation.Status.Id : null, original);
    }

    public async ValueTask<ReadOnlyMemory<byte>> FetchAsync(uint validity, uint uid)
    {
        FailureFrame = FailureDetails = default;
        if (current == null || ledger.Validity != validity || !current.Records.TryGetValue(uid, out var item)) return default;
        if (item.Deferred || changed.Contains(item.Row.Record.RecordId)) return Stale();
        // Join an existing retry instead of racing it or returning a spurious failure.
        if (worker is { } job && job.Uid == uid && job.Generation == generation && job.Item == item)
        {
            worker = null;
            var joined = FinishJob(job, await job.Work);
            if (joined.IsEmpty && FailureFrame.IsEmpty) Report(uid, item, "Changed");
            return joined;
        }
        if (worker?.Uid == uid || draining.ContainsKey(uid))
        {
            Report(uid, item, "Recovering");
            return default;
        }
        var failure = ledger.Failure(uid);
        if (failure != null)
        {
            bool inventoryUpdated = profile.DiscoveryCompleted && (failure.Issue == "Discovery" ||
                !profile.DiscoveryCurrent && (item.Entry.Validation!.Relocated || failure.Issue is "MissingFile" or "AmbiguousBlock"));
            if (!inventoryUpdated && failure.Fingerprint == Key(item, failure.Issue) && (failure.NextAt == null || failure.NextAt > Now))
            {
                cacheHits++;
                Report(uid, item, failure.Issue, failure, cached: true);
                return default;
            }
            retries++;
        }
        if (draining.Count >= 2)
        {
            Report(uid, item, "Busy");
            return default;
        }
        var data = Finish(uid, item, await TimedRead(uid, item), failure != null, out _);
        if (data.IsEmpty && FailureFrame.IsEmpty) Report(uid, item, "Changed");
        return data;
    }

    private ReadOnlyMemory<byte> Finish(uint uid, FetchRecord item, Attempt attempt, bool retry, out bool stale)
    {
        stale = false;
        var view = current!;
        var entry = item.Entry;
        var validation = entry.Validation!;
        var record = item.Row.Record;
        bool pending = entry.Digest.Length == 0;
        var (result, files, relocated, waiting, elapsed, timeout) = attempt;
        ReadOnlyMemory<byte> Failed(string issue)
        {
            failures++;
            var failure = ledger.Fail(uid, Key(item, issue), issue, Now, result.FailureDetail);
            Report(uid, item, issue, failure, elapsed: elapsed);
            return default;
        }

        if (result.Issue == RecoveryIssue.Changed)
        {
            changed.Add(record.RecordId);
            stale = true;
            return Stale();
        }
        if (timeout) return Failed("Timeout");
        if (waiting) return Failed("Discovery");
        if (result.Issue != RecoveryIssue.None)
        {
            // Relocated blocks can appear or change without a direct-path stamp changing.
            return Failed(relocated && result.Issue == RecoveryIssue.Ambiguous ? "AmbiguousBlock" : result.Issue.ToString());
        }
        if (files == null || result.Mime.IsEmpty) return Failed("InvalidData");
        if (result.Mime.Length > 64 << 20) return Failed("LimitExceeded");
        var digest = Convert.ToHexString(SHA256.HashData(result.Mime.Span));
        if (relocated && !profile.DiscoveryCurrent || digest != result.OutputSha256 || !LiveFiles.FileStamp.Matches(root, files))
        {
            stale = true;
            return Stale();
        }
        if (pending && !LiveFiles.Candidates(root, record).SequenceEqual(attempt.RemountedCandidates ?? validation.Files))
        {
            changed.Add(record.RecordId);
            stale = true;
            return Stale();
        }
        if (!pending && (digest != entry.Digest || result.Mime.Length != entry.Size))
        {
            changed.Add(record.RecordId);
            stale = true;
            return Stale();
        }
        if (pending || !validation.Files.SequenceEqual(files))
        {
            var date = LiveProfile.MessageDate(result, validation.Cached);
            if (date == DateTimeOffset.MinValue) return Failed("InvalidData");
            var resolved = new Entry(record.RecordId, result.Revision ?? "cache-v1/" + entry.Folder,
                digest, result.Mime.Length, new DateTimeOffset(date.Date, TimeSpan.Zero).ToUnixTimeSeconds(),
                entry.Folder, new(item.Row.Hash, files, validation.Cached, relocated));
            ledger.Bind(uid, entry, resolved);
            if (pending) view.Verified++;
            view.Records[uid] = new(item.Row, resolved);
        }
        if (retry)
        {
            ledger.ClearFailure(uid);
            recovered++;
        }
        Console.Error.WriteLine($"stage=fetch elapsed_ms={elapsed} bytes={result.Mime.Length}");
        return result.Mime;
    }
}
