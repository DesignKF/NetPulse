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
                    notes TEXT NULL,
                    expires_at_utc TEXT NULL,
                    until_restart INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS data_quotas (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    exe_path TEXT NOT NULL DEFAULT '' COLLATE NOCASE,
                    display_name TEXT NOT NULL,
                    period INTEGER NOT NULL,
                    limit_bytes INTEGER NOT NULL,
                    warn_percent INTEGER NOT NULL DEFAULT 80,
                    auto_block INTEGER NOT NULL DEFAULT 0,
                    exceed_action INTEGER NOT NULL DEFAULT 0,
                    throttle_bps INTEGER NOT NULL DEFAULT 262144,
                    is_enabled INTEGER NOT NULL DEFAULT 1,
                    last_warned_period_key TEXT NULL,
                    last_exceeded_period_key TEXT NULL,
                    created_utc TEXT NOT NULL,
                    UNIQUE (exe_path, period)
                );

                CREATE TABLE IF NOT EXISTS app_trust (
                    exe_path TEXT PRIMARY KEY COLLATE NOCASE,
                    display_name TEXT NOT NULL,
                    decision INTEGER NOT NULL,
                    decided_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS throttle_rules (
                    exe_path TEXT PRIMARY KEY COLLATE NOCASE,
                    display_name TEXT NOT NULL,
                    limit_bps INTEGER NOT NULL,
                    priority INTEGER NOT NULL DEFAULT 0,
                    created_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS alert_events (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    timestamp_utc TEXT NOT NULL,
                    category INTEGER NOT NULL,
                    severity INTEGER NOT NULL,
                    title TEXT NOT NULL,
                    message TEXT NOT NULL,
                    exe_path TEXT NULL,
                    is_read INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX IF NOT EXISTS idx_alert_events_time
                    ON alert_events(timestamp_utc DESC);

                CREATE TABLE IF NOT EXISTS custom_filter_rules (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    name TEXT NOT NULL,
                    exe_path TEXT NOT NULL DEFAULT '' COLLATE NOCASE,
                    display_name TEXT NOT NULL DEFAULT 'All Applications',
                    remote_addresses TEXT NOT NULL DEFAULT '',
                    remote_ports TEXT NOT NULL DEFAULT '',
                    protocol INTEGER NOT NULL DEFAULT 0,
                    zone INTEGER NOT NULL DEFAULT 0,
                    direction INTEGER NOT NULL DEFAULT 0,
                    action INTEGER NOT NULL DEFAULT 0,
                    is_enabled INTEGER NOT NULL DEFAULT 1,
                    schedule_enabled INTEGER NOT NULL DEFAULT 0,
                    schedule_days INTEGER NOT NULL DEFAULT 127,
                    schedule_start_min INTEGER NOT NULL DEFAULT 0,
                    schedule_end_min INTEGER NOT NULL DEFAULT 1439,
                    created_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS connection_history (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    exe_path TEXT NOT NULL COLLATE NOCASE,
                    process_name TEXT NOT NULL,
                    display_name TEXT NOT NULL,
                    protocol TEXT NOT NULL,
                    remote_address TEXT NOT NULL COLLATE NOCASE,
                    remote_port INTEGER NOT NULL,
                    remote_hostname TEXT NOT NULL DEFAULT '',
                    zone INTEGER NOT NULL DEFAULT 0,
                    first_seen_utc TEXT NOT NULL,
                    last_seen_utc TEXT NOT NULL,
                    hit_count INTEGER NOT NULL DEFAULT 1,
                    UNIQUE (exe_path, protocol, remote_address, remote_port)
                );

                CREATE INDEX IF NOT EXISTS idx_connection_history_last_seen
                    ON connection_history(last_seen_utc DESC);
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await EnsureSchemaMigrationsAsync(conn, ct).ConfigureAwait(false);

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
                SELECT exe_path, display_name, block_outbound, block_inbound, created_utc, notes, expires_at_utc, until_restart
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

                DateTime? expiresAt = null;
                if (!reader.IsDBNull(6) &&
                    DateTime.TryParse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expDt))
                {
                    expiresAt = expDt.ToUniversalTime();
                }

                rules.Add(new AppFirewallRule
                {
                    ExePath = reader.GetString(0),
                    DisplayName = reader.GetString(1),
                    BlockOutbound = reader.GetInt64(2) != 0,
                    BlockInbound = reader.GetInt64(3) != 0,
                    CreatedUtc = created,
                    Notes = reader.IsDBNull(5) ? null : reader.GetString(5),
                    ExpiresAtUtc = expiresAt,
                    UntilRestart = reader.GetInt64(7) != 0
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
                INSERT INTO firewall_rules (exe_path, display_name, block_outbound, block_inbound, created_utc, notes, expires_at_utc, until_restart)
                VALUES ($exe_path, $display_name, $block_outbound, $block_inbound, $created_utc, $notes, $expires_at_utc, $until_restart)
                ON CONFLICT(exe_path) DO UPDATE SET
                    display_name = excluded.display_name,
                    block_outbound = excluded.block_outbound,
                    block_inbound = excluded.block_inbound,
                    notes = excluded.notes,
                    expires_at_utc = excluded.expires_at_utc,
                    until_restart = excluded.until_restart;
                """;
            cmd.Parameters.AddWithValue("$exe_path", rule.ExePath);
            cmd.Parameters.AddWithValue("$display_name", rule.DisplayName);
            cmd.Parameters.AddWithValue("$block_outbound", rule.BlockOutbound ? 1 : 0);
            cmd.Parameters.AddWithValue("$block_inbound", rule.BlockInbound ? 1 : 0);
            cmd.Parameters.AddWithValue("$created_utc", rule.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$notes", (object?)rule.Notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$expires_at_utc", rule.ExpiresAtUtc.HasValue
                ? rule.ExpiresAtUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                : DBNull.Value);
            cmd.Parameters.AddWithValue("$until_restart", rule.UntilRestart ? 1 : 0);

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

    public async Task<IReadOnlyList<DataQuota>> GetQuotasAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, exe_path, display_name, period, limit_bytes, warn_percent, auto_block, is_enabled,
                       last_warned_period_key, last_exceeded_period_key, created_utc, exceed_action, throttle_bps
                FROM data_quotas
                ORDER BY CASE WHEN length(exe_path) = 0 THEN 0 ELSE 1 END, display_name ASC;
                """;

            var list = new List<DataQuota>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var created = DateTime.TryParse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                    ? dt
                    : DateTime.UtcNow;

                bool autoBlock = reader.GetInt64(6) != 0;
                var exceedAction = (QuotaExceedAction)reader.GetInt32(11);
                if (exceedAction == QuotaExceedAction.AlertOnly && autoBlock)
                {
                    exceedAction = QuotaExceedAction.AutoBlock;
                }

                list.Add(new DataQuota
                {
                    Id = reader.GetInt64(0),
                    ExePath = reader.GetString(1),
                    DisplayName = reader.GetString(2),
                    Period = (QuotaPeriod)reader.GetInt32(3),
                    LimitBytes = reader.GetInt64(4),
                    WarnPercent = reader.GetInt32(5),
                    AutoBlockOnExceed = autoBlock,
                    ExceedAction = exceedAction,
                    ThrottleBytesPerSecOnExceed = reader.GetInt64(12),
                    IsEnabled = reader.GetInt64(7) != 0,
                    LastWarnedPeriodKey = reader.IsDBNull(8) ? null : reader.GetString(8),
                    LastExceededPeriodKey = reader.IsDBNull(9) ? null : reader.GetString(9),
                    CreatedUtc = created
                });
            }

            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<long> UpsertQuotaAsync(DataQuota quota, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        var effectiveAction = quota.EffectiveExceedAction;
        quota.ExceedAction = effectiveAction;
        quota.AutoBlockOnExceed = effectiveAction == QuotaExceedAction.AutoBlock;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO data_quotas (
                    exe_path, display_name, period, limit_bytes, warn_percent, auto_block, exceed_action, throttle_bps, is_enabled,
                    last_warned_period_key, last_exceeded_period_key, created_utc
                )
                VALUES (
                    $exe_path, $display_name, $period, $limit_bytes, $warn_percent, $auto_block, $exceed_action, $throttle_bps, $is_enabled,
                    $warned_key, $exceeded_key, $created_utc
                )
                ON CONFLICT(exe_path, period) DO UPDATE SET
                    display_name = excluded.display_name,
                    limit_bytes = excluded.limit_bytes,
                    warn_percent = excluded.warn_percent,
                    auto_block = excluded.auto_block,
                    exceed_action = excluded.exceed_action,
                    throttle_bps = excluded.throttle_bps,
                    is_enabled = excluded.is_enabled
                RETURNING id;
                """;
            cmd.Parameters.AddWithValue("$exe_path", quota.ExePath ?? string.Empty);
            cmd.Parameters.AddWithValue("$display_name", quota.DisplayName);
            cmd.Parameters.AddWithValue("$period", (int)quota.Period);
            cmd.Parameters.AddWithValue("$limit_bytes", quota.LimitBytes);
            cmd.Parameters.AddWithValue("$warn_percent", quota.WarnPercent);
            cmd.Parameters.AddWithValue("$auto_block", effectiveAction == QuotaExceedAction.AutoBlock ? 1 : 0);
            cmd.Parameters.AddWithValue("$exceed_action", (int)effectiveAction);
            cmd.Parameters.AddWithValue("$throttle_bps", quota.ThrottleBytesPerSecOnExceed);
            cmd.Parameters.AddWithValue("$is_enabled", quota.IsEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$warned_key", (object?)quota.LastWarnedPeriodKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$exceeded_key", (object?)quota.LastExceededPeriodKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$created_utc", quota.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

            var id = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            quota.Id = id;
            return id;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteQuotaAsync(long quotaId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM data_quotas WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", quotaId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateQuotaAlertStateAsync(
        long quotaId,
        string? lastWarnedPeriodKey,
        string? lastExceededPeriodKey,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE data_quotas
                SET last_warned_period_key = $warned,
                    last_exceeded_period_key = $exceeded
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", quotaId);
            cmd.Parameters.AddWithValue("$warned", (object?)lastWarnedPeriodKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$exceeded", (object?)lastExceededPeriodKey ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AppTrustRecord>> GetTrustRecordsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT exe_path, display_name, decision, decided_utc FROM app_trust ORDER BY display_name ASC;";

            var list = new List<AppTrustRecord>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var decided = DateTime.TryParse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                    ? dt
                    : DateTime.UtcNow;

                list.Add(new AppTrustRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    (TrustDecision)reader.GetInt32(2),
                    decided));
            }
            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertTrustRecordAsync(AppTrustRecord record, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO app_trust (exe_path, display_name, decision, decided_utc)
                VALUES ($exe_path, $display_name, $decision, $decided_utc)
                ON CONFLICT(exe_path) DO UPDATE SET
                    display_name = excluded.display_name,
                    decision = excluded.decision,
                    decided_utc = excluded.decided_utc;
                """;
            cmd.Parameters.AddWithValue("$exe_path", record.ExePath);
            cmd.Parameters.AddWithValue("$display_name", record.DisplayName);
            cmd.Parameters.AddWithValue("$decision", (int)record.Decision);
            cmd.Parameters.AddWithValue("$decided_utc", record.DecidedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearTrustRecordsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM app_trust;";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AppThrottleRule>> GetThrottleRulesAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT exe_path, display_name, limit_bps, created_utc, priority FROM throttle_rules ORDER BY display_name ASC;";

            var list = new List<AppThrottleRule>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var created = DateTime.TryParse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                    ? dt
                    : DateTime.UtcNow;

                list.Add(new AppThrottleRule
                {
                    ExePath = reader.GetString(0),
                    DisplayName = reader.GetString(1),
                    LimitBytesPerSec = reader.GetInt64(2),
                    CreatedUtc = created,
                    Priority = (AppPriorityLevel)reader.GetInt32(4)
                });
            }
            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertThrottleRuleAsync(AppThrottleRule rule, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            if (!rule.HasAnyPolicy)
            {
                cmd.CommandText = "DELETE FROM throttle_rules WHERE exe_path = $exe_path;";
                cmd.Parameters.AddWithValue("$exe_path", rule.ExePath);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return;
            }

            cmd.CommandText = """
                INSERT INTO throttle_rules (exe_path, display_name, limit_bps, priority, created_utc)
                VALUES ($exe_path, $display_name, $limit_bps, $priority, $created_utc)
                ON CONFLICT(exe_path) DO UPDATE SET
                    display_name = excluded.display_name,
                    limit_bps = excluded.limit_bps,
                    priority = excluded.priority;
                """;
            cmd.Parameters.AddWithValue("$exe_path", rule.ExePath);
            cmd.Parameters.AddWithValue("$display_name", rule.DisplayName);
            cmd.Parameters.AddWithValue("$limit_bps", rule.LimitBytesPerSec);
            cmd.Parameters.AddWithValue("$priority", (int)rule.Priority);
            cmd.Parameters.AddWithValue("$created_utc", rule.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteThrottleRuleAsync(string exePath, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM throttle_rules WHERE exe_path = $exe_path;";
            cmd.Parameters.AddWithValue("$exe_path", exePath);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<long> AddAlertAsync(AlertEvent alert, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO alert_events (timestamp_utc, category, severity, title, message, exe_path, is_read)
                VALUES ($ts, $cat, $sev, $title, $msg, $exe, $read)
                RETURNING id;
                """;
            cmd.Parameters.AddWithValue("$ts", alert.TimestampUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$cat", (int)alert.Category);
            cmd.Parameters.AddWithValue("$sev", (int)alert.Severity);
            cmd.Parameters.AddWithValue("$title", alert.Title);
            cmd.Parameters.AddWithValue("$msg", alert.Message);
            cmd.Parameters.AddWithValue("$exe", (object?)alert.ExePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$read", alert.IsRead ? 1 : 0);

            var id = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            alert.Id = id;
            return id;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AlertEvent>> GetAlertsAsync(int limit = 200, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, timestamp_utc, category, severity, title, message, exe_path, is_read
                FROM alert_events
                ORDER BY id DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));

            var list = new List<AlertEvent>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var ts = DateTime.TryParse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                    ? dt
                    : DateTime.UtcNow;

                list.Add(new AlertEvent
                {
                    Id = reader.GetInt64(0),
                    TimestampUtc = ts,
                    Category = (AlertCategory)reader.GetInt32(2),
                    Severity = (AlertSeverity)reader.GetInt32(3),
                    Title = reader.GetString(4),
                    Message = reader.GetString(5),
                    ExePath = reader.IsDBNull(6) ? null : reader.GetString(6),
                    IsRead = reader.GetInt64(7) != 0
                });
            }
            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> GetUnreadAlertCountAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM alert_events WHERE is_read = 0;";
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkAllAlertsReadAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE alert_events SET is_read = 1 WHERE is_read = 0;";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAlertsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM alert_events;";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<CustomFilterRule>> GetCustomFilterRulesAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, name, exe_path, display_name, remote_addresses, remote_ports,
                       protocol, zone, direction, action, is_enabled,
                       schedule_enabled, schedule_days, schedule_start_min, schedule_end_min, created_utc
                FROM custom_filter_rules
                ORDER BY id DESC;
                """;

            var list = new List<CustomFilterRule>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var created = DateTime.TryParse(reader.GetString(15), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                    ? dt
                    : DateTime.UtcNow;

                list.Add(new CustomFilterRule
                {
                    Id = reader.GetInt64(0),
                    Name = reader.GetString(1),
                    ExePath = reader.GetString(2),
                    DisplayName = reader.GetString(3),
                    RemoteAddresses = reader.GetString(4),
                    RemotePorts = reader.GetString(5),
                    Protocol = (FilterRuleProtocol)reader.GetInt32(6),
                    Zone = (NetworkZone)reader.GetInt32(7),
                    Direction = (FilterRuleDirection)reader.GetInt32(8),
                    Action = (FilterRuleAction)reader.GetInt32(9),
                    IsEnabled = reader.GetInt64(10) != 0,
                    ScheduleEnabled = reader.GetInt64(11) != 0,
                    ScheduleDays = (ScheduleDays)reader.GetInt32(12),
                    ScheduleStartMinutes = reader.GetInt32(13),
                    ScheduleEndMinutes = reader.GetInt32(14),
                    CreatedUtc = created
                });
            }
            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<long> UpsertCustomFilterRuleAsync(CustomFilterRule rule, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);

            if (rule.Id > 0)
            {
                await using var updateCmd = conn.CreateCommand();
                updateCmd.CommandText = """
                    UPDATE custom_filter_rules
                    SET name = $name,
                        exe_path = $exe_path,
                        display_name = $display_name,
                        remote_addresses = $remote_addresses,
                        remote_ports = $remote_ports,
                        protocol = $protocol,
                        zone = $zone,
                        direction = $direction,
                        action = $action,
                        is_enabled = $is_enabled,
                        schedule_enabled = $schedule_enabled,
                        schedule_days = $schedule_days,
                        schedule_start_min = $schedule_start_min,
                        schedule_end_min = $schedule_end_min
                    WHERE id = $id;
                    """;
                BindFilterParameters(updateCmd, rule);
                updateCmd.Parameters.AddWithValue("$id", rule.Id);
                int affected = await updateCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                if (affected > 0)
                {
                    return rule.Id;
                }
            }

            await using var insertCmd = conn.CreateCommand();
            insertCmd.CommandText = """
                INSERT INTO custom_filter_rules (
                    name, exe_path, display_name, remote_addresses, remote_ports,
                    protocol, zone, direction, action, is_enabled,
                    schedule_enabled, schedule_days, schedule_start_min, schedule_end_min, created_utc
                )
                VALUES (
                    $name, $exe_path, $display_name, $remote_addresses, $remote_ports,
                    $protocol, $zone, $direction, $action, $is_enabled,
                    $schedule_enabled, $schedule_days, $schedule_start_min, $schedule_end_min, $created_utc
                )
                RETURNING id;
                """;
            BindFilterParameters(insertCmd, rule);
            insertCmd.Parameters.AddWithValue("$created_utc", rule.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

            var id = Convert.ToInt64(await insertCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            rule.Id = id;
            return id;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteCustomFilterRuleAsync(long ruleId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM custom_filter_rules WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", ruleId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordConnectionHistoryBatchAsync(
        DateTime utcNow,
        IEnumerable<ConnectionHistoryEntry> entries,
        CancellationToken ct = default)
    {
        var list = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.ExePath) &&
                        !string.IsNullOrWhiteSpace(e.RemoteAddress) &&
                        e.RemoteAddress != "*")
            .ToList();
        if (list.Count == 0)
        {
            return;
        }

        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var utcIso = (utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime())
            .ToString("O", CultureInfo.InvariantCulture);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO connection_history (
                    exe_path, process_name, display_name, protocol,
                    remote_address, remote_port, remote_hostname, zone,
                    first_seen_utc, last_seen_utc, hit_count
                )
                VALUES (
                    $exe_path, $process_name, $display_name, $protocol,
                    $remote_address, $remote_port, $remote_hostname, $zone,
                    $first_seen, $last_seen, $hits
                )
                ON CONFLICT(exe_path, protocol, remote_address, remote_port) DO UPDATE SET
                    process_name = CASE WHEN length(excluded.process_name) > 0 THEN excluded.process_name ELSE connection_history.process_name END,
                    display_name = CASE WHEN length(excluded.display_name) > 0 THEN excluded.display_name ELSE connection_history.display_name END,
                    remote_hostname = CASE WHEN length(excluded.remote_hostname) > 0 AND excluded.remote_hostname <> excluded.remote_address THEN excluded.remote_hostname ELSE connection_history.remote_hostname END,
                    zone = excluded.zone,
                    last_seen_utc = excluded.last_seen_utc,
                    hit_count = connection_history.hit_count + excluded.hit_count;
                """;
            var pExe = cmd.Parameters.Add("$exe_path", SqliteType.Text);
            var pProc = cmd.Parameters.Add("$process_name", SqliteType.Text);
            var pDisp = cmd.Parameters.Add("$display_name", SqliteType.Text);
            var pProto = cmd.Parameters.Add("$protocol", SqliteType.Text);
            var pAddr = cmd.Parameters.Add("$remote_address", SqliteType.Text);
            var pPort = cmd.Parameters.Add("$remote_port", SqliteType.Integer);
            var pHost = cmd.Parameters.Add("$remote_hostname", SqliteType.Text);
            var pZone = cmd.Parameters.Add("$zone", SqliteType.Integer);
            var pFirst = cmd.Parameters.Add("$first_seen", SqliteType.Text);
            var pLast = cmd.Parameters.Add("$last_seen", SqliteType.Text);
            var pHits = cmd.Parameters.Add("$hits", SqliteType.Integer);

            foreach (var item in list)
            {
                pExe.Value = item.ExePath;
                pProc.Value = item.ProcessName ?? string.Empty;
                pDisp.Value = item.DisplayName ?? item.ProcessName ?? string.Empty;
                pProto.Value = item.Protocol ?? "TCPv4";
                pAddr.Value = item.RemoteAddress;
                pPort.Value = item.RemotePort;
                pHost.Value = item.RemoteHostname ?? string.Empty;
                pZone.Value = (int)item.Zone;
                pFirst.Value = item.FirstSeenUtc != default
                    ? item.FirstSeenUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                    : utcIso;
                pLast.Value = item.LastSeenUtc != default
                    ? item.LastSeenUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                    : utcIso;
                pHits.Value = Math.Max(1L, item.HitCount);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ConnectionHistoryEntry>> GetConnectionHistoryAsync(int limit = 500, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, exe_path, process_name, display_name, protocol,
                       remote_address, remote_port, remote_hostname, zone,
                       first_seen_utc, last_seen_utc, hit_count
                FROM connection_history
                ORDER BY last_seen_utc DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 5000));

            var list = new List<ConnectionHistoryEntry>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var firstSeen = DateTime.TryParse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var fdt)
                    ? fdt
                    : DateTime.UtcNow;
                var lastSeen = DateTime.TryParse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ldt)
                    ? ldt
                    : DateTime.UtcNow;

                list.Add(new ConnectionHistoryEntry
                {
                    Id = reader.GetInt64(0),
                    ExePath = reader.GetString(1),
                    ProcessName = reader.GetString(2),
                    DisplayName = reader.GetString(3),
                    Protocol = reader.GetString(4),
                    RemoteAddress = reader.GetString(5),
                    RemotePort = reader.GetInt32(6),
                    RemoteHostname = reader.GetString(7),
                    Zone = (NetworkZone)reader.GetInt32(8),
                    FirstSeenUtc = firstSeen,
                    LastSeenUtc = lastSeen,
                    HitCount = reader.GetInt64(11)
                });
            }
            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearConnectionHistoryAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM connection_history;";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void BindFilterParameters(SqliteCommand cmd, CustomFilterRule rule)
    {
        cmd.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(rule.Name) ? "Custom Filter" : rule.Name.Trim());
        cmd.Parameters.AddWithValue("$exe_path", rule.ExePath ?? string.Empty);
        cmd.Parameters.AddWithValue("$display_name", string.IsNullOrWhiteSpace(rule.DisplayName) ? "All Applications" : rule.DisplayName);
        cmd.Parameters.AddWithValue("$remote_addresses", rule.RemoteAddresses?.Trim() ?? string.Empty);
        cmd.Parameters.AddWithValue("$remote_ports", rule.RemotePorts?.Trim() ?? string.Empty);
        cmd.Parameters.AddWithValue("$protocol", (int)rule.Protocol);
        cmd.Parameters.AddWithValue("$zone", (int)rule.Zone);
        cmd.Parameters.AddWithValue("$direction", (int)rule.Direction);
        cmd.Parameters.AddWithValue("$action", (int)rule.Action);
        cmd.Parameters.AddWithValue("$is_enabled", rule.IsEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$schedule_enabled", rule.ScheduleEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$schedule_days", (int)rule.ScheduleDays);
        cmd.Parameters.AddWithValue("$schedule_start_min", Math.Clamp(rule.ScheduleStartMinutes, 0, 1439));
        cmd.Parameters.AddWithValue("$schedule_end_min", Math.Clamp(rule.ScheduleEndMinutes, 0, 1439));
    }

    private static async Task EnsureSchemaMigrationsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var fwCols = await GetColumnNamesAsync(conn, "firewall_rules", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(conn, fwCols, "firewall_rules", "expires_at_utc", "TEXT NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(conn, fwCols, "firewall_rules", "until_restart", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

        var throttleCols = await GetColumnNamesAsync(conn, "throttle_rules", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(conn, throttleCols, "throttle_rules", "priority", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

        var quotaCols = await GetColumnNamesAsync(conn, "data_quotas", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(conn, quotaCols, "data_quotas", "exceed_action", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(conn, quotaCols, "data_quotas", "throttle_bps", "INTEGER NOT NULL DEFAULT 262144", ct).ConfigureAwait(false);
    }

    private static async Task<HashSet<string>> GetColumnNamesAsync(SqliteConnection conn, string tableName, CancellationToken ct)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var info = conn.CreateCommand();
        info.CommandText = $"PRAGMA table_info({tableName});";
        await using var reader = await info.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            existing.Add(reader.GetString(1));
        }
        return existing;
    }

    private static async Task AddColumnIfMissingAsync(
        SqliteConnection conn,
        HashSet<string> existingCols,
        string tableName,
        string columnName,
        string columnDef,
        CancellationToken ct)
    {
        if (existingCols.Contains(columnName))
        {
            return;
        }

        await using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDef};";
        await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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
