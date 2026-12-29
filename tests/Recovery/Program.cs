using Archive.Shared;
using System.Text.Json;

static void Require(bool condition)
{
    if (!condition) throw new InvalidDataException("Regression check failed.");
}

static void CheckSize()
{
    const int limit = 32 << 20;
    var digest = new string('A', 64);
    var items = Enumerable.Range(1, 165000).Select(i =>
        new Descriptor((uint)i, 1700000000, 1700000000, digest, 1024, "Folder-10")).ToArray();
    var generation = new Generation(1700000000, 165001, items);
    var marked = generation with { Issues = items.ToDictionary(d => d.Uid, _ => "MissingPart") };
    // At the size limit the optional status capability must yield to the descriptors.
    int original = JsonSerializer.SerializeToUtf8Bytes(generation with { FailureDetails = true, HealthV1 = true }).Length;
    var encoded = Mailbox.Encode(marked, 2);
    Require(encoded.Index.Length < limit && encoded.Issues.Length <= 16 << 20);
    using (var doc = JsonDocument.Parse(encoded.Issues))
    {
        Require(doc.RootElement.GetProperty("IssuesRevision").GetInt64() == 2);
        Require(doc.RootElement.GetProperty("Issues").EnumerateObject().Count() == items.Length);
    }
    Console.WriteLine($"165000 markers, descriptor bytes={encoded.Index.Length}, separate bytes={encoded.Issues.Length}");
    foreach (int delta in new[] { -1, 0, 1 })
    {
        items[0] = items[0] with { Folder = new string('F', limit - original + delta + "Folder-10".Length) };
        try
        {
            var result = Mailbox.Encode(marked, 3);
            Require(delta <= 0 && result.Index.Length == limit + delta && result.Issues.Length == 0);
        }
        catch (InvalidDataException e) when (delta == 1 && e.Message == "Index too large.") { }
    }
}

static void CheckRevalidation()
{
    var dir = Directory.CreateTempSubdirectory();
    try
    {
        using var ledger = new Ledger(Path.Combine(dir.FullName, "ledger.sqlite"), "fixture");
        ledger.InitRetries();
        Entry Row(int id, string digest = "") => new(id, "pending/test", digest, digest.Length == 0 ? 0 : 1,
            1, "Folder-1", new Validation(new string('A', 64), [], false, false));
        var index = ledger.Publish([Row(1), Row(2), Row(3), Row(4, new string('B', 64)), Row(5)]);
        uint Uid(int i) => index.Items[i-1].Uid;
        ledger.Fail(Uid(2), "missing", "MissingPart", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), null);
        ledger.Fail(Uid(3), "blocked", "InvalidData", 10, null);
        ledger.Fail(Uid(5), "due", "MissingPart", 10, null);
        var job = ledger.CreateRevalidation();
        Require(job.Status.State == "idle" && job.Control(RevalidationCommand.Pending));
        Require(job.Status.Total == 2 && job.Next() == Uid(1) && job.Next() == null);
        job.Complete(Uid(1), CheckResult.Verified);
        Require(job.Control(RevalidationCommand.Pending) && job.Status.Completed == 1);
        Require(!job.Control(RevalidationCommand.All) && job.Control(RevalidationCommand.Pause));
        job = ledger.CreateRevalidation();
        Require(job.Status.State == "paused" && job.Next() == null && job.Control(RevalidationCommand.Resume));
        Require(job.Next() == Uid(5));
        job.Complete(Uid(5), CheckResult.Failed);
        Require(job.Status is { State: "completed", Verified: 1, Failed: 1 });
        Require(job.Control(RevalidationCommand.Failed) && job.Status.Total == 3);
        Require(ledger.CreateRevalidation().Next() == Uid(2));
        Require(job.Control(RevalidationCommand.Cancel) && ledger.CreateRevalidation().Status.State == "cancelled");
        Require(job.Control(RevalidationCommand.All) && job.Status.Total == 5);
        Require(ledger.Failure(Uid(3))?.NextAt == null && ledger.RetiredCount() == 0);
        string file = Path.Combine(dir.FullName, "state");
        var snapshot = new RevalidationJob(file, 1, _ => []);
        Require(snapshot.Control(RevalidationCommand.All) && snapshot.Status.State == "completed");
        Require(new RevalidationJob(file, 2, _ => []).Status.State == "idle");
        File.WriteAllText(file, "{");
        Require(new RevalidationJob(file, 1, _ => []).Status.State == "error");
    }
    finally { dir.Delete(true); }
}

static void CheckReconciliation()
{
    var dir = Directory.CreateTempSubdirectory();
    try
    {
        var path = Path.Combine(dir.FullName, "state");
        RevalidationJob Open() => new(path, 1, _ => [1, 2, 3, 4, 5]);
        var job = Open();
        Require(job.Control(RevalidationCommand.Pending));
        job.Complete(1, CheckResult.Changed);
        job.Complete(2, CheckResult.AlreadyVerified);
        Require(job.Control(RevalidationCommand.Pause));
        job = Open();
        Require(job.Status.Completed == 1 && job.Control(RevalidationCommand.Resume) && job.Next() == 3);
        job.Complete(3, CheckResult.Retired);
        job.Complete(4, CheckResult.Changed);
        job.Complete(5, CheckResult.Deferred);
        job = Open();
        Require(job.Reconciling && job.Next() == 1);
        job.Complete(1, CheckResult.Verified, replaced: true);
        job = Open();
        Require(job.Reconciling && job.Next() == 4);
        job.Complete(4, CheckResult.Changed);
        Require(Open().Status is { State: "completed", Completed: 5, Skipped: 4, Verified: 1,
            AlreadyVerified: 1, Changed: 1, Deferred: 1, Retired: 1, Replaced: 1 });
        Require(job.Control(RevalidationCommand.All) && !job.Reconciling && job.Status.Replaced == 0);

        RevalidationJob Large() => new(Path.Combine(dir.FullName, "large"), 1,
            _ => Enumerable.Range(1, 129).Select(i => (uint)i).ToArray());
        var large = Large();
        Require(large.Control(RevalidationCommand.Pending));
        for (uint uid = 1; uid <= 128; uid++) large.Complete(uid, CheckResult.Changed);
        large = Large();
        Require(large.Reconciling && large.Next() == 1);
        large.Complete(1, CheckResult.Changed);
        large = Large();
        Require(large.Reconciling && large.Next() == 2);
        for (uint uid = 2; uid <= 128; uid++) large.Complete(uid, CheckResult.Verified);
        large = Large();
        Require(!large.Reconciling && large.Next() == 129);
        large.Complete(129, CheckResult.Verified);
        Require(large.Status is { State: "completed", Changed: 1, Verified: 128 });

        using var ledger = new Ledger(Path.Combine(dir.FullName, "ledger.sqlite"), "fixture");
        ledger.InitRetries();
        Entry Row(int id, string revision) => new(id, revision, "", 0, 1, "Folder-1",
            new Validation(new string('A', 64), [], false, false));
        var old = ledger.Publish([Row(1, "a"), Row(2, "b")]);
        var next = ledger.Publish([Row(1, "c"), Row(3, "d")]);
        Require(old.Items[0].Uid != next.Items[0].Uid && ledger.ActiveUid(old.Items[0].Uid) == next.Items[0].Uid);
        Require(ledger.ActiveUid(old.Items[1].Uid) == null);
    }
    finally { dir.Delete(true); }
}

static async Task CheckSnapshotWorker()
{
    var dir = Directory.CreateTempSubdirectory();
    try
    {
        var job = RevalidationJob.ForSnapshot(Path.Combine(dir.FullName, "manifest"), 1, 1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int calls = 0;
        ValueTask<ReadOnlyMemory<byte>> Render(uint validity, uint uid)
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            Require(release.Wait(TimeSpan.FromSeconds(10)));
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 });
        }
        await using var checks = new SnapshotChecks(job, Render);
        Require(job.Control(RevalidationCommand.All));
        checks.Schedule();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            checks.Schedule();
            Require(checks.Busy && calls == 1 && job.Control(RevalidationCommand.Pause));
            Require(job.Control(RevalidationCommand.Cancel) && job.Control(RevalidationCommand.All));
            var fetch = checks.FetchAsync(1, 1);
            Require(!fetch.IsCompleted);
            release.Set();
            Require(!(await fetch).IsEmpty && calls == 1 && job.Status.Completed == 0);
        }
        finally { release.Set(); }
    }
    finally { dir.Delete(true); }
}

static void CheckMigration()
{
    const string policy = "verification-v1/native=True/cache=True";
    using var ledger = new Ledger(":memory:", "fixture");
    ledger.InitRetries();
    var entry = new Entry(1, "pending/test", "", 0, 1, "Folder-1", new Validation(new string('A',64), [], false, false));
    uint uid = ledger.Publish([entry], policy).Items.Single().Uid;
    var legacy = ledger.Fail(uid, $"{Guid.NewGuid()}/{policy}/suffix", "InvalidData", 1, null);
    var saved = ledger.ReadPublished()!;
    void Reject(Generation g) => throw new OperationCanceledException();
    try { ledger.Publish([entry], policy, Reject); }
    catch (OperationCanceledException) { }
    Require(ledger.Failure(uid) == legacy);
    try { ledger.Republish(saved, null, g => { Reject(g); return g; }); }
    catch (OperationCanceledException) { }
    Require(ledger.Failure(uid) == legacy);
    ledger.Republish(saved, null, g => g);
    var expected = legacy with { Fingerprint = Ledger.RetryPrefix(policy, legacy.Issue) + "suffix" };
    Require(ledger.Failure(uid) == expected);
    ledger.Republish(saved, null, g => g);
    Require(ledger.Failure(uid) == expected);
}

foreach (var diagnostics in new Func<string>[] { () => new string('x', 2048), () => throw new IOException() })
{
    var status = ReaderRelay.StatusFrame(new DiagnosticFixture(diagnostics));
    Require(status.Length is > 0 and <= 1024);
    using var doc = JsonDocument.Parse(status);
    Require(doc.RootElement.GetProperty("diagnostics").ValueKind == JsonValueKind.Null);
    Require(doc.RootElement.GetProperty("status").GetProperty("counts").GetProperty("published").GetInt64() == 3);
}
CheckRevalidation();
CheckReconciliation();
await CheckSnapshotWorker();
CheckMigration();
CheckSize();
Console.WriteLine("Recovery protocol and migration checks passed.");

sealed class DiagnosticFixture(Func<string> diagnostics) : ILiveArchiveReader
{
    public ReaderInfo Info { get; } = new("Fixture", "1.0", "Test");
    public ReaderStatus Status => ReaderStatus.Bound(3, 0, 0);
    public uint Validity => 1;
    public bool Degraded => false;
    public string Diagnostics() => diagnostics();
    public string RetryStatus() => "";
    public void Schedule(uint? foregroundUid) => throw new NotSupportedException();
    public ReadOnlyMemory<byte> IssueFrame => default;
    public ReadOnlyMemory<byte> FailureFrame => default;
    public ReadOnlyMemory<byte> FailureDetails => default;
    public Task<byte[]> IndexAsync() => throw new NotSupportedException();
    public ValueTask<ReadOnlyMemory<byte>> FetchAsync(uint validity, uint uid) => throw new NotSupportedException();
}
