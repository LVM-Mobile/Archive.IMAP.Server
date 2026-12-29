using System.Text.Json;

namespace Archive.Shared;

public sealed record Descriptor(uint Uid, long Arrived, long Sent, string Digest, int Size, string Folder)
{
    public string State => Digest.Length == 0 ? "unresolved" : "verified";
}
public sealed record Generation(uint Validity, uint Next, Descriptor[] Items)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? IssuesRevision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<uint, string>? Issues { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool StatusV1 { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RevalidateV1 { get; init; }

    // Capability metadata must never displace a valid descriptor or issue revision.
    public byte[] EncodeIndex(bool revalidate = false)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this with { StatusV1 = true, RevalidateV1 = revalidate });
        if (revalidate && bytes.Length > 32 << 20) return EncodeIndex();
        return bytes.Length <= 32 << 20 ? bytes : JsonSerializer.SerializeToUtf8Bytes(this with { StatusV1 = false });
    }

    public int Version => 2;
    public bool Conditional => true;
    public bool FailureDetails { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HealthV1 { get; init; }
}
