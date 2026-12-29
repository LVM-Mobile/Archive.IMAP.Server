using Archive.Shared;
using Meziantou.Framework.Email.Mapi;
using Meziantou.Framework.Email.Storage;
using MimeKit;
using System.Text.Json;
using System.Security.Cryptography;

static void Require(bool ok, string step)
{
    if (!ok) throw new Exception(step);
}
static void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

static void Generate(string path, bool partial, int count, PstFormat format = PstFormat.Unicode)
{
    using var writer = PstWriter.Create(path, new PstWriterOptions { Format = format });
    var folder = writer.RootFolder.CreateFolder("Inbox");
    var nested = folder.CreateFolder("Nested");
    for (int i = 0; i < count; i++)
    {
        var item = new MapiMessageBuilder
        {
            Subject = format == PstFormat.Ansi ? $"Archive test {i}" : $"Archive тест {i}",
            Body = $"Plain {i}", BodyHtml = $"<b>HTML {i}</b>",
            SenderEmailAddress = "alice@example.test", InternetMessageId = "<duplicate@example.test>",
            ClientSubmitTime = new DateTime(2020,1,1,0,0,0,DateTimeKind.Utc)
        };
        if (i == 0)
        {
            item.ClientSubmitTime = null;
            item.MessageDeliveryTime = new DateTime(2022,1,1,0,0,0,DateTimeKind.Utc);
            item.InternetMessageId = null;
            item.TransportMessageHeaders = "Subject: Help with pkcs7 attachments\r\n" +
                "Content-Type: text/plain; name=pkcs7.txt\r\nTo: bob@example.test,\r\n carol@example.test\r\n" +
                "Reply-To: eve@example.test\r\nMessage-ID: <xyz@example.test>\r\n" +
                "Date: Wed, 1 Jan 2020 03:00:00 +0300\r\n";
        }
        item.Attachments.Add(MapiAttachmentBuilder.FromContent("a.bin", [0,1,2,255], "application/octet-stream"));
        (i == 0 ? nested : folder).AddItem(item);
    }
    if (partial) folder.AddItem(new MapiMessageBuilder("IPM.Note.SMIME") { Subject = "Excluded" });
    if (partial)
        folder.AddItem(new MapiMessageBuilder { Subject = "Signed", Body = "test",
            ClientSubmitTime = DateTime.UtcNow, TransportMessageHeaders = "Content-Type: Application/X-Pkcs7-Mime;\r\n name=smime.p7m\r\n" });
    writer.Complete();
}

static async Task CheckCrashRecovery(string archive)
{
    var dir = Directory.CreateTempSubdirectory("pst-crash-");
    try
    {
        var original = File.ReadAllBytes(archive);
        var baseline = Path.Combine(dir.FullName, "baseline.json");
        int accepted;
        bool partial;
        using (var box = new PstMailbox(archive))
        {
            accepted = box.Accepted;
            partial = box.Unsupported != 0;
            box.Bind(baseline, true, partial);
        }
        var state = JsonSerializer.Deserialize<PstMailbox.Manifest>(File.ReadAllBytes(baseline))!;
        var before = Path.Combine(dir.FullName, "before.json");
        Reject<IOException>(() => PstMailbox.CommitManifest(before, state,
            staged: () => throw new IOException("Interrupted staged bind")));
        Require(!File.Exists(before) && !Directory.EnumerateFiles(dir.FullName, "before.json.*").Any(file => file != before),
            "staged crash left manifest state");
        using (var box = new PstMailbox(archive))
        {
            Reject<FileNotFoundException>(() => box.Bind(before, false, partial));
            box.Bind(before, true, partial);
            await box.IndexAsync();
        }

        var after = Path.Combine(dir.FullName, "after.json");
        Reject<IOException>(() => PstMailbox.CommitManifest(after, state,
            committed: () => throw new IOException("Interrupted committed bind")));
        Require(File.Exists(after), "committed manifest missing");
        Require(File.ReadAllBytes(after).SequenceEqual(File.ReadAllBytes(baseline)), "committed manifest incomplete");
        Require(!Directory.EnumerateFiles(dir.FullName, "after.json.*").Any(file => file != after),
            "committed temp remains");
        using (var box = new PstMailbox(archive))
        {
            box.Bind(after, false, partial);
            await box.IndexAsync();
        }
        Require(original.SequenceEqual(File.ReadAllBytes(archive)), "crash test modified source");
        Console.WriteLine($"Interrupted bind recovery passed accepted={accepted}");
    }
    finally { dir.Delete(recursive: true); }
}

static async Task CheckFormat(PstFormat format)
{
    var dir = Directory.CreateTempSubdirectory("pst-format-");
    string name = format == PstFormat.Ansi ? "ANSI PST" : "Unicode4K OST";
    string subject = format == PstFormat.Ansi ? "Archive test " : "Archive тест ";
    bool offline = format == PstFormat.Unicode4K;
    try
    {
        var archive = Path.Combine(dir.FullName, offline ? "archive.ost" : "archive.pst");
        var manifest = Path.Combine(dir.FullName, "manifest.json");
        Generate(archive, false, 3, format);
        using (var file = PstFile.Open(archive))
            Require(file.Format == format && file.IsOfflineFile == offline, $"{name} fixture");
        var original = File.ReadAllBytes(archive);
        byte[] initial;
        using (var box = new PstMailbox(archive))
        {
            Require(box.Accepted == 3 && box.Unsupported == 0, $"{name} inventory");
            box.Bind(manifest, true, false);
            await ReaderContract.CheckBoundSnapshot(box, box.Accepted, box.Unsupported, box.ConversionFailures);
            initial = await box.IndexAsync();
        }
        Require(original.SequenceEqual(File.ReadAllBytes(archive)), $"{name} source modified");
        using (var box = new PstMailbox(archive))
        {
            box.Bind(manifest, false, false);
            Require((await box.IndexAsync()).SequenceEqual(initial), $"{name} restart");
            var generation = JsonSerializer.Deserialize<Generation>(initial)!;
            foreach (var row in generation.Items)
            {
                var wire = (await box.FetchAsync(generation.Validity, row.Uid)).ToArray();
                Require(wire.Length == row.Size && Convert.ToHexString(SHA256.HashData(wire)) == row.Digest,
                    $"{name} binding");
                using var message = MimeMessage.Load(new MemoryStream(wire));
                Require(message.Subject?.StartsWith(subject) == true &&
                    message.TextBody?.Contains("Plain") == true && message.HtmlBody?.Contains("HTML") == true,
                    $"{name} content");
                using var attachment = new MemoryStream();
                ((MimePart)message.Attachments.Single()).Content!.DecodeTo(attachment);
                Require(attachment.ToArray().SequenceEqual(new byte[] { 0, 1, 2, 255 }), $"{name} attachment");
            }
            File.WriteAllBytes(archive, [0]);
            Require(!(await box.FetchAsync(generation.Validity, 1)).IsEmpty, $"{name} snapshot pinned");
        }
        Console.WriteLine($"{name} checks passed accepted=3");
    }
    finally { dir.Delete(recursive: true); }
}

static async Task CheckNativeOutlook()
{
    var dir = Directory.CreateTempSubdirectory("pst-native-");
    try
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "NativeOutlook", "Workshop.pst");
        var archive = Path.Combine(dir.FullName, "Workshop.pst");
        var manifest = Path.Combine(dir.FullName, "manifest.json");
        File.Copy(fixture, archive);
        var original = File.ReadAllBytes(archive);
        Require(Convert.ToHexString(SHA256.HashData(original)) ==
            "32CFEF0E0ECFF51AA079FBB2B8E0C68F6BFFEE5B2CD101B30C696637D0D028A6", "native PST identity");
        byte[] initial;
        using (var box = new PstMailbox(archive))
        {
            Require(box.Accepted == 3 && box.Unsupported == 8 && box.ConversionFailures == 0,
                "native PST inventory");
            box.Bind(manifest, true, true);
            await ReaderContract.CheckBoundSnapshot(box, box.Accepted, box.Unsupported, box.ConversionFailures);
            initial = await box.IndexAsync();
        }
        Require(original.SequenceEqual(File.ReadAllBytes(archive)), "native PST source modified");
        using (var box = new PstMailbox(archive))
        {
            box.Bind(manifest, false, true);
            Require((await box.IndexAsync()).SequenceEqual(initial), "native PST restart");
            var generation = JsonSerializer.Deserialize<Generation>(initial)!;
            var subjects = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in generation.Items)
            {
                var wire = (await box.FetchAsync(generation.Validity, row.Uid)).ToArray();
                Require(wire.Length == row.Size && Convert.ToHexString(SHA256.HashData(wire)) == row.Digest,
                    "native PST binding");
                using var message = MimeMessage.Load(new MemoryStream(wire));
                subjects.Add(message.Subject ?? "");
                if (message.Subject == "Stock Łódź 林")
                    Require(message.TextBody?.Contains("Birch and maple were counted.") == true &&
                        message.TextBody.Contains("Verify the totals."), "native PST plain body");
                if (message.Subject == "Workshop nested 3")
                    Require(message.TextBody?.Contains("Nested level 3") == true, "native PST innermost body");
                if (message.Subject == "Workshop inline and attached")
                {
                    Require(message.HtmlBody?.Contains("Workshop") == true, "native PST HTML body");
                    var hashes = new List<string>();
                    foreach (var part in message.BodyParts.OfType<MimePart>().Where(part => !string.IsNullOrEmpty(part.FileName)))
                    {
                        using var content = new MemoryStream();
                        part.Content!.DecodeTo(content);
                        hashes.Add(Convert.ToHexString(SHA256.HashData(content.ToArray())));
                    }
                    hashes.Sort(StringComparer.Ordinal);
                    Require(hashes.SequenceEqual(new[]
                    {
                        "338F86EF6FA0B8112F9E0AE593A04D546CCC124E47846AD86F0E529D0105895A",
                        "6ED001FADFCBDCAC7E2752BAD50C21E9A362F3069FBAB1D70AB15002976BD65C",
                        "6ED001FADFCBDCAC7E2752BAD50C21E9A362F3069FBAB1D70AB15002976BD65C"
                    }), "native PST attachment hashes");
                }
            }
            Require(subjects.SetEquals(["Stock Łódź 林", "Workshop inline and attached", "Workshop nested 3"]),
                "native PST subjects: " + string.Join(" | ", subjects.Order(StringComparer.Ordinal)));
        }
        Console.WriteLine("Native Outlook PST checks passed accepted=3 unsupported=8");
    }
    finally { dir.Delete(recursive: true); }
}

static async Task CheckNativeOst()
{
    string? configured = Environment.GetEnvironmentVariable("OST_FIXTURE");
    string source = string.IsNullOrEmpty(configured)
        ? Path.GetFullPath(".local/fixtures/native-outlook/pstextractortest@outlook.com.ost")
        : Path.GetFullPath(configured);
    if (!File.Exists(source))
    {
        if (!string.IsNullOrEmpty(configured)) throw new FileNotFoundException("Configured OST fixture is missing", source);
        Console.WriteLine("Native Outlook OST checks skipped (local fixture absent; set OST_FIXTURE to enable)");
        return;
    }
    var dir = Directory.CreateTempSubdirectory("ost-native-");
    try
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "NativeOutlook");
        var archive = Path.Combine(dir.FullName, "native.ost");
        var manifest = Path.Combine(dir.FullName, "manifest.json");
        File.Copy(source, archive);
        var original = File.ReadAllBytes(archive);
        Require(Convert.ToHexString(SHA256.HashData(original)) ==
            "DAACD8D441428634E103B7C1E37FE1E5909256CC917551667049B5E84DFCF5F0", "native OST identity");
        using var observations = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(fixtures, "ost-observations.json")));
        var expected = observations.RootElement.EnumerateArray().ToDictionary(
            item => item.GetProperty("subject").GetString()!, item => item, StringComparer.Ordinal);
        Require(expected.Count == 7, "native OST observations");
        byte[] initial;
        using (var box = new PstMailbox(archive))
        {
            Require(box.Accepted == 7 && box.Unsupported == 176 && box.ConversionFailures == 0 && box.SearchFolders == 6,
                "native OST inventory");
            box.Bind(manifest, true, true);
            await ReaderContract.CheckBoundSnapshot(box, box.Accepted, box.Unsupported, box.ConversionFailures);
            initial = await box.IndexAsync();
        }
        Require(original.SequenceEqual(File.ReadAllBytes(archive)), "native OST source modified");
        using (var box = new PstMailbox(archive))
        {
            box.Bind(manifest, false, true);
            Require((await box.IndexAsync()).SequenceEqual(initial), "native OST restart");
            var generation = JsonSerializer.Deserialize<Generation>(initial)!;
            var subjects = new HashSet<string>(StringComparer.Ordinal);
            int attachmentCount = 0;
            foreach (var row in generation.Items)
            {
                var wire = (await box.FetchAsync(generation.Validity, row.Uid)).ToArray();
                Require(wire.Length == row.Size && Convert.ToHexString(SHA256.HashData(wire)) == row.Digest,
                    "native OST binding");
                using var message = MimeMessage.Load(new MemoryStream(wire));
                string subject = message.Subject ?? "";
                Require(subjects.Add(subject), "duplicate native OST subject " + subject);
                Require(expected.TryGetValue(subject, out var observation), "native OST subject " + subject);
                var actualParts = new List<string>();
                foreach (var part in message.BodyParts.OfType<MimePart>().Where(part => !string.IsNullOrEmpty(part.FileName)))
                {
                    using var content = new MemoryStream();
                    part.Content!.DecodeTo(content);
                    var bytes = content.ToArray();
                    actualParts.Add($"{part.FileName}\n{bytes.Length}\n{Convert.ToHexString(SHA256.HashData(bytes))}");
                }
                var expectedParts = observation.GetProperty("attachments").EnumerateArray().Select(part =>
                    $"{part.GetProperty("name").GetString()}\n{part.GetProperty("length").GetInt32()}\n{part.GetProperty("sha256").GetString()!.ToUpperInvariant()}");
                Require(actualParts.Order(StringComparer.Ordinal).SequenceEqual(expectedParts.Order(StringComparer.Ordinal)),
                    "native OST attachments for " + subject);
                attachmentCount += actualParts.Count;
            }
            Require(subjects.SetEquals(expected.Keys) && attachmentCount == 17, "native OST coverage");
            File.WriteAllBytes(archive, [0]);
            Require(!(await box.FetchAsync(generation.Validity, 1)).IsEmpty, "native OST snapshot pinned");
        }
        Console.WriteLine("Native Outlook OST checks passed accepted=7 unsupported=176 attachments=17");
    }
    finally { dir.Delete(recursive: true); }
}

if (args is ["--crash-test", var external])
{
    await CheckCrashRecovery(Path.GetFullPath(external));
    return;
}

if (args is [var destination])
{
    Generate(destination, false, 101);
    return;
}

var dir = Directory.CreateTempSubdirectory("pst-test-");
try
{
    var utc = new DateTime(2020, 7, 1, 0, 0, 0, DateTimeKind.Utc);
    Require(PstMime.Utc(utc.ToLocalTime()) == utc && PstMime.Utc(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified)) == utc, "UTC");
    var archive = Path.Combine(dir.FullName, "sample.pst");
    var manifest = Path.Combine(dir.FullName, "manifest.json");
    Generate(archive, false, 101);
    var original = File.ReadAllBytes(archive);
    byte[] first;
    using (var box = new PstMailbox(archive))
    {
        Require(box.Accepted == 101 && box.Unsupported == 0, "inventory");
        Reject<FileNotFoundException>(() => box.Bind(manifest, false, false));
        box.Bind(manifest, true, false);
        first = await box.IndexAsync();
        Require(ReferenceEquals(first, await box.IndexAsync()), "conditional");
    }
    Require(original.SequenceEqual(File.ReadAllBytes(archive)), "source modified");
    var state = File.ReadAllBytes(manifest);
    using (var box = new PstMailbox(archive))
    {
        Reject<IOException>(() => box.Bind(manifest, true, false));
        box.Bind(manifest, false, false);
        var restored = await box.IndexAsync();
        Require(restored.SequenceEqual(first), "restart");
        Require(ReferenceEquals(restored, await box.IndexAsync()), "stable restart index");
        var generation = JsonSerializer.Deserialize<Generation>(first)!;
        Require(generation.Next == 102 && generation.Items.Select(x=>x.Folder).Distinct().Count() == 2, "mapping");
        Require((await box.FetchAsync(0, 1)).IsEmpty && (await box.FetchAsync(generation.Validity, 102)).IsEmpty, "stale");
        foreach (var row in generation.Items.Reverse())
        {
            var bytes = (await box.FetchAsync(generation.Validity, row.Uid)).ToArray();
            Require(bytes.Length == row.Size && Convert.ToHexString(SHA256.HashData(bytes)) == row.Digest, "binding");
            using var message = MimeMessage.Load(new MemoryStream(bytes));
            Require(message.Subject?.StartsWith("Archive тест ") == true && message.TextBody?.Contains("Plain") == true &&
                message.HtmlBody?.Contains("HTML") == true && message.Date.Year == 2020, "content");
            if (message.Subject == "Archive тест 0")
            {
                Require(message.MessageId == "xyz@example.test" && message.To.Count == 2 &&
                    message.ReplyTo.Mailboxes.Single().Address == "eve@example.test", "transport envelope");
                Require(row.Sent == 1577836800 && message.Date.ToUnixTimeSeconds() == row.Sent, "transport sent date");
            }
            using var attachment = new MemoryStream();
            ((MimePart)message.Attachments.Single()).Content!.DecodeTo(attachment);
            Require(attachment.ToArray().SequenceEqual(new byte[]{0,1,2,255}), "attachment");
        }
    }
    File.WriteAllText(manifest + ".corrupt", "{}");
    using (var box = new PstMailbox(archive))
    {
        Reject<InvalidDataException>(() => box.Bind(manifest + ".corrupt", false, false));
        foreach (var field in new[] { "Arrived", "Validity" })
        {
            var changed = System.Text.Json.Nodes.JsonNode.Parse(state)!;
            changed[field] = changed[field]!.GetValue<long>() + 1;
            File.WriteAllText(manifest + ".corrupt", changed.ToJsonString());
            Reject<InvalidDataException>(() => box.Bind(manifest + ".corrupt", false, false));
        }
        box.Bind(manifest, false, false);
        File.WriteAllBytes(archive, [0]);
        var old = JsonSerializer.Deserialize<Generation>(first)!;
        Require(!(await box.FetchAsync(old.Validity, 1)).IsEmpty, "snapshot pinned");
    }
    var replacement = Path.Combine(dir.FullName, "other.pst");
    Generate(replacement, true, 2);
    using (var box = new PstMailbox(replacement))
    {
        Require(box.Unsupported == 2, "protected message");
        Reject<InvalidOperationException>(() => box.Bind(manifest, true, false));
        Reject<InvalidDataException>(() => box.Bind(manifest, false, true));
        box.Bind(manifest + ".partial", true, true);
    }
    Require(state.SequenceEqual(File.ReadAllBytes(manifest)), "manifest overwritten");
    await CheckCrashRecovery(replacement);
    await CheckFormat(PstFormat.Ansi);
    await CheckFormat(PstFormat.Unicode4K);
    await CheckNativeOutlook();
    await CheckNativeOst();
    Console.WriteLine("PST tests passed");
}
finally { dir.Delete(true); }
