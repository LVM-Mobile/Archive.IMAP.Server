using Archive.Shared;
using System.Security.Cryptography;
using System.Text.Json;
using OfficeIMO.Email;
using OfficeIMO.Email.Store;

internal sealed class OlmMailbox : IRevalidationReader
{
    private const int MaxArchive = 512 << 20;
    private const long WireLimit = 64L << 20;
    private static readonly EmailWriterOptions Writer = new(EmailConversionLossPolicy.Warn,
        includeBccHeader: true, maxOutputBytes: WireLimit);
    private readonly List<Row> rows = [];
    private readonly string snapshot;
    private byte[]? index;
    private uint validity;
    private sealed record Row(string Source, EmailDocument Message, Descriptor Metadata);
    private sealed class UnsupportedMime : Exception;
    internal sealed record Manifest(string Archive, string Renderer, string Mapping, uint Validity, long Arrived);
    public RevalidationJob Revalidation { get; private set; } = null!;
    public ReaderInfo Info { get; } = ReaderInfo.For<OlmMailbox>("Olm", "OLM");
    public ReaderStatus Status { get; private set; } = ReaderStatus.Initializing;
    public int Accepted => rows.Count;
    public int Unsupported { get; private set; }
    public int ConversionFailures { get; private set; }
    public int Warnings { get; private set; }

    internal OlmMailbox(string path)
    {
        byte[] bytes = ReadSnapshot(path);
        snapshot = Convert.ToHexString(SHA256.HashData(bytes));
        var options = new EmailStoreReaderOptions(
            maxInputBytes: MaxArchive,
            maxFolderCount: 10000,
            maxItemCount: 100000,
            maxDecodedPropertyBytesPerItem: WireLimit,
            maxAttachmentsPerItem: 1024,
            maxAttachmentBytes: WireLimit,
            maxTotalAttachmentBytes: MaxArchive,
            retainAttachmentContent: true,
            maxArchiveEntryBytes: WireLimit,
            maxArchiveDecodedBytes: MaxArchive,
            maxXmlCharactersPerItem: 64 << 20,
            maxMessageBytes: WireLimit);
        using var input = new MemoryStream(bytes, writable: false);
        var result = new EmailStoreReader(options).Read(input, Path.GetFileName(path));
        if (result.Store.Format != EmailStoreFormat.Olm) throw new NotSupportedException();
        if (result.HasErrors) throw new InvalidDataException();
        Warnings = result.Diagnostics.Count(diagnostic => diagnostic.Severity == EmailStoreDiagnosticSeverity.Warning);
        foreach (var folder in result.Store.Folders)
        {
            foreach (var item in folder.Items)
            {
                var message = item.Document;
                if (item.IsAssociated || item.IsOrphaned || message.OutlookItemKind != OutlookItemKind.Message ||
                    !string.Equals(message.MessageClass, "IPM.Note", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrEmpty(item.Id))
                {
                    Unsupported++;
                    continue;
                }
                byte[] wire;
                long seconds;
                try { wire = Render(message, out seconds); }
                catch (Exception ex) when (ex is UnsupportedMime or InvalidDataException or FormatException or NotSupportedException)
                {
                    Unsupported++;
                    ConversionFailures++;
                    continue;
                }
                rows.Add(new(item.Id, message, new(0, 0, seconds, Convert.ToHexString(SHA256.HashData(wire)),
                    wire.Length, "OLM")));
            }
        }
        rows.Sort((a, b) => StringComparer.Ordinal.Compare(a.Source, b.Source));
    }

    private static byte[] ReadSnapshot(string path)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length is <= 0 or > MaxArchive) throw new InvalidDataException();
        var bytes = new byte[(int)source.Length];
        source.ReadExactly(bytes);
        var digest = SHA256.HashData(bytes);
        source.Position = 0;
        if (!SHA256.HashData(source).AsSpan().SequenceEqual(digest)) throw new IOException();
        return bytes;
    }

    private static byte[] Render(EmailDocument message, out long sent)
    {
        DateTimeOffset? date = message.Date;
        if (date == null) date = message.ReceivedDate;
        if (date == null) throw new UnsupportedMime();
        using var output = new MemoryStream();
        var write = message.Save(output, EmailFileFormat.Eml, Writer);
        if (write.HasErrors || write.BytesWritten != output.Length || output.Length == 0 ||
            write.DiagnosticCodes.Any(code => code != "EMAIL_OLM_METADATA_NOT_REPRESENTED"))
            throw new UnsupportedMime();
        sent = date.Value.ToUnixTimeSeconds();
        return output.ToArray();
    }

    internal void Bind(string path, bool create, bool allowPartial)
    {
        if (index != null || Accepted == 0 || ((Unsupported != 0 || Warnings != 0) && !allowPartial))
            throw new InvalidOperationException();
        var renderer = $"olm-v1/{typeof(EmailStoreReader).Assembly.GetName().Version}/{Environment.Version}";
        var state = create
            ? new Manifest(snapshot, renderer, "", (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue),
                DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            : JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(path));
        if (state == null || state.Archive != snapshot || state.Renderer != renderer ||
            state.Validity == 0 || state.Arrived <= 0 || state.Arrived > 253402300799)
            throw new InvalidDataException();
        var items = rows.Select((row, i) => row.Metadata with { Uid = (uint)i + 1, Arrived = state.Arrived }).ToArray();
        var mapping = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            state.Validity,
            Rows = rows.Select((row, i) => new { row.Source, Metadata = items[i] })
        })));
        if (!create && state.Mapping != mapping) throw new InvalidDataException();
        state = state with { Mapping = mapping };
        var candidate = new Generation(state.Validity, (uint)items.Length + 1, items).EncodeIndex(revalidate: true);
        if (candidate.Length > 32 << 20) throw new InvalidDataException();
        if (create) CommitManifest(path, state);
        validity = state.Validity;
        Revalidation = RevalidationJob.ForSnapshot(path, validity, Accepted);
        index = candidate;
        Status = ReaderStatus.Bound(Accepted, Unsupported, ConversionFailures);
    }

    private static void CommitManifest(string path, Manifest state)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, state);
                file.Flush(true);
            }
            File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }

    public Task<byte[]> IndexAsync() => Task.FromResult(index ?? throw new InvalidOperationException());

    public ValueTask<ReadOnlyMemory<byte>> FetchAsync(uint requested, uint uid)
    {
        if (index == null || validity != requested || uid == 0 || uid > rows.Count) return default;
        var row = rows[(int)uid - 1];
        byte[] wire;
        try { wire = Render(row.Message, out _); }
        catch (Exception ex) when (ex is UnsupportedMime or IOException or InvalidDataException or FormatException)
        {
            Console.Error.WriteLine($"stage=olm-fetch error={ex.GetType().Name}");
            return default;
        }
        if (wire.Length != row.Metadata.Size || Convert.ToHexString(SHA256.HashData(wire)) != row.Metadata.Digest)
            return default;
        return new(wire);
    }
}
