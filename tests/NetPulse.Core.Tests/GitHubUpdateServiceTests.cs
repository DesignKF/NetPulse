using System.Net;
using System.Security.Cryptography;
using System.Text;
using NetPulse.Core.Models;
using NetPulse.Core.Services;

namespace NetPulse.Core.Tests;

public sealed class GitHubUpdateServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly JsonSettingsService _settings;

    public GitHubUpdateServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"netpulse-upd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _settings = new JsonSettingsService(Path.Combine(_tempDir, "settings.json"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Theory]
    [InlineData("1.0.0", "1.1.0", -1)]
    [InlineData("v1.1.0", "1.1.0", 0)]
    [InlineData("1.2.0", "1.1.9", 1)]
    [InlineData("1.1.0-beta.1", "1.1.0", -1)]
    [InlineData("1.1.0", "v1.1.0+build12", 0)]
    public void CompareVersions_HandlesPrefixesAndPreReleases(string current, string latest, int expectedSign)
    {
        int cmp = Math.Sign(GitHubUpdateService.CompareVersions(current, latest));
        Assert.Equal(expectedSign, cmp);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_ParsesGitHubReleaseAndVerifiesSha256Download()
    {
        var payloadBytes = Encoding.UTF8.GetBytes("MZ-simulated-netpulse-executable-binary-content");
        var validSha = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();

        var releaseJson = $$"""
            {
              "tag_name": "v1.2.0",
              "name": "NetPulse v1.2.0",
              "body": "Added quotas, lockdown, and self-updater.",
              "html_url": "https://github.com/DesignKF/NetPulse/releases/tag/v1.2.0",
              "published_at": "2026-12-12T08:00:00Z",
              "assets": [
                {
                  "name": "NetPulse-win-x64.exe",
                  "size": {{payloadBytes.Length}},
                  "browser_download_url": "https://downloads.test/NetPulse-win-x64.exe"
                },
                {
                  "name": "NetPulse-win-x64.exe.sha256",
                  "size": 90,
                  "browser_download_url": "https://downloads.test/NetPulse-win-x64.exe.sha256"
                }
              ]
            }
            """;

        var handler = new FakeHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
                };
            }
            if (url.EndsWith("NetPulse-win-x64.exe", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payloadBytes)
                };
            }
            if (url.EndsWith("NetPulse-win-x64.exe.sha256", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{validSha}  NetPulse-win-x64.exe", Encoding.UTF8, "text/plain")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var service = new GitHubUpdateService("1.1.0", _settings, http, Path.Combine(_tempDir, "updates"));

        var check = await service.CheckForUpdatesAsync();
        Assert.True(check.IsUpdateAvailable);
        Assert.Equal("1.2.0", check.LatestVersion);
        Assert.Equal("NetPulse-win-x64.exe", check.AssetFileName);
        Assert.NotNull(check.ChecksumDownloadUrl);

        var downloadedPath = await service.DownloadUpdateAsync(check);
        Assert.True(File.Exists(downloadedPath));
        Assert.Equal(payloadBytes, await File.ReadAllBytesAsync(downloadedPath));
    }

    [Fact]
    public async Task DownloadUpdateAsync_RejectsAndDeletesCorruptedSha256()
    {
        var payloadBytes = Encoding.UTF8.GetBytes("MZ-tampered-content");
        var wrongSha = new string('a', 64);

        var handler = new FakeHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith(".exe", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payloadBytes) };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(wrongSha) };
        });

        using var http = new HttpClient(handler);
        var updatesDir = Path.Combine(_tempDir, "updates");
        var service = new GitHubUpdateService("1.1.0", _settings, http, updatesDir);

        var update = new UpdateCheckResult
        {
            IsUpdateAvailable = true,
            CurrentVersion = "1.1.0",
            LatestVersion = "1.2.0",
            AssetDownloadUrl = "https://downloads.test/NetPulse-win-x64.exe",
            AssetFileName = "NetPulse-win-x64.exe",
            AssetSizeBytes = payloadBytes.Length,
            ChecksumDownloadUrl = "https://downloads.test/NetPulse-win-x64.exe.sha256"
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadUpdateAsync(update));
        Assert.False(File.Exists(Path.Combine(updatesDir, "NetPulse-win-x64.exe")));
        Assert.False(File.Exists(Path.Combine(updatesDir, "NetPulse-win-x64.exe.download")));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_Handles404Gracefully()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var http = new HttpClient(handler);
        var service = new GitHubUpdateService("1.1.0", _settings, http, _tempDir);

        var result = await service.CheckForUpdatesAsync();
        Assert.False(result.IsUpdateAvailable);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public void UpdateScriptBuilder_GeneratesValidAtomicReplaceAndElevatedRestartScript()
    {
        var script = UpdateScriptBuilder.BuildReplaceAndRestartScript(
            4242,
            @"C:\Users\O'Brien\NetPulse.exe",
            @"C:\Temp\NetPulse-win-x64.exe",
            runElevated: true);

        Assert.Contains("$targetPid = 4242", script);
        Assert.Contains(@"C:\Users\O''Brien\NetPulse.exe", script);
        Assert.Contains("Copy-Item -LiteralPath $staged -Destination $target -Force", script);
        Assert.Contains("Start-Process -FilePath $target -Verb RunAs", script);
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
