using System.Security.Cryptography;

internal sealed record RetryFailure(string Fingerprint, string Issue, int Attempts, long? NextAt);

internal sealed partial class Ledger
{
    private int[] missing = [], unavailable = [], timeout = [], discovery = [];

    private static int[] Schedule(string name, params int[] defaults)
    {
        var value = Environment.GetEnvironmentVariable("OLK15_RETRY_" + name);
        if (value == null) return defaults;
        var parts = value.Split(',');
        if (parts.Length > 10) throw new InvalidDataException("Too many retry delays");
        var delays = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], out delays[i]) || delays[i] is < 1 or > 604800 ||
                i > 0 && delays[i] < delays[i-1]) throw new InvalidDataException("Invalid retry delay");
        return delays;
    }

    internal void InitRetries()
    {
        missing = Schedule("MISSING", 300, 1800, 7200, 86400);
        unavailable = Schedule("UNAVAILABLE", 5, 15, 60, 300);
        timeout = Schedule("TIMEOUT", 10, 60, 300, 1800);
        discovery = Schedule("DISCOVERY", 2, 5, 15, 30);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS retries(uid INTEGER PRIMARY KEY, fingerprint TEXT, issue TEXT,
              attempts INTEGER, first_at INTEGER, last_at INTEGER, next_at INTEGER);
            CREATE INDEX IF NOT EXISTS retries_due ON retries(next_at,uid) WHERE next_at IS NOT NULL;
            CREATE TABLE IF NOT EXISTS retry_checks(uid INTEGER PRIMARY KEY, checked_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS retry_reasons(uid INTEGER PRIMARY KEY, reason TEXT NOT NULL);
            CREATE TRIGGER IF NOT EXISTS retry_cleanup AFTER DELETE ON retries BEGIN
                DELETE FROM retry_checks WHERE uid=old.uid;
                DELETE FROM retry_reasons WHERE uid=old.uid;
            END
            """;
        cmd.ExecuteNonQuery();
    }

    internal RetryFailure? Failure(uint uid)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT fingerprint,issue,attempts,next_at FROM retries WHERE uid=$uid";
        cmd.Parameters.AddWithValue("$uid", (long)uid);
        using var rows = cmd.ExecuteReader();
        return rows.Read() ? new(rows.GetString(0), rows.GetString(1), rows.GetInt32(2),
            rows.IsDBNull(3) ? null : rows.GetInt64(3)) : null;
    }

    internal RetryFailure Fail(uint uid, string fingerprint, string issue, long now, string? detail)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        string? reason = issue == "MissingPart" ? detail switch
        {
            "DeclaredLarger" or "DeclaredSmaller" or "InlineReference" or "AttachmentCount" => detail,
            _ => "Dependency"
        } : null;
        cmd.CommandText = """
            SELECT fingerprint,attempts,issue,reason FROM retries
            LEFT JOIN retry_reasons USING(uid) WHERE uid=$uid
            """;
        cmd.Parameters.AddWithValue("$uid", (long)uid);
        int attempts = 1;
        using (var rows = cmd.ExecuteReader())
        {
            if (rows.Read() && rows.GetString(0) == fingerprint && rows.GetString(2) == issue &&
                (rows.IsDBNull(3) || rows.GetString(3) == reason))
                attempts = checked(rows.GetInt32(1) + 1);
        }
        int[] delays = issue switch
        {
            "MissingPart" or "MissingFile" or "NoSource" or "AmbiguousBlock" => missing,
            "Inaccessible" or "Unavailable" => unavailable,
            "Discovery" => discovery,
            "Timeout" => timeout,
            _ => []
        };
        // Confirm a deterministic size failure once. Continue periodic probes
        // at the configured ceiling in case an unpinned dependency appears.
        if (attempts >= 2 && reason is "DeclaredLarger" or "DeclaredSmaller")
            delays = [missing[^1]];
        long? nextAt = delays.Length == 0 ? null : now + Math.Max(1,
            (delays[Math.Min(attempts, delays.Length) - 1] * RandomNumberGenerator.GetInt32(80, 121) + 50) / 100);
        cmd.CommandText = """
            INSERT INTO retries(uid,fingerprint,issue,attempts,first_at,last_at,next_at)
              VALUES($uid,$fingerprint,$issue,$attempts,$now,$now,$next)
            ON CONFLICT(uid) DO UPDATE SET fingerprint=excluded.fingerprint,issue=excluded.issue,
              attempts=excluded.attempts,last_at=excluded.last_at,next_at=excluded.next_at,
              first_at=CASE WHEN retries.fingerprint=excluded.fingerprint THEN retries.first_at ELSE excluded.first_at END
            """;
        cmd.Parameters.AddWithValue("$fingerprint", fingerprint);
        cmd.Parameters.AddWithValue("$issue", issue);
        cmd.Parameters.AddWithValue("$attempts", attempts);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$next", (object?)nextAt ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        cmd.CommandText = reason == null ? "DELETE FROM retry_reasons WHERE uid=$uid" :
            "INSERT OR REPLACE INTO retry_reasons VALUES($uid,$reason)";
        if (reason != null) cmd.Parameters.AddWithValue("$reason", reason);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return new(fingerprint, issue, attempts, nextAt);
    }

    // A deferred mapping must yield the queue without losing its retry history.
    internal void PostponeRetry(uint uid, long next)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE retries SET next_at=$next WHERE uid=$uid AND next_at IS NOT NULL";
        cmd.Parameters.AddWithValue("$uid", (long)uid);
        cmd.Parameters.AddWithValue("$next", next);
        cmd.ExecuteNonQuery();
    }

    internal void ClearFailure(uint uid)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM retries WHERE uid=$uid";
        cmd.Parameters.AddWithValue("$uid", (long)uid);
        cmd.ExecuteNonQuery();
    }

    internal Dictionary<uint, string> RecoveryIssues(Microsoft.Data.Sqlite.SqliteTransaction? tx = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT uid,issue FROM retries";
        using var rows = cmd.ExecuteReader();
        Dictionary<uint, string> issues = [];
        while (rows.Read()) issues.Add(checked((uint)rows.GetInt64(0)), rows.GetString(1));
        return issues;
    }

    // Durable oldest-first rotation. Reserve a separate slice for due work
    // so a backlog of immediate retries cannot starve quarantined records.
    internal HashSet<long> FailedRecords()
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            WITH candidates AS (
                SELECT i.record, r.uid, r.next_at, CASE WHEN coalesce(c.checked_at,r.first_at*1000)>$ms
                    THEN -1 ELSE coalesce(c.checked_at,r.first_at*1000) END AS checked_at FROM retries r
                JOIN items i ON i.uid=r.uid AND i.active=1
                LEFT JOIN retry_checks c ON c.uid=r.uid
            ), sweep AS (
                SELECT record FROM candidates
                WHERE (SELECT count(*) FROM candidates)<=1100 OR checked_at<=$ms-1350000
                    OR uid NOT IN (SELECT uid FROM retry_checks)
                ORDER BY checked_at,uid LIMIT 1100
            ), due AS (
                SELECT record FROM candidates WHERE next_at<=$now ORDER BY next_at,uid LIMIT 100
            )
            SELECT record FROM sweep UNION SELECT record FROM due
            """;
        var now = DateTimeOffset.UtcNow;
        cmd.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$ms", now.ToUnixTimeMilliseconds());
        using var rows = cmd.ExecuteReader();
        HashSet<long> ids = [];
        while (rows.Read()) ids.Add(rows.GetInt64(0));
        rows.Close();
        cmd.CommandText = """
            SELECT count(*) FROM retries r LEFT JOIN retry_checks c USING(uid)
            WHERE coalesce(c.checked_at,r.first_at*1000) NOT BETWEEN $ms-1800000 AND $ms
            """;
        Console.Error.WriteLine($"stage=retry-sweep selected={ids.Count} overdue={cmd.ExecuteScalar()}");
        return ids;
    }

    private void MarkChecked(Microsoft.Data.Sqlite.SqliteTransaction tx, HashSet<long>? records)
    {
        if (records == null || records.Count == 0) return;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO retry_checks
            SELECT i.uid,$now FROM items i JOIN retries r ON r.uid=i.uid
            WHERE i.active=1 AND i.record IN (SELECT value FROM json_each($records))
            """;
        cmd.Parameters.AddWithValue("$records", System.Text.Json.JsonSerializer.Serialize(records));
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }

    private static readonly string[] RuleIssues = ["MissingPart", "UnsupportedStructure"];
    internal static string RetryPrefix(string policy, string issue) =>
        (issue switch
        {
            "MissingPart" => "part-v1",
            "UnsupportedStructure" => "structure-v1",
            _ => "general-v1"
        }) + "/" + policy + "/";

    // Run inside publication so a crash cannot strand a repaired message behind an old UID.
    private void ReconcileRetries(Microsoft.Data.Sqlite.SqliteTransaction tx)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO retries(uid,fingerprint,issue,attempts,first_at,last_at,next_at)
              SELECT current.uid,'','Changed',0,$now,$now,0 FROM retries r
              JOIN items old ON old.uid=r.uid AND old.active=0
              JOIN items current ON current.record=old.record AND current.active=1;
            DELETE FROM retries WHERE NOT EXISTS(SELECT 1 FROM items WHERE uid=retries.uid AND active=1);
            """;
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.ExecuteNonQuery();
    }

    // Conversion and view validation share one rollback boundary.
    private void UpgradeRetries(Microsoft.Data.Sqlite.SqliteTransaction tx, string policy)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        // The former build GUID did not identify a rule. Preserve the suffix,
        // deadline and attempts on compatible upgrades. Changed has no key.
        cmd.CommandText = """
            UPDATE retries SET fingerprint=$prefix || substr(fingerprint,38+length($policy))
            WHERE substr(fingerprint,37,1)='/' AND substr(fingerprint,1,36) GLOB
            '????????-????-????-????-????????????' AND substr(fingerprint,38,length($policy))=$policy
            AND CASE WHEN issue IN ('MissingPart','UnsupportedStructure') THEN issue ELSE '' END=$issue;
            UPDATE retries SET next_at=min(coalesce(next_at,$due+uid%300),$due+uid%300)
            WHERE fingerprint<>'' AND instr(fingerprint,$prefix)<>1
            AND CASE WHEN issue IN ('MissingPart','UnsupportedStructure') THEN issue ELSE '' END=$issue;
            """;
        cmd.Parameters.AddWithValue("$policy", policy + "/");
        cmd.Parameters.AddWithValue("$due", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        foreach (var issue in RuleIssues.Append(""))
        {
            cmd.Parameters.AddWithValue("$prefix", RetryPrefix(policy, issue));
            cmd.Parameters.AddWithValue("$issue", issue);
            cmd.ExecuteNonQuery();
            cmd.Parameters.RemoveAt("$issue");
            cmd.Parameters.RemoveAt("$prefix");
        }
    }

    internal uint? DueRetry(long now)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT r.uid FROM retries r JOIN items i ON i.uid=r.uid AND i.active=1
            WHERE r.next_at IS NOT NULL AND r.next_at<=$now ORDER BY r.next_at,r.uid LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$now", now);
        return cmd.ExecuteScalar() is long uid ? checked((uint)uid) : null;
    }

    internal string RetryStats(long now)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT count(*),
              coalesce(sum(CASE WHEN r.uid IS NULL AND i.digest<>'' THEN 1 ELSE 0 END),0),
              coalesce(sum(CASE WHEN (r.uid IS NULL AND i.digest='') OR r.next_at<=$now THEN 1 ELSE 0 END),0),
              coalesce(sum(CASE WHEN r.next_at>$now THEN 1 ELSE 0 END),0),
              coalesce(sum(CASE WHEN r.uid IS NOT NULL AND r.next_at IS NULL THEN 1 ELSE 0 END),0),
              coalesce(max(CASE WHEN r.uid IS NOT NULL THEN max(0,$now-r.first_at) END),0),
              coalesce(sum(CASE WHEN r.next_at<=$now THEN 1 ELSE 0 END),0)
            FROM items i
            LEFT JOIN retries r ON r.uid=i.uid
            WHERE i.active=1
            """;
        cmd.Parameters.AddWithValue("$now", now);
        using var rows = cmd.ExecuteReader();
        rows.Read();
        return FormattableString.Invariant($"active={rows.GetInt64(0)} verified={rows.GetInt64(1)} pending={rows.GetInt64(2)} deferred={rows.GetInt64(3)} quarantined={rows.GetInt64(4)} oldest_seconds={rows.GetInt64(5)} due={rows.GetInt64(6)}");
    }
}
