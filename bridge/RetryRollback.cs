using Microsoft.Data.Sqlite;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

// Offline only. The previous reader compares the exact module ID both on
// publication and on FETCH. Read it without loading or running the old DLL.
internal static class RetryRollback
{
    internal static int ConvertLedger(string path, string baseline, string backup)
    {
        using var file = File.OpenRead(baseline);
        using var pe = new PEReader(file);
        var metadata = pe.GetMetadataReader();
        if (metadata.GetString(metadata.GetAssemblyDefinition().Name) != "Bridge")
            throw new InvalidDataException("Expected Bridge.dll.");
        var module = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
        var ledgerType = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition)
            .Single(t => metadata.GetString(t.Name) == "Ledger");
        var methods = ledgerType.GetMethods().Select(h => metadata.GetString(metadata.GetMethodDefinition(h).Name)).ToArray();
        if (module == Guid.Empty || !methods.Contains("RetryPrefix") || methods.Contains("UpgradeRetries"))
            throw new InvalidDataException("Expected the GUID-based retry reader.");

        using var db = Open(path, SqliteOpenMode.ReadWrite);
        using var tx = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT policy FROM mailbox_snapshot WHERE id=1";
        if (cmd.ExecuteScalar() is not string policy || !policy.StartsWith("verification-v1/", StringComparison.Ordinal))
            throw new InvalidDataException("Missing verification policy.");
        var changes = new List<(long Uid, string Key)>();
        cmd.CommandText = "SELECT uid,issue,fingerprint FROM retries";
        using (var rows = cmd.ExecuteReader())
        {
            while (rows.Read())
            {
                string issue = rows.GetString(1), key = rows.GetString(2);
                if (key == "" && issue == "Changed") continue;
                string prefix = Ledger.RetryPrefix(policy, issue);
                if (!key.StartsWith(prefix, StringComparison.Ordinal) || key.Length <= prefix.Length)
                    throw new InvalidDataException("Unknown retry prefix or policy mismatch.");
                changes.Add((rows.GetInt64(0), $"{module}/{policy}/{key[prefix.Length..]}"));
            }
        }

        // Snapshot through a second reader while the reserved lock excludes writers.
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (new FileStream(backup, options)) { }
        using (var source = Open(path, SqliteOpenMode.ReadOnly))
        using (var copy = Open(backup, SqliteOpenMode.ReadWrite))
            source.BackupDatabase(copy);

        cmd.CommandText = "UPDATE retries SET fingerprint=$key WHERE uid=$uid";
        var id = cmd.Parameters.Add("$uid", SqliteType.Integer);
        var fingerprint = cmd.Parameters.Add("$key", SqliteType.Text);
        foreach (var change in changes)
        {
            id.Value = change.Uid;
            fingerprint.Value = change.Key;
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidDataException("Retry row changed.");
        }
        tx.Commit();
        return changes.Count;
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = Path.GetFullPath(path), Mode = mode, Pooling = false
        }.ToString());
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA trusted_schema=OFF";
            cmd.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }
}
