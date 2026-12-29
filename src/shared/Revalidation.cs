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

public enum CheckResult { Verified, Failed, Skipped }

public sealed record RevalidationStatus(Guid Id, uint Validity, string State, string Scope,
    DateTimeOffset StartedAt, int Total, int Verified = 0, int Failed = 0, int Skipped = 0)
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
            var saved = Load<RevalidationStatus>(path);
            if (saved.Validity != validity) return;
            if (saved.State is not ("running" or "paused" or "completed" or "cancelled") ||
                saved.Scope is not ("pending" or "failed" or "all") || saved.Id == Guid.Empty ||
                saved.Verified < 0 || saved.Failed < 0 || saved.Skipped < 0 ||
                (long)saved.Verified + saved.Failed + saved.Skipped > saved.Total ||
                (saved.Completed == saved.Total) != (saved.State == "completed")) throw new InvalidDataException();
            if (saved.State is "running" or "paused")
            {
                var plan = Load<Plan>(path + ".uids");
                if (plan.Id != saved.Id || plan.Uids == null || plan.Uids.Length != saved.Total)
                    throw new InvalidDataException();
                Validate(plan.Uids);
                targets = plan.Uids;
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

    private void Commit(RevalidationStatus value)
    {
        Save(path, value);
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
                DateTimeOffset.UtcNow, uids.Length));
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
        return targets[Status.Completed];
    }

    public void Complete(uint uid, CheckResult result)
    {
        if (!(Running || Status.State == "paused") || targets[Status.Completed] != uid)
            throw new InvalidOperationException();
        var next = result switch
        {
            CheckResult.Verified => Status with { Verified = Status.Verified + 1 },
            CheckResult.Failed => Status with { Failed = Status.Failed + 1 },
            _ => Status with { Skipped = Status.Skipped + 1 }
        };
        if (next.Completed == next.Total) next = next with { State = "completed" };
        try { Commit(next); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = Status with { State = "error" };
            Console.Error.WriteLine("stage=revalidate error=checkpoint");
        }
    }
}
