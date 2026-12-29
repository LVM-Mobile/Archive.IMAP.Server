using Archive.Shared;
using System.Security.Cryptography;
using System.Text;
using Olk15.Profile;

internal sealed class TestMailbox(Ledger ledger) : IArchiveReader
{
    private static readonly string DefaultRoot = Path.GetFullPath("../Olk15-TestData");
    internal static readonly string Root = Path.TrimEndingDirectorySeparator(
        Path.GetFullPath(Environment.GetEnvironmentVariable("OLK15_TEST_ROOT") ?? DefaultRoot));
    internal static string LedgerPath => Root == DefaultRoot ? ".local/uids.sqlite" :
        $".local/uids-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Root)))}.sqlite";
    internal static string Catalog => Path.Combine(Root, "Outlook.copy.sqlite");
    private readonly FixtureProfile profile = new(Root, Catalog);
    private readonly Dictionary<uint, int> files = [];
    private readonly uint uidValidity = ledger.TestValidity();
    public ReaderInfo Info { get; } = ReaderInfo.For<TestMailbox>("Fixture", "OLK15");
    public ReaderStatus Status { get; private set; } = ReaderStatus.Initializing;
    private byte[]? index;
    private readonly byte[] pin = File.ReadAllBytes(".local/server/mime.sha256");

    private byte[] Demo()
    {
        using var input = LiveFiles.OpenTestFile(Path.GetFullPath(".local/source/demo.eml"));
        if (input.Length is <= 0 or > 1048576) throw new InvalidDataException();
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (!SHA256.HashData(bytes).SequenceEqual(pin)) throw new InvalidDataException();
        return bytes;
    }

    public Task<byte[]> IndexAsync() => Task.FromResult(index ??= Scan());

    private byte[] Scan()
    {
        var demo = Demo();
        using var message = MimeKit.MimeMessage.Load(new MemoryStream(demo, writable: false));
        var entries = profile.Scan(message.MessageId);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var generation = ledger.Publish(entries.Select(e =>
            new Entry(e.RecordId, e.Folder, e.Digest, e.Size, e.Sent, e.Folder)).ToList());
        Console.Error.WriteLine($"UID phase {timer.ElapsedMilliseconds}ms");
        List<Descriptor> rows = [new(1, 1735689600, 1735689600, Convert.ToHexString(pin), demo.Length, "INBOX")];
        for (int i = 0; i < entries.Count; i++)
        {
            var row = generation.Items[i] with { Uid = checked(generation.Items[i].Uid + 1) };
            files.Add(row.Uid, i);
            rows.Add(row);
        }
        var bytes = new Generation(uidValidity, checked(generation.Next + 1),
            rows.OrderBy(r => r.Uid).ToArray()).EncodeIndex();
        Status = new(ReaderState.Ready, ReaderActivity.Idle, 1, new(null, rows.Count, rows.Count, null, null));
        return bytes;
    }

    public ValueTask<ReadOnlyMemory<byte>> FetchAsync(uint validity, uint uid)
    {
        if (validity != uidValidity) return default;
        if (uid != 1) return new(files.TryGetValue(uid, out var slot) ? profile.Read(slot) : default);
        try { return new(Demo()); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return default;
        }
    }
}
