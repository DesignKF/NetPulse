using System.Text.Json;
using NetPulse.Core.Models;
using NetPulse.Core.Services;

namespace NetPulse.Core.Tests;

public sealed class DataExporterTests
{
    [Fact]
    public void ExportAppsToCsv_EscapesQuotesAndCommas()
    {
        var apps = new[]
        {
            new AppTrafficSummary
            {
                ExePath = @"C:\Apps\My App, Inc\app.exe",
                DisplayName = "My \"Quoted\" App, Pro",
                ProcessName = "app",
                Publisher = "Acme, LLC",
                BytesReceived = 2048,
                BytesSent = 1024,
                IsBlockedOutbound = true,
                UsageSharePercent = 100
            }
        };

        var csv = DataExporter.ExportAppsToCsv(apps);
        Assert.Contains("\"My \"\"Quoted\"\" App, Pro\"", csv);
        Assert.Contains("\"Acme, LLC\"", csv);
        Assert.Contains("3072", csv);
    }

    [Fact]
    public void ExportHistoryToJson_ProducesValidJsonArray()
    {
        var buckets = new[]
        {
            new UsageBucket(new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc), "Dec 12", 1024, 512)
        };

        var json = DataExporter.ExportHistoryToJson(buckets);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(1, doc.RootElement.GetArrayLength());
    }
}
