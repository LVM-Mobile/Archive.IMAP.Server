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
