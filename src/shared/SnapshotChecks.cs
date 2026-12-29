namespace Archive.Shared;

// Only rendering runs off the relay. The owner handles controls and checkpoints.
// Bound snapshots have immutable metadata and permit one render at a time.
internal sealed class SnapshotChecks(RevalidationJob job,
    Func<uint, uint, ValueTask<ReadOnlyMemory<byte>>> fetch) : IAsyncDisposable
{
    private sealed record Work(Guid Pass, uint Validity, uint Uid, Task<ReadOnlyMemory<byte>> Render);
    private Work? worker;
    internal bool Busy => worker != null;

    internal void Schedule()
    {
        Collect();
        if (worker != null || job.Next() is not uint uid) return;
        var status = job.Status;
        worker = new(status.Id, status.Validity, uid,
            Task.Run(async () => await fetch(status.Validity, uid)));
    }

    internal void Collect()
    {
        if (worker is not { Render.IsCompleted: true } work) return;
        worker = null;
        var result = work.Render.GetAwaiter().GetResult();
        if (work.Pass == job.Status.Id && job.Status.State is "running" or "paused")
            job.Complete(work.Uid, result.IsEmpty ? CheckResult.Failed : CheckResult.Verified);
    }

    internal async ValueTask<ReadOnlyMemory<byte>> FetchAsync(uint validity, uint uid)
    {
        if (worker is { } work)
        {
            var data = await work.Render;
            Collect();
            if (work.Validity == validity && work.Uid == uid) return data;
        }
        return await fetch(validity, uid);
    }

    public async ValueTask DisposeAsync()
    {
        if (worker is { } work) await work.Render;
        Collect();
    }
}
