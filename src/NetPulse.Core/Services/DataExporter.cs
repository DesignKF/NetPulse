using System.Globalization;
using System.Text;
using System.Text.Json;
using NetPulse.Core.Models;

namespace NetPulse.Core.Services;

public static class DataExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string ExportAppsToCsv(IEnumerable<AppTrafficSummary> apps)
    {
        var sb = new StringBuilder();
        sb.AppendLine("DisplayName,ProcessName,Publisher,ExePath,DownloadedBytes,UploadedBytes,TotalBytes,CurrentDownloadBps,CurrentUploadBps,ActiveConnections,IsBlockedOutbound,IsBlockedInbound,UsageSharePercent,LastSeenUtc");

        foreach (var app in apps)
        {
            sb.Append(EscapeCsv(app.DisplayName)).Append(',');
            sb.Append(EscapeCsv(app.ProcessName)).Append(',');
            sb.Append(EscapeCsv(app.Publisher)).Append(',');
            sb.Append(EscapeCsv(app.ExePath)).Append(',');
            sb.Append(app.BytesReceived.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(app.BytesSent.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(app.TotalBytes.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(app.CurrentDownloadBps.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(app.CurrentUploadBps.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(app.ActiveConnections.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(app.IsBlockedOutbound ? "true" : "false").Append(',');
            sb.Append(app.IsBlockedInbound ? "true" : "false").Append(',');
            sb.Append(app.UsageSharePercent.ToString("0.##", CultureInfo.InvariantCulture)).Append(',');
            sb.AppendLine(EscapeCsv(app.LastSeenUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
        }

        return sb.ToString();
    }

    public static string ExportHistoryToCsv(IEnumerable<UsageBucket> buckets)
    {
        var sb = new StringBuilder();
        sb.AppendLine("BucketUtc,Label,DownloadedBytes,UploadedBytes,TotalBytes");

        foreach (var bucket in buckets)
        {
            sb.Append(EscapeCsv(bucket.BucketUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))).Append(',');
            sb.Append(EscapeCsv(bucket.Label)).Append(',');
            sb.Append(bucket.BytesReceived.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(bucket.BytesSent.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.AppendLine(bucket.TotalBytes.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    public static string ExportAppsToJson(IEnumerable<AppTrafficSummary> apps) =>
        JsonSerializer.Serialize(apps.ToList(), JsonOptions);

    public static string ExportHistoryToJson(IEnumerable<UsageBucket> buckets) =>
        JsonSerializer.Serialize(buckets.ToList(), JsonOptions);

    public static string ExportConnectionHistoryToCsv(IEnumerable<ConnectionHistoryEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("DisplayName,ProcessName,ExePath,Protocol,RemoteAddress,RemotePort,RemoteHostname,Zone,FirstSeenUtc,LastSeenUtc,HitCount");

        foreach (var entry in entries)
        {
            sb.Append(EscapeCsv(entry.DisplayName)).Append(',');
            sb.Append(EscapeCsv(entry.ProcessName)).Append(',');
            sb.Append(EscapeCsv(entry.ExePath)).Append(',');
            sb.Append(EscapeCsv(entry.Protocol)).Append(',');
            sb.Append(EscapeCsv(entry.RemoteAddress)).Append(',');
            sb.Append(entry.RemotePort.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(EscapeCsv(entry.RemoteHostname)).Append(',');
            sb.Append(EscapeCsv(entry.ZoneLabel)).Append(',');
            sb.Append(EscapeCsv(entry.FirstSeenUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))).Append(',');
            sb.Append(EscapeCsv(entry.LastSeenUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))).Append(',');
            sb.AppendLine(entry.HitCount.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        return value;
    }
}
