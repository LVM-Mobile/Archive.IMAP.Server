using System.Text.Json;
using System.Text.Json.Serialization;

namespace Archive.Shared;

public sealed record ReaderInfo(string Name, string Version, string Format)
{
    public static ReaderInfo For<T>(string name, string format) =>
        new(name, typeof(T).Assembly.GetName().Version!.ToString(), format);
}

[JsonConverter(typeof(JsonStringEnumConverter<ReaderState>))]
public enum ReaderState { Initializing, Ready, Degraded, Unavailable, Closed }

[JsonConverter(typeof(JsonStringEnumConverter<ReaderActivity>))]
public enum ReaderActivity { Idle, Scanning, Reading, Recovering, Refreshing, Revalidating }

/// <summary>Published generation only. Null means unknown. Failed conversions are a subset of unsupported items.</summary>
public sealed record ReaderCounts(long? Total, long Published, long? Verified, long? Unsupported, long? Failed);

/// <summary>One phase of ongoing work, independent of the published counts.</summary>
public sealed record ReaderProgress(string Phase, long Completed, long? Total, DateTimeOffset StartedAt);

public sealed record ReaderStatus(ReaderState State, ReaderActivity Activity, long Generation,
    ReaderCounts Counts, ReaderProgress? Progress = null)
{
    public static ReaderStatus Initializing { get; } =
        new(ReaderState.Initializing, ReaderActivity.Scanning, 0, new(null, 0, 0, null, null));

    public static ReaderStatus Bound(int accepted, int unsupported, int failed) =>
        new(ReaderState.Ready, ReaderActivity.Idle, 1,
            new((long)accepted + unsupported, accepted, accepted, unsupported, failed));
}
