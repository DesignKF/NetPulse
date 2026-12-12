using System.Globalization;
using Microsoft.Data.Sqlite;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;

namespace NetPulse.Core.Storage;

public sealed class SqliteTrafficRepository : ITrafficRepository, IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _initialized;

    public string DatabasePath { get; }

    public SqliteTrafficRepository(string? databasePath = null)
    {
        DatabasePath = string.IsNullOrWhiteSpace(databasePath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NetPulse",
                "netpulse.db")
            : databasePath;

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized)
        {
            return;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            var directory = Path.GetDirectoryName(DatabasePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA foreign_keys = ON;

                CREATE TABLE IF NOT EXISTS applications (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    exe_path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    process_name TEXT NOT NULL,
                    display_name TEXT NOT NULL,
                    publisher TEXT NOT NULL DEFAULT '',
                    first_seen_utc TEXT NOT NULL,
                    last_seen_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS traffic_buckets (
                    app_id INTEGER NOT NULL,
                    granularity INTEGER NOT NULL,
                    bucket_utc TEXT NOT NULL,
                    bytes_received INTEGER NOT NULL DEFAULT 0,
                    bytes_sent INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (app_id, granularity, bucket_utc),
                    FOREIGN KEY (app_id) REFERENCES applications(id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS idx_traffic_buckets_gran_time
                    ON traffic_buckets(granularity, bucket_utc);

                CREATE TABLE IF NOT EXISTS firewall_rules (
                    exe_path TEXT PRIMARY KEY COLLATE NOCASE,
                    display_name TEXT NOT NULL,
                    block_outbound INTEGER NOT NULL DEFAULT 0,
                    block_inbound INTEGER NOT NULL DEFAULT 0,
                    created_utc TEXT NOT NULL,
                    notes TEXT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            _initialized = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordTrafficBatchAsync(
        DateTime utcNow,
        IEnumerable<ProcessTrafficDelta> deltas,
        CancellationToken ct = default)
    {
        var items = deltas
            .Where(d => (d.BytesReceived > 0 || d.BytesSent > 0) && !string.IsNullOrWhiteSpace(d.ExePath))
            .GroupBy(d => d.ExePath, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                return new ProcessTrafficDelta(
                    first.ProcessId,
                    first.ProcessName,
                    first.ExePath,
                    first.DisplayName,
                    first.Publisher,
                    g.Sum(x => x.BytesReceived),
                    g.Sum(x => x.BytesSent));
            })
            .ToList();

        if (items.Count == 0)
        {
            return;
        }

        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        var utc = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
        var seenIso = utc.ToString("O", CultureInfo.InvariantCulture);
        var minuteKey = FormatBucketKey(BucketGranularity.Minute, utc);
        var hourKey = FormatBucketKey(BucketGranularity.Hour, utc);
        var dayKey = FormatBucketKey(BucketGranularity.Day, utc);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var upsertAppCmd = conn.CreateCommand();
            upsertAppCmd.Transaction = tx;
            upsertAppCmd.CommandText = """
                INSERT INTO applications (exe_path, process_name, display_name, publisher, first_seen_utc, last_seen_utc)
                VALUES ($exe_path, $process_name, $display_name, $publisher, $seen, $seen)
                ON CONFLICT(exe_path) DO UPDATE SET
                    process_name = CASE WHEN length(excluded.process_name) > 0 THEN excluded.process_name ELSE applications.process_name END,
                    display_name = CASE WHEN length(excluded.display_name) > 0 THEN excluded.display_name ELSE applications.display_name END,
                    publisher = CASE WHEN length(excluded.publisher) > 0 THEN excluded.publisher ELSE applications.publisher END,
                    last_seen_utc = excluded.last_seen_utc
                RETURNING id;
                """;
            var pExePath = upsertAppCmd.Parameters.Add("$exe_path", SqliteType.Text);
            var pProcName = upsertAppCmd.Parameters.Add("$process_name", SqliteType.Text);
            var pDispName = upsertAppCmd.Parameters.Add("$display_name", SqliteType.Text);
            var pPublisher = upsertAppCmd.Parameters.Add("$publisher", SqliteType.Text);
            var pSeen = upsertAppCmd.Parameters.Add("$seen", SqliteType.Text);

            await using var upsertBucketCmd = conn.CreateCommand();
            upsertBucketCmd.Transaction = tx;
            upsertBucketCmd.CommandText = """
                INSERT INTO traffic_buckets (app_id, granularity, bucket_utc, bytes_received, bytes_sent)
                VALUES ($app_id, $granularity, $bucket_utc, $bytes_received, $bytes_sent)
                ON CONFLICT(app_id, granularity, bucket_utc) DO UPDATE SET
                    bytes_received = traffic_buckets.bytes_received + excluded.bytes_received,
                    bytes_sent = traffic_buckets.bytes_sent + excluded.bytes_sent;
                """;
            var pAppId = upsertBucketCmd.Parameters.Add("$app_id", SqliteType.Integer);
            var pGranularity = upsertBucketCmd.Parameters.Add("$granularity", SqliteType.Integer);
            var pBucketUtc = upsertBucketCmd.Parameters.Add("$bucket_utc", SqliteType.Text);
            var pRecv = upsertBucketCmd.Parameters.Add("$bytes_received", SqliteType.Integer);
            var pSent = upsertBucketCmd.Parameters.Add("$bytes_sent", SqliteType.Integer);

            foreach (var item in items)
            {
                pExePath.Value = item.ExePath;
                pProcName.Value = string.IsNullOrWhiteSpace(item.ProcessName)
                    ? Path.GetFileNameWithoutExtension(item.ExePath)
                    : item.ProcessName;
                pDispName.Value = string.IsNullOrWhiteSpace(item.DisplayName)
                    ? pProcName.Value
                    : item.DisplayName;
                pPublisher.Value = item.Publisher ?? string.Empty;
                pSeen.Value = seenIso;

                var appId = Convert.ToInt64(
                    await upsertAppCmd.ExecuteScalarAsync(ct).ConfigureAwait(false),
                    CultureInfo.InvariantCulture);

                pAppId.Value = appId;
                pRecv.Value = item.BytesReceived;
                pSent.Value = item.BytesSent;

                pGranularity.Value = (int)BucketGranularity.Minute;
                pBucketUtc.Value = minuteKey;
                await upsertBucketCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                pGranularity.Value = (int)BucketGranularity.Hour;
                pBucketUtc.Value = hourKey;
                await upsertBucketCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                pGranularity.Value = (int)BucketGranularity.Day;
                pBucketUtc.Value = dayKey;
                await upsertBucketCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AppTrafficSummary>> GetAppUsageAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        var (granularity, fromKey, toKey) = SelectQueryWindow(fromUtc, toUtc);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT
                    a.id,
                    a.exe_path,
                    a.display_name,
                    a.process_name,
                    a.publisher,
                    a.last_seen_utc,
                    COALESCE(SUM(tb.bytes_received), 0) AS recv_total,
                    COALESCE(SUM(tb.bytes_sent), 0) AS sent_total,
                    COALESCE(fr.block_outbound, 0) AS block_outbound,
                    COALESCE(fr.block_inbound, 0) AS block_inbound
                FROM applications a
                INNER JOIN traffic_buckets tb
                    ON tb.app_id = a.id
                    AND tb.granularity = $granularity
                    AND ($from_key IS NULL OR tb.bucket_utc >= $from_key)
                    AND ($to_key IS NULL OR tb.bucket_utc <= $to_key)
                LEFT JOIN firewall_rules fr
                    ON fr.exe_path = a.exe_path
                GROUP BY a.id
                HAVING (recv_total + sent_total) > 0
                ORDER BY (recv_total + sent_total) DESC;
                """;
            cmd.Parameters.AddWithValue("$granularity", (int)granularity);
            cmd.Parameters.AddWithValue("$from_key", (object?)fromKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$to_key", (object?)toKey ?? DBNull.Value);

            var list = new List<AppTrafficSummary>();
            long grandTotal = 0;

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var recv = reader.GetInt64(6);
                var sent = reader.GetInt64(7);
                var lastSeen = DateTime.TryParse(
                    reader.GetString(5),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var parsed)
                    ? parsed
                    : DateTime.UtcNow;

                var item = new AppTrafficSummary
                {
                    AppId = reader.GetInt64(0),
                    ExePath = reader.GetString(1),
                    DisplayName = reader.GetString(2),
                    ProcessName = reader.GetString(3),
                    Publisher = reader.GetString(4),
                    LastSeenUtc = lastSeen,
                    BytesReceived = recv,
                    BytesSent = sent,
                    IsBlockedOutbound = reader.GetInt64(8) != 0,
                    IsBlockedInbound = reader.GetInt64(9) != 0
                };
                grandTotal += item.TotalBytes;
                list.Add(item);
            }

            if (grandTotal > 0)
            {
                foreach (var app in list)
                {
                    app.UsageSharePercent = Math.Round((double)app.TotalBytes / grandTotal * 100.0, 2);
                }
            }

            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<UsageBucket>> GetUsageHistoryAsync(
        BucketGranularity granularity,
        DateTime fromUtc,
        DateTime toUtc,
        string? exePathFilter = null,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        var fromKey = FormatBucketKey(granularity, fromUtc);
        var toKey = FormatBucketKey(granularity, toUtc);
        var hasFilter = !string.IsNullOrWhiteSpace(exePathFilter);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = hasFilter
                ? """
                  SELECT tb.bucket_utc, COALESCE(SUM(tb.bytes_received), 0), COALESCE(SUM(tb.bytes_sent), 0)
                  FROM traffic_buckets tb
                  INNER JOIN applications a ON a.id = tb.app_id
                  WHERE tb.granularity = $granularity
                    AND tb.bucket_utc >= $from_key
                    AND tb.bucket_utc <= $to_key
                    AND a.exe_path = $exe_path
                  GROUP BY tb.bucket_utc
                  ORDER BY tb.bucket_utc ASC;
                  """
                : """
                  SELECT tb.bucket_utc, COALESCE(SUM(tb.bytes_received), 0), COALESCE(SUM(tb.bytes_sent), 0)
                  FROM traffic_buckets tb
                  WHERE tb.granularity = $granularity
                    AND tb.bucket_utc >= $from_key
                    AND tb.bucket_utc <= $to_key
                  GROUP BY tb.bucket_utc
                  ORDER BY tb.bucket_utc ASC;
                  """;

            cmd.Parameters.AddWithValue("$granularity", (int)granularity);
            cmd.Parameters.AddWithValue("$from_key", fromKey);
            cmd.Parameters.AddWithValue("$to_key", toKey);
            if (hasFilter)
            {
                cmd.Parameters.AddWithValue("$exe_path", exePathFilter!);
            }

            var buckets = new List<UsageBucket>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = reader.GetString(0);
                var bucketTime = ParseBucketKey(granularity, key);
                var label = FormatBucketLabel(granularity, bucketTime);
                buckets.Add(new UsageBucket(
                    bucketTime,
                    label,
                    reader.GetInt64(1),
                    reader.GetInt64(2)));
            }

            return buckets;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(long Received, long Sent)> GetTotalsAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        var (granularity, fromKey, toKey) = SelectQueryWindow(fromUtc, toUtc);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COALESCE(SUM(bytes_received), 0), COALESCE(SUM(bytes_sent), 0)
                FROM traffic_buckets
                WHERE granularity = $granularity
                  AND ($from_key IS NULL OR bucket_utc >= $from_key)
                  AND ($to_key IS NULL OR bucket_utc <= $to_key);
                """;
            cmd.Parameters.AddWithValue("$granularity", (int)granularity);
            cmd.Parameters.AddWithValue("$from_key", (object?)fromKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$to_key", (object?)toKey ?? DBNull.Value);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return (reader.GetInt64(0), reader.GetInt64(1));
            }

            return (0, 0);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AppFirewallRule>> GetFirewallRulesAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT exe_path, display_name, block_outbound, block_inbound, created_utc, notes
                FROM firewall_rules
                ORDER BY display_name ASC;
                """;

            var rules = new List<AppFirewallRule>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var created = DateTime.TryParse(
                    reader.GetString(4),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var dt)
                    ? dt
                    : DateTime.UtcNow;

                rules.Add(new AppFirewallRule
                {
                    ExePath = reader.GetString(0),
                    DisplayName = reader.GetString(1),
                    BlockOutbound = reader.GetInt64(2) != 0,
                    BlockInbound = reader.GetInt64(3) != 0,
                    CreatedUtc = created,
                    Notes = reader.IsDBNull(5) ? null : reader.GetString(5)
                });
            }

            return rules;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertFirewallRuleAsync(AppFirewallRule rule, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();

            if (!rule.IsBlockingAny)
            {
                cmd.CommandText = "DELETE FROM firewall_rules WHERE exe_path = $exe_path;";
                cmd.Parameters.AddWithValue("$exe_path", rule.ExePath);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return;
            }

            cmd.CommandText = """
                INSERT INTO firewall_rules (exe_path, display_name, block_outbound, block_inbound, created_utc, notes)
                VALUES ($exe_path, $display_name, $block_outbound, $block_inbound, $created_utc, $notes)
                ON CONFLICT(exe_path) DO UPDATE SET
                    display_name = excluded.display_name,
                    block_outbound = excluded.block_outbound,
                    block_inbound = excluded.block_inbound,
                    notes = excluded.notes;
                """;
            cmd.Parameters.AddWithValue("$exe_path", rule.ExePath);
            cmd.Parameters.AddWithValue("$display_name", rule.DisplayName);
            cmd.Parameters.AddWithValue("$block_outbound", rule.BlockOutbound ? 1 : 0);
            cmd.Parameters.AddWithValue("$block_inbound", rule.BlockInbound ? 1 : 0);
            cmd.Parameters.AddWithValue("$created_utc", rule.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$notes", (object?)rule.Notes ?? DBNull.Value);

            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteFirewallRuleAsync(string exePath, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM firewall_rules WHERE exe_path = $exe_path;";
            cmd.Parameters.AddWithValue("$exe_path", exePath);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task PruneOldDataAsync(int dailyRetentionDays, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        var now = DateTime.UtcNow;
        var minuteCutoff = FormatBucketKey(BucketGranularity.Minute, now.AddDays(-7));
        var hourCutoff = FormatBucketKey(BucketGranularity.Hour, now.AddDays(-90));

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM traffic_buckets WHERE granularity = $g AND bucket_utc < $cutoff;";
                cmd.Parameters.AddWithValue("$g", (int)BucketGranularity.Minute);
                cmd.Parameters.AddWithValue("$cutoff", minuteCutoff);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM traffic_buckets WHERE granularity = $g AND bucket_utc < $cutoff;";
                cmd.Parameters.AddWithValue("$g", (int)BucketGranularity.Hour);
                cmd.Parameters.AddWithValue("$cutoff", hourCutoff);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (dailyRetentionDays > 0)
            {
                var dayCutoff = FormatBucketKey(BucketGranularity.Day, now.AddDays(-dailyRetentionDays));
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM traffic_buckets WHERE granularity = $g AND bucket_utc < $cutoff;";
                cmd.Parameters.AddWithValue("$g", (int)BucketGranularity.Day);
                cmd.Parameters.AddWithValue("$cutoff", dayCutoff);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearTrafficHistoryAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM traffic_buckets;
                DELETE FROM applications;
                PRAGMA wal_checkpoint(TRUNCATE);
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public long GetDatabaseSizeBytes()
    {
        try
        {
            long size = 0;
            if (File.Exists(DatabasePath))
            {
                size += new FileInfo(DatabasePath).Length;
            }
            var walPath = DatabasePath + "-wal";
            if (File.Exists(walPath))
            {
                size += new FileInfo(walPath).Length;
            }
            return size;
        }
        catch
        {
            return 0;
        }
    }

    public static string FormatBucketKey(BucketGranularity granularity, DateTime utcTime)
    {
        var utc = utcTime.Kind == DateTimeKind.Utc ? utcTime : utcTime.ToUniversalTime();
        return granularity switch
        {
            BucketGranularity.Minute => utc.ToString("yyyy-MM-dd'T'HH:mm':00Z'", CultureInfo.InvariantCulture),
            BucketGranularity.Hour => utc.ToString("yyyy-MM-dd'T'HH':00:00Z'", CultureInfo.InvariantCulture),
            BucketGranularity.Day => utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };
    }

    private static DateTime ParseBucketKey(BucketGranularity granularity, string key)
    {
        return granularity switch
        {
            BucketGranularity.Day => DateTime.SpecifyKind(
                DateTime.ParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateTimeKind.Utc),
            _ => DateTime.Parse(key, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime()
        };
    }

    private static string FormatBucketLabel(BucketGranularity granularity, DateTime utcTime)
    {
        var local = utcTime.ToLocalTime();
        return granularity switch
        {
            BucketGranularity.Minute => local.ToString("HH:mm", CultureInfo.InvariantCulture),
            BucketGranularity.Hour => local.ToString("HH:00", CultureInfo.InvariantCulture),
            BucketGranularity.Day => local.ToString("MMM dd", CultureInfo.InvariantCulture),
            _ => local.ToString("MMM dd", CultureInfo.InvariantCulture)
        };
    }

    private static (BucketGranularity Granularity, string? FromKey, string? ToKey) SelectQueryWindow(
        DateTime? fromUtc,
        DateTime? toUtc)
    {
        if (fromUtc is null && toUtc is null)
        {
            return (BucketGranularity.Day, null, null);
        }

        var now = DateTime.UtcNow;
        var effectiveFrom = fromUtc.HasValue
            ? (fromUtc.Value.Kind == DateTimeKind.Utc ? fromUtc.Value : fromUtc.Value.ToUniversalTime())
            : DateTime.MinValue;
        var effectiveTo = toUtc.HasValue
            ? (toUtc.Value.Kind == DateTimeKind.Utc ? toUtc.Value : toUtc.Value.ToUniversalTime())
            : now;

        var span = effectiveTo - effectiveFrom;

        BucketGranularity granularity;
        if (effectiveFrom >= now.AddDays(-6) && span <= TimeSpan.FromHours(26))
        {
            granularity = BucketGranularity.Minute;
        }
        else if (effectiveFrom >= now.AddDays(-85) && span <= TimeSpan.FromDays(85))
        {
            granularity = BucketGranularity.Hour;
        }
        else
        {
            granularity = BucketGranularity.Day;
        }

        return (
            granularity,
            fromUtc.HasValue ? FormatBucketKey(granularity, effectiveFrom) : null,
            toUtc.HasValue ? FormatBucketKey(granularity, effectiveTo) : null
        );
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (!_initialized)
        {
            await InitializeAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 3000;";
        await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return conn;
    }

    public void Dispose()
    {
        _gate.Dispose();
        SqliteConnection.ClearAllPools();
    }
}
