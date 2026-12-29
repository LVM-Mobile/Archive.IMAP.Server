using Archive.Shared;
using System.Text.Json;

internal static class ReaderContract
{
    internal static async Task CheckBoundSnapshot(IArchiveReader reader, int accepted, int unsupported, int failed)
    {
        var before = reader.Status;
        var index = await reader.IndexAsync();
        var generation = JsonSerializer.Deserialize<Generation>(index)!;
        if (!generation.RevalidateV1 || !generation.StatusV1 || !ReferenceEquals(index, await reader.IndexAsync()) ||
            reader is ILiveArchiveReader || reader.Info.Format.Length == 0 ||
            before.State != ReaderState.Ready || before.Activity != ReaderActivity.Idle ||
            before.Progress != null || before.Generation != 1 || generation.Items.Length != accepted ||
            before.Counts != new ReaderCounts((long)accepted + unsupported, accepted, accepted, unsupported, failed) ||
            !(await reader.FetchAsync(0, 0)).IsEmpty || before != reader.Status)
            throw new InvalidDataException("Snapshot reader contract failed.");
        var checks = ((IRevalidationReader)reader).Revalidation;
        if (!checks.Control(RevalidationCommand.Pending) || checks.Status.Total != 0 ||
            !checks.Control(RevalidationCommand.Failed) || checks.Status.Total != 0 ||
            !checks.Control(RevalidationCommand.All) || checks.Status.Total != accepted ||
            checks.Next() != 1 || !checks.Control(RevalidationCommand.Cancel))
            throw new InvalidDataException("Snapshot revalidation contract failed.");
    }
}
