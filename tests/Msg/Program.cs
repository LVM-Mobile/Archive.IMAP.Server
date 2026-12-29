using Archive.Shared;
using Meziantou.Framework.Email.Mapi;
using MimeKit;
using System.Security.Cryptography;
using System.Text.Json;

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

static void Generate(string path, int number, bool supported = true)
{
    var item = new MapiMessageBuilder(supported ? "IPM.Note" : "IPM.Note.SMIME")
    {
        Subject = $"MSG archive {number}",
        Body = $"Plain {number}",
        BodyHtml = $"<b>HTML {number}</b>",
        SenderEmailAddress = "alice@example.test",
        ClientSubmitTime = new DateTime(2020, 1, 1, number, 0, 0, DateTimeKind.Utc)
    };
    if (number != 0) item.Recipients.Add(new MapiRecipientBuilder("Bob", "bob@example.test"));
    item.Attachments.Add(MapiAttachmentBuilder.FromContent("a.bin", [0, 1, 2, 255], "application/octet-stream"));
    if (number == 0)
    {
        item.ClientSubmitTime = null;
        item.MessageDeliveryTime = new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        item.InternetMessageId = null;
        item.TransportMessageHeaders = "To: bob@example.test,\r\n carol@example.test\r\n" +
            "Reply-To: eve@example.test\r\nMessage-ID: <msg@example.test>\r\n" +
            "Date: Wed, 1 Jan 2020 03:00:00 +0300\r\n";
    }
    MsgFile.Save(item, path);
}

static async Task CheckNativeOutlook()
{
    var dir = Directory.CreateTempSubdirectory("msg-native-");
    try
    {
        string source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "NativeOutlook");
        string manifest = Path.Combine(dir.FullName, "manifest.json");
        Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(source, "plain.msg")))) ==
            "AC871DF18C7663BA691833182FAC221B67C430DD2AECA8DE8611CFBA982F58A5", "native MSG identity");
        byte[] initial;
        {
            var box = new MsgMailbox(source);
            Require(box.Accepted == 3 && box.Unsupported == 5 && box.ConversionFailures == 0,
                "native MSG inventory");
            box.Bind(manifest, true, true);
            await ReaderContract.CheckBoundSnapshot(box, box.Accepted, box.Unsupported, box.ConversionFailures);
            initial = await box.IndexAsync();
        }
        {
            var box = new MsgMailbox(source);
            box.Bind(manifest, false, true);
            Require((await box.IndexAsync()).SequenceEqual(initial), "native MSG restart");
            var generation = JsonSerializer.Deserialize<Generation>(initial)!;
            var subjects = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in generation.Items)
            {
                byte[] wire = (await box.FetchAsync(generation.Validity, row.Uid)).ToArray();
                Require(wire.Length == row.Size && Convert.ToHexString(SHA256.HashData(wire)) == row.Digest,
                    "native MSG binding");
                using var message = MimeMessage.Load(new MemoryStream(wire));
                subjects.Add(message.Subject ?? "");
                if (message.Subject == "Stock Łódź 林")
                    Require(message.TextBody?.Contains("Birch and maple were counted.") == true &&
                        message.TextBody.Contains("Verify the totals."), "native MSG plain body");
                if (message.Subject == "Workshop rich text")
                    Require(((message.TextBody ?? "") + (message.HtmlBody ?? "")).Contains("Workshop count") &&
                        ((message.TextBody ?? "") + (message.HtmlBody ?? "")).Contains("Check the shelves."),
                        "native MSG RTF body");
                if (message.Subject == "Workshop inline and attached")
                {
                    Require(message.HtmlBody?.Contains("Workshop") == true, "native MSG HTML body");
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
                    }), "native MSG attachment hashes");
                }
            }
            Require(subjects.SetEquals(["Stock Łódź 林", "Workshop inline and attached", "Workshop rich text"]),
                "native MSG subjects: " + string.Join(" | ", subjects.Order(StringComparer.Ordinal)));
        }
        Console.WriteLine("Native Outlook MSG checks passed accepted=3 unsupported=5");
    }
    finally { dir.Delete(recursive: true); }
}

if (args is [var destination])
{
    Directory.CreateDirectory(destination);
    Generate(Path.Combine(destination, "first.msg"), 0);
    Generate(Path.Combine(destination, "second.msg"), 1);
    return;
}

var dir = Directory.CreateTempSubdirectory("msg-test-");
try
{
    string source = Path.Combine(dir.FullName, "source");
    Directory.CreateDirectory(Path.Combine(source, "nested"));
    string firstPath = Path.Combine(source, "nested", "first.msg");
    string secondPath = Path.Combine(source, "second.msg");
    Generate(firstPath, 0);
    Generate(secondPath, 1);
    Generate(Path.Combine(source, "excluded.msg"), 2, supported: false);
    byte[] firstSource = File.ReadAllBytes(firstPath);
    string manifest = Path.Combine(dir.FullName, "manifest.json");
    byte[] initial;
    {
        var box = new MsgMailbox(source);
        Require(box.Accepted == 2 && box.Unsupported == 1 && box.ConversionFailures == 0, "inventory");
        Reject<InvalidOperationException>(() => box.Bind(manifest, true, false));
        box.Bind(manifest, true, true);
        await ReaderContract.CheckBoundSnapshot(box, box.Accepted, box.Unsupported, box.ConversionFailures);
        initial = await box.IndexAsync();
        Require(ReferenceEquals(initial, await box.IndexAsync()), "conditional index");
    }

    byte[] savedManifest = File.ReadAllBytes(manifest);
    {
        var box = new MsgMailbox(source);
        Reject<IOException>(() => box.Bind(manifest, true, true));
        box.Bind(manifest, false, true);
        byte[] restored = await box.IndexAsync();
        Require(restored.SequenceEqual(initial), "restart identity");
        var generation = JsonSerializer.Deserialize<Generation>(initial)!;
        Require(generation.Next == 3 && generation.Items.All(item => item.Folder == "MSG"), "mapping");
        Require((await box.FetchAsync(0, 1)).IsEmpty && (await box.FetchAsync(generation.Validity, 3)).IsEmpty, "stale requests");
        foreach (var row in generation.Items)
        {
            byte[] wire = (await box.FetchAsync(generation.Validity, row.Uid)).ToArray();
            Require(wire.Length == row.Size && Convert.ToHexString(SHA256.HashData(wire)) == row.Digest, "fetch binding");
            using var message = MimeMessage.Load(new MemoryStream(wire));
            Require(message.TextBody?.Contains("Plain") == true && message.HtmlBody?.Contains("HTML") == true, "bodies");
            using var attachment = new MemoryStream();
            ((MimePart)message.Attachments.Single()).Content!.DecodeTo(attachment);
            Require(attachment.ToArray().SequenceEqual(new byte[] { 0, 1, 2, 255 }), "attachment");
            if (message.Subject == "MSG archive 0")
            {
                Require(message.MessageId == "msg@example.test" && message.To.Count == 2 &&
                    message.ReplyTo.Mailboxes.Single().Address == "eve@example.test", "transport envelope");
                Require(row.Sent == 1577836800 && message.Date.ToUnixTimeSeconds() == row.Sent, "transport date");
            }
        }
        File.WriteAllBytes(firstPath, [0]);
        Require(!(await box.FetchAsync(generation.Validity, 1)).IsEmpty, "snapshot pinning");
    }
    File.WriteAllBytes(firstPath, firstSource);
    {
        var box = new MsgMailbox(firstPath);
        Require(box.Accepted == 1 && box.Unsupported == 0, "single file");
        box.Bind(Path.Combine(dir.FullName, "single.json"), true, false);
        var generation = JsonSerializer.Deserialize<Generation>(await box.IndexAsync())!;
        Require(!(await box.FetchAsync(generation.Validity, 1)).IsEmpty, "single file fetch");
    }
    {
        var box = new MsgMailbox(source);
        Reject<FileNotFoundException>(() => box.Bind(manifest + ".missing", false, true));
    }
    Require(savedManifest.SequenceEqual(File.ReadAllBytes(manifest)), "manifest overwritten");
    await CheckNativeOutlook();
    Console.WriteLine("MSG tests passed");
}
finally { dir.Delete(true); }
