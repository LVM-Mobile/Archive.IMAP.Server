using Archive.Shared;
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

var dir = Directory.CreateTempSubdirectory("olm-test-");
try
{
    string fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "native-outlook.olm");
    string archive = Path.Combine(dir.FullName, "native.olm");
    File.Copy(fixture, archive);
    var original = File.ReadAllBytes(archive);
    Require(Convert.ToHexString(SHA256.HashData(original)) ==
        "A179B91E5B1AA823C4D40560855085D1514D3FB8E9E358DF66CCF0D269BDE602", "fixture identity");
    string manifest = Path.Combine(dir.FullName, "manifest.json");
    byte[] initial;
    {
        var box = new OlmMailbox(archive);
        Require(box.Accepted == 1 && box.Unsupported == 2 && box.ConversionFailures == 0 && box.Warnings == 2,
            "native inventory");
        Reject<InvalidOperationException>(() => box.Bind(manifest, true, false));
        box.Bind(manifest, true, true);
        await ReaderContract.CheckBoundSnapshot(box, box.Accepted, box.Unsupported, box.ConversionFailures);
        initial = await box.IndexAsync();
        Require(ReferenceEquals(initial, await box.IndexAsync()), "conditional index");
    }
    Require(original.SequenceEqual(File.ReadAllBytes(archive)), "source modified");
    {
        var box = new OlmMailbox(archive);
        Reject<IOException>(() => box.Bind(manifest, true, true));
        box.Bind(manifest, false, true);
        Require((await box.IndexAsync()).SequenceEqual(initial), "restart identity");
        var generation = JsonSerializer.Deserialize<Generation>(initial)!;
        Require(generation.Next == 2 && generation.Items.Single().Folder == "OLM", "mapping");
        Require((await box.FetchAsync(0, 1)).IsEmpty && (await box.FetchAsync(generation.Validity, 2)).IsEmpty,
            "stale requests");
        var row = generation.Items.Single();
        byte[] wire = (await box.FetchAsync(generation.Validity, row.Uid)).ToArray();
        Require(wire.Length == row.Size && Convert.ToHexString(SHA256.HashData(wire)) == row.Digest, "fetch binding");
        using var message = MimeMessage.Load(new MemoryStream(wire));
        Require(message.Subject == "OfficeIMO validation — Zażółć 日本語" && message.HtmlBody?.Length > 0,
            "native content");
        var parts = message.BodyParts.OfType<MimePart>().Where(part => !string.IsNullOrEmpty(part.FileName)).ToArray();
        Require(parts.Length == 2 && parts.Any(part => !string.IsNullOrEmpty(part.ContentId)), "native attachment structure");
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            using var content = new MemoryStream();
            part.Content!.DecodeTo(content);
            hashes.Add(Convert.ToHexString(SHA256.HashData(content.ToArray())));
        }
        Require(hashes.SetEquals([
            "A31BC9E0D54F843F4A3C088C88F7542E3CA553A0D9F2EC5956BB1E3AE23621D5",
            "3D5B3A5D3CBFE3B002F15D1B73331B9AB4F528831C9631CC09E41E032D8CEB2F"]), "native attachment hashes");
        File.WriteAllBytes(archive, [0]);
        Require(!(await box.FetchAsync(generation.Validity, row.Uid)).IsEmpty, "snapshot pinning");
    }
    Console.WriteLine("OLM native Outlook tests passed");
}
finally { dir.Delete(true); }
