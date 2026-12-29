namespace Archive.Shared;

/// <summary>A mailbox serialized by the relay. Resource ownership remains with the caller.</summary>
public interface IArchiveReader
{
    ReaderInfo Info { get; }
    /// <summary>Immutable snapshot sampled on the relay owner. Never scans the archive or ledger.</summary>
    ReaderStatus Status { get; }

    /// <summary>Returns the same immutable array instance until the generation changes.</summary>
    Task<byte[]> IndexAsync();

    /// <summary>Returns nonempty MIME bytes on success or empty memory when unavailable.</summary>
    ValueTask<ReadOnlyMemory<byte>> FetchAsync(uint validity, uint uid);
}

/// <summary>Optional live recovery, health and classified failure capabilities.</summary>
public interface ILiveArchiveReader : IArchiveReader
{
    uint Validity { get; }
    bool Degraded { get; }
    string Diagnostics();
    string RetryStatus();
    void Schedule(uint? foregroundUid);
    ReadOnlyMemory<byte> IssueFrame { get; }
    ReadOnlyMemory<byte> FailureFrame { get; }
    ReadOnlyMemory<byte> FailureDetails { get; }
}
