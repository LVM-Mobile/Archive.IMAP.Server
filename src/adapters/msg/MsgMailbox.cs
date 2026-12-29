using Archive.Shared;
using System.Security.Cryptography;
using System.Text.Json;
using Meziantou.Framework.Email.Mapi;
using Meziantou.Framework.Email.Storage;

internal sealed class MsgMailbox : IRevalidationReader
{
    private const int MaxFile = 64 << 20;
    private const long MaxArchive = 512L << 20;
    private readonly List<Row> rows = [];
    private readonly string snapshot;
    private byte[]? index;
    private uint validity;
    private sealed record Row(string Source, MapiMessage Message, Descriptor Metadata);
    private sealed record SourceFile(string Path, int Size, string Digest);
    internal sealed record Manifest(string Archive, string Renderer, string Mapping, uint Validity, long Arrived);
    public RevalidationJob Revalidation { get; private set; } = null!;
    public ReaderInfo Info { get; } = ReaderInfo.For<MsgMailbox>("Msg", "MSG");
    public ReaderStatus Status { get; private set; } = ReaderStatus.Initializing;
    public int Accepted => rows.Count;
    public int Unsupported { get; private set; }
    public int ConversionFailures { get; private set; }

    internal MsgMailbox(string path)
    {
        string root = Path.GetFullPath(path);
        string parent;
        string[] paths;
        if (File.Exists(root))
        {
            if (!string.Equals(Path.GetExtension(root), ".msg", StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new NotSupportedException();
            parent = Path.GetDirectoryName(root) ?? throw new InvalidDataException();
            paths = [root];
        }
        else if (Directory.Exists(root))
        {
            parent = root;
            paths = Directory.EnumerateFiles(root, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).Where(file => string.Equals(Path.GetExtension(file), ".msg", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal).ToArray();
        }
        else throw new FileNotFoundException();
        if (paths.Length > 100000) throw new InvalidDataException();

        var files = new List<SourceFile>(paths.Length);
        long total = 0;
        foreach (string file in paths)
        {
            string relative = Path.GetRelativePath(parent, file).Replace(Path.DirectorySeparatorChar, '/');
            byte[] bytes = ReadSnapshot(file);
            if ((total += bytes.Length) > MaxArchive) throw new InvalidDataException();
            string digest = Convert.ToHexString(SHA256.HashData(bytes));
            files.Add(new(relative, bytes.Length, digest));
            if (MsgFile.IsTemplate(bytes)) throw new NotSupportedException();
            var item = MsgFile.Load(bytes, new PstReadOptions { MaxPropertySize = PstMime.Limit });
            if (!PstMime.Supported(item)) { Unsupported++; continue; }
            byte[] wire;
            long seconds;
            try { wire = PstMime.Render(item, out seconds); }
            catch (Exception ex) when (ex is PstMime.UnsupportedMime or FormatException or
                Meziantou.Framework.Email.UnsupportedEmailFeatureException)
            {
                Unsupported++;
                ConversionFailures++;
                continue;
            }
            rows.Add(new(relative, item, new(0, 0, seconds, Convert.ToHexString(SHA256.HashData(wire)),
                wire.Length, "MSG")));
        }
        rows.Sort((a, b) => StringComparer.Ordinal.Compare(a.Source, b.Source));
        snapshot = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(files)));
    }

    private static byte[] ReadSnapshot(string path)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length is <= 0 or > MaxFile) throw new InvalidDataException();
        var bytes = new byte[(int)source.Length];
        source.ReadExactly(bytes);
        var digest = SHA256.HashData(bytes);
        source.Position = 0;
        if (!SHA256.HashData(source).AsSpan().SequenceEqual(digest)) throw new IOException();
        return bytes;
    }

    internal void Bind(string path, bool create, bool allowPartial)
    {
        if (index != null || Accepted == 0 || (Unsupported != 0 && !allowPartial))
            throw new InvalidOperationException();
        var renderer = $"msg-v1/{typeof(MsgFile).Assembly.GetName().Version}/{typeof(MimeKit.MimeMessage).Assembly.GetName().Version}/{Environment.Version}";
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
        try { wire = PstMime.Render(row.Message, out _); }
        catch (Exception ex) when (ex is PstMime.UnsupportedMime or IOException or InvalidDataException or
            FormatException or Meziantou.Framework.Email.EmailException)
        {
            Console.Error.WriteLine($"stage=msg-fetch error={ex.GetType().Name}");
            return default;
        }
        if (wire.Length != row.Metadata.Size || Convert.ToHexString(SHA256.HashData(wire)) != row.Metadata.Digest)
            return default;
        return new(wire);
    }
}
