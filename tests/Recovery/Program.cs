using System.Text.Json;

static void Require(bool condition)
{
    if (!condition) throw new InvalidDataException("Regression check failed.");
}

static void CheckSize()
{
    const int limit = 32 << 20;
    var digest = new string('A', 64);
    var items = Enumerable.Range(1, 165000).Select(i =>
        new Descriptor((uint)i, 1700000000, 1700000000, digest, 1024, "Folder-10")).ToArray();
    var generation = new Generation(1700000000, 165001, items);
    var marked = generation with { Issues = items.ToDictionary(d => d.Uid, _ => "MissingPart") };
    int original = Mailbox.Encode(generation, 1).Index.Length;
    var encoded = Mailbox.Encode(marked, 2);
    Require(encoded.Index.Length < limit && encoded.Issues.Length <= 16 << 20);
    using (var doc = JsonDocument.Parse(encoded.Issues))
    {
        Require(doc.RootElement.GetProperty("IssuesRevision").GetInt64() == 2);
        Require(doc.RootElement.GetProperty("Issues").EnumerateObject().Count() == items.Length);
    }
    Console.WriteLine($"165000 markers, descriptor bytes={encoded.Index.Length}, separate bytes={encoded.Issues.Length}");
    foreach (int delta in new[] { -1, 0, 1 })
    {
        items[0] = items[0] with { Folder = new string('F', limit - original + delta + "Folder-10".Length) };
        try
        {
            var result = Mailbox.Encode(marked, 3);
            Require(delta <= 0 && result.Index.Length == limit + delta && result.Issues.Length == 0);
        }
        catch (InvalidDataException e) when (delta == 1 && e.Message == "Index too large.") { }
    }
}

static void CheckMigration()
{
    const string policy = "verification-v1/native=True/cache=True";
    using var ledger = new Ledger(":memory:", "fixture");
    ledger.InitRetries();
    var entry = new Entry(1, "pending/test", "", 0, 1, "Folder-1", new Validation(new string('A',64), [], false, false));
    uint uid = ledger.Publish([entry], policy).Items.Single().Uid;
    var legacy = ledger.Fail(uid, $"{Guid.NewGuid()}/{policy}/suffix", "InvalidData", 1, null);
    var saved = ledger.ReadPublished()!;
    void Reject(Generation g) => throw new OperationCanceledException();
    try { ledger.Publish([entry], policy, Reject); }
    catch (OperationCanceledException) { }
    Require(ledger.Failure(uid) == legacy);
    try { ledger.Republish(saved, null, g => { Reject(g); return g; }); }
    catch (OperationCanceledException) { }
    Require(ledger.Failure(uid) == legacy);
    ledger.Republish(saved, null, g => g);
    var expected = legacy with { Fingerprint = Ledger.RetryPrefix(policy, legacy.Issue) + "suffix" };
    Require(ledger.Failure(uid) == expected);
    ledger.Republish(saved, null, g => g);
    Require(ledger.Failure(uid) == expected);
}

CheckMigration();
CheckSize();
Console.WriteLine("Recovery protocol and migration checks passed.");

static void CheckNestedSource()
{
    var dir = Directory.CreateTempSubdirectory();
    try
    {
        dir.CreateSubdirectory("Messages");
        dir.CreateSubdirectory("Message Sources");
        const string path = "Message Sources/1.olk15MsgSource";
        const string date = "Date: Tue, 1 Jan 2019 00:00:00 +0000\r";
        const string source = "Message-ID: <outer@test>\r" + date +
            "Content-Type: multipart/mixed; boundary=z\r\r--z\rContent-Type: text/plain\r\rParent\r" +
            "--z\rContent-Type: message/rfc822\rContent-Disposition: attachment\r\r" +
            "Message-ID: <attached@test>\r" + date + "Content-Type: text/plain\r\rChild\r--z--\r";
        byte[] header = new byte[40];
        new byte[] { 0xd0, 0x0d, 0, 0, 1, 0x7f, 0, 0, 2, 0, 0, 0, 3 }.CopyTo(header, 0);
        "crSM"u8.CopyTo(header.AsSpan(32));
        void Write(string data) => File.WriteAllBytes(Path.Combine(dir.FullName, path),
            [..header, ..System.Text.Encoding.ASCII.GetBytes(data)]);
        Write(source);
        var record = new Olk15.Profile.ProfileRecord(1, 1, 1, "Messages/1.olk15Message",
            "outer@test", true, [1]) { NativeSources = 1, PartiallyDownloaded = false };
        record.Files.Add((Olk15.Reader.Olk15Kind.MessageSource, path, Convert.ToHexString(header.AsSpan(12, 20))));
        Olk15.Profile.RecoveryResult Read(string? revision, bool trial) =>
            Olk15.Profile.ProfileRecovery.Recover(dir.FullName, record, true, revision, default,
                File.OpenRead, live: true, nestedTrial: trial);
        var original = Read(null, false);
        Require(original.StructureReason == "Native/NestedMessage" && original.Revision != null &&
            original.Mime.IsEmpty && original.OutputSha256 == null);
        var candidate = Read(original.Revision, true);
        Require(candidate.Issue == Olk15.Profile.RecoveryIssue.None && candidate.EmbeddedParts == 1);
        Require(candidate.Mime.Span.SequenceEqual(System.Text.Encoding.ASCII.GetBytes(source.Replace("\r", "\r\n"))));
        Write(source.Replace("Child", "Changed"));
        Require(Read(original.Revision, true).Issue == Olk15.Profile.RecoveryIssue.Changed);
        record.Ambiguous = true;
        Require(Read(null, true).Issue == Olk15.Profile.RecoveryIssue.Ambiguous);
    }
    finally { dir.Delete(recursive: true); }
}

CheckNestedSource();
Console.WriteLine("Nested source checks passed.");
