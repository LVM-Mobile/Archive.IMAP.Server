using System.Text.Json;

namespace Archive.Shared;

public interface IRevalidationReader : IArchiveReader
{
    RevalidationJob Revalidation { get; }
}

public enum RevalidationCommand : uint
{
    Status = 9, Pending, Failed, All, Pause, Resume, Cancel
}

public enum CheckResult { Verified, Failed, AlreadyVerified, Changed, Deferred, Retired }

public sealed record RevalidationStatus(Guid Id, uint Validity, string State, string Scope,
    DateTimeOffset StartedAt, int Total, int Verified = 0, int Failed = 0, int Skipped = 0,
    int AlreadyVerified = 0, int Changed = 0, int Deferred = 0, int Retired = 0, int Replaced = 0)
{
    public int Completed => Verified + Failed + Skipped;
}

// Owned by the serialized relay. A fixed UID list keeps new arrivals out of a
// pass. Only the small cursor is replaced per result. Never checkpoint MIME.
public sealed class RevalidationJob
{
    private sealed record Plan(Guid Id, uint[] Uids);
    private readonly string path;
    private readonly Func<RevalidationCommand, uint[]> select;
    private uint[] targets = [];
    // Queue original UIDs, never replacement bindings. Drain once per batch.
    private const int BatchLimit = 128;
    private uint[] queue = [];
    public bool Reconciling { get; private set; }
    private long nextStart;
    public RevalidationStatus Status { get; private set; }
    public bool Running => Status.State == "running";

    public static RevalidationJob ForSnapshot(string manifest, uint validity, int count) =>
        new(manifest + ".revalidation", validity, scope => scope == RevalidationCommand.All
            ? Enumerable.Range(1, count).Select(i => (uint)i).ToArray() : []);

    public RevalidationJob(string path, uint validity, Func<RevalidationCommand, uint[]> select)
    {
        this.path = path;
        this.select = select;
        Status = new(Guid.Empty, validity, "idle", "none", default, 0);
        if (!File.Exists(path)) return;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            var saved = json.RootElement.Deserialize<RevalidationStatus>() ?? throw new InvalidDataException();
            if (saved.Validity != validity) return;
            if (saved.State is not ("running" or "paused" or "completed" or "cancelled") ||
                saved.Scope is not ("pending" or "failed" or "all") || saved.Id == Guid.Empty ||
                saved.Verified < 0 || saved.Failed < 0 || saved.Skipped < 0 ||
                saved.AlreadyVerified < 0 || saved.Changed < 0 || saved.Deferred < 0 || saved.Retired < 0 ||
                (long)saved.AlreadyVerified + saved.Changed + saved.Deferred + saved.Retired > saved.Skipped ||
                saved.Replaced < 0 || saved.Replaced > saved.Completed ||
                (long)saved.Verified + saved.Failed + saved.Skipped > saved.Total ||
                (saved.Completed == saved.Total) != (saved.State == "completed")) throw new InvalidDataException();
            if (saved.State is "running" or "paused")
            {
                var plan = Load<Plan>(path + ".uids");
                if (plan.Id != saved.Id || plan.Uids == null || plan.Uids.Length != saved.Total)
                    throw new InvalidDataException();
                Validate(plan.Uids);
                targets = plan.Uids;
                if (json.RootElement.TryGetProperty("Queue", out var pending))
                {
                    var batch = pending.Deserialize<uint[]>() ?? throw new InvalidDataException();
                    Validate(batch);
                    if (batch.Length is 0 or > BatchLimit || batch.Length > saved.Total - saved.Completed ||
                        batch.Any(uid => Array.BinarySearch(targets, 0, saved.Completed + batch.Length, uid) < 0))
                        throw new InvalidDataException();
                    queue = batch;
                    Reconciling = batch.Length == BatchLimit || saved.Completed + batch.Length == saved.Total ||
                        json.RootElement.TryGetProperty("Draining", out var flag) && flag.ValueKind == JsonValueKind.True;
                }
            }
            Status = saved;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
        {
            // A damaged checkpoint must never prevent normal IMAP service.
            Status = Status with { State = "error" };
        }
    }

    private static T Load<T>(string file) where T : class =>
        JsonSerializer.Deserialize<T>(File.ReadAllBytes(file)) ?? throw new InvalidDataException();

    private static void Validate(uint[] uids)
    {
        uint last = 0;
        foreach (var uid in uids)
        {
            if (uid <= last) throw new InvalidDataException();
            last = uid;
        }
    }

    private static void Save<T>(string file, T value)
    {
        string temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value);
                stream.Flush(true);
            }
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }

    private void Commit(RevalidationStatus value, uint[]? batch = null)
    {
        batch ??= queue;
        bool drain = batch.Length > 0 && (Reconciling || batch.Length == BatchLimit ||
            value.Completed + batch.Length == value.Total);
        if (batch.Length == 0) Save(path, value);
        else
        {
            // Keep the checkpoint flat and the private UID queue off the wire.
            var json = JsonSerializer.SerializeToNode(value)!.AsObject();
            json["Queue"] = JsonSerializer.SerializeToNode(batch);
            json["Draining"] = drain;
            Save(path, json);
        }
        queue = batch;
        Reconciling = drain;
        Status = value;
    }

    public bool Control(RevalidationCommand command)
    {
        if (command == RevalidationCommand.Status) return true;
        if (command is RevalidationCommand.Pending or RevalidationCommand.Failed or RevalidationCommand.All)
        {
            string scope = command.ToString().ToLowerInvariant();
            if (Running || Status.State == "paused") return Status.Scope == scope && Running;
            var uids = select(command);
            Validate(uids);
            var id = Guid.NewGuid();
            Save(path + ".uids", new Plan(id, uids));
            Commit(new(id, Status.Validity, uids.Length == 0 ? "completed" : "running", scope,
                DateTimeOffset.UtcNow, uids.Length), []);
            targets = uids;
            return true;
        }
        string? state = command switch
        {
            RevalidationCommand.Pause when Running => "paused",
            RevalidationCommand.Resume when Status.State == "paused" => "running",
            RevalidationCommand.Cancel when Running || Status.State == "paused" => "cancelled",
            _ => null
        };
        if (state == null) return false;
        Commit(Status with { State = state });
        return true;
    }

    // One new check per second at most, even under constant foreground RPCs.
    public uint? Next()
    {
        if (!Running || Environment.TickCount64 < nextStart) return null;
        nextStart = Environment.TickCount64 + 1000;
        return Current;
    }

    private uint Current => Reconciling ? queue[0] : targets[Status.Completed + queue.Length];

    public void Complete(uint uid, CheckResult result, bool replaced = false)
    {
        if (!(Running || Status.State == "paused") || Current != uid)
            throw new InvalidOperationException();
        if (result == CheckResult.Changed && !Reconciling)
        {
            SaveProgress(Status, [.. queue, uid]);
            return;
        }
        var skipped = Status with { Skipped = Status.Skipped + 1 };
        var next = result switch
        {
            CheckResult.Verified => Status with { Verified = Status.Verified + 1 },
            CheckResult.Failed => Status with { Failed = Status.Failed + 1 },
            CheckResult.AlreadyVerified => skipped with { AlreadyVerified = Status.AlreadyVerified + 1 },
            CheckResult.Changed => skipped with { Changed = Status.Changed + 1 },
            CheckResult.Deferred => skipped with { Deferred = Status.Deferred + 1 },
            CheckResult.Retired => skipped with { Retired = Status.Retired + 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(result))
        };
        if (next.Completed == next.Total) next = next with { State = "completed" };
        if (replaced) next = next with { Replaced = next.Replaced + 1 };
        SaveProgress(next, Reconciling ? queue[1..] : queue);
    }

    private void SaveProgress(RevalidationStatus next, uint[] batch)
    {
        try { Commit(next, batch); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = Status with { State = "error" };
            Console.Error.WriteLine("stage=revalidate error=checkpoint");
        }
    }
}
