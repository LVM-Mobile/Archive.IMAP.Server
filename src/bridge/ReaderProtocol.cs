/// <summary>A mailbox serialized by the relay. Resource ownership remains with the caller.</summary>
internal interface IMailbox
{
    /// <summary>Returns the same immutable array instance until the generation changes.</summary>
    Task<byte[]> IndexAsync();

    /// <summary>Returns nonempty MIME bytes on success or empty memory when unavailable.</summary>
    ValueTask<ReadOnlyMemory<byte>> FetchAsync(uint validity, uint uid);
}

/// <summary>Optional live recovery, health and classified failure capabilities.</summary>
internal interface ILiveMailbox : IMailbox
{
    uint Validity { get; }
    bool Degraded { get; }
    string Diagnostics();
    string Status();
    void Schedule(uint? foregroundUid);
    ReadOnlyMemory<byte> IssueFrame { get; }
    ReadOnlyMemory<byte> FailureFrame { get; }
    ReadOnlyMemory<byte> FailureDetails { get; }
}

internal sealed record Descriptor(uint Uid, long Arrived, long Sent, string Digest, int Size, string Folder)
{
    public string State => Digest.Length == 0 ? "unresolved" : "verified";
}
internal sealed record Generation(uint Validity, uint Next, Descriptor[] Items)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? IssuesRevision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<uint, string>? Issues { get; init; }
    public int Version => 2;
    public bool Conditional => true;
    public bool FailureDetails { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HealthV1 { get; init; }
}
