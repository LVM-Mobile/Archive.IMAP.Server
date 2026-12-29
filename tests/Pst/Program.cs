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

static void Generate(string path, bool partial, int count)
{
    using var writer = PstWriter.Create(path);
    var folder = writer.RootFolder.CreateFolder("Inbox");
    var nested = folder.CreateFolder("Nested");
    for (int i = 0; i < count; i++)
    {
        var item = new MapiMessageBuilder
        {
            Subject = $"Archive тест {i}", Body = $"Plain {i}", BodyHtml = $"<b>HTML {i}</b>",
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
    Console.WriteLine("PST tests passed");
}
finally { dir.Delete(true); }
