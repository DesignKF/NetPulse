using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;

namespace NetPulse.Core.Services;

public sealed class GitHubUpdateService : IUpdateService
{
    private readonly ISettingsService _settingsService;
    private readonly HttpClient _httpClient;
    private readonly string _updatesDirectory;
    private readonly bool _preferInstaller;

    public string CurrentVersion { get; }

    public GitHubUpdateService(
        string currentVersion,
        ISettingsService settingsService,
        HttpClient? httpClient = null,
        string? updatesDirectory = null,
        bool preferInstaller = false)
    {
        CurrentVersion = NormalizeVersionString(currentVersion);
        _settingsService = settingsService;
        _httpClient = httpClient ?? CreateDefaultHttpClient();
        _preferInstaller = preferInstaller;
        _updatesDirectory = string.IsNullOrWhiteSpace(updatesDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NetPulse",
                "Updates")
            : updatesDirectory;
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        var settings = _settingsService.Load();
        var owner = string.IsNullOrWhiteSpace(settings.UpdateRepoOwner) ? "DesignKF" : settings.UpdateRepoOwner.Trim();
        var repo = string.IsNullOrWhiteSpace(settings.UpdateRepoName) ? "NetPulse" : settings.UpdateRepoName.Trim();
        var apiUrl = $"https://api.github.com/repos/{owner}/{repo}/releases/latest";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            request.Headers.UserAgent.ParseAdd($"NetPulse/{CurrentVersion}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult
                {
                    IsUpdateAvailable = false,
                    CurrentVersion = CurrentVersion,
                    LatestVersion = CurrentVersion,
                    ReleaseName = "No published releases yet",
                    ReleaseUrl = $"https://github.com/{owner}/{repo}/releases"
                };
            }

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult
                {
                    IsUpdateAvailable = false,
                    CurrentVersion = CurrentVersion,
                    LatestVersion = CurrentVersion,
                    ErrorMessage = $"GitHub API returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase})."
                };
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
            var latestVersion = NormalizeVersionString(tagName);
            var releaseName = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? tagName : tagName;
            var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;
            var htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? string.Empty : string.Empty;

            DateTimeOffset? publishedAt = null;
            if (root.TryGetProperty("published_at", out var pubEl) &&
                pubEl.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(pubEl.GetString(), out var parsedDate))
            {
                publishedAt = parsedDate;
            }

            string? exeUrl = null;
            string? exeName = null;
            long exeSize = 0;
            UpdateAssetKind assetKind = UpdateAssetKind.StandaloneExecutable;
            string? shaUrl = null;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                var setupAssets = new List<(string Name, string Url, long Size)>();
                var standaloneAssets = new List<(string Name, string Url, long Size)>();
                var shaAssets = new List<(string Name, string Url)>();

                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var aName = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    var aUrl = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() ?? string.Empty : string.Empty;
                    long aSize = asset.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var sz) ? sz : 0;

                    if (aName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(aUrl))
                    {
                        if (aName.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                        {
                            setupAssets.Add((aName, aUrl, aSize));
                        }
                        else
                        {
                            standaloneAssets.Add((aName, aUrl, aSize));
                        }
                    }
                    else if (aName.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(aUrl))
                    {
                        shaAssets.Add((aName, aUrl));
                    }
                }

                (string Name, string Url, long Size) chosen = default;
                if (_preferInstaller && setupAssets.Count > 0)
                {
                    chosen = setupAssets.FirstOrDefault(a =>
                        a.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase));
                    if (string.IsNullOrEmpty(chosen.Url))
                    {
                        chosen = setupAssets.FirstOrDefault();
                    }
                    assetKind = UpdateAssetKind.InstallerExecutable;
                }
                else
                {
                    chosen = standaloneAssets.FirstOrDefault(a =>
                        a.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase));
                    if (string.IsNullOrEmpty(chosen.Url))
                    {
                        chosen = standaloneAssets.FirstOrDefault();
                    }
                    assetKind = UpdateAssetKind.StandaloneExecutable;
                }

                if (!string.IsNullOrEmpty(chosen.Url))
                {
                    exeName = chosen.Name;
                    exeUrl = chosen.Url;
                    exeSize = chosen.Size;

                    var matchingSha = shaAssets.FirstOrDefault(s =>
                        s.Name.StartsWith(exeName, StringComparison.OrdinalIgnoreCase));
                    if (string.IsNullOrEmpty(matchingSha.Url))
                    {
                        matchingSha = shaAssets.FirstOrDefault(s =>
                            string.Equals(s.Name, $"{exeName}.sha256", StringComparison.OrdinalIgnoreCase));
                    }
                    shaUrl = string.IsNullOrEmpty(matchingSha.Url) ? null : matchingSha.Url;
                }
            }

            bool isNewer = !string.IsNullOrWhiteSpace(latestVersion) &&
                           CompareVersions(CurrentVersion, latestVersion) < 0;

            return new UpdateCheckResult
            {
                IsUpdateAvailable = isNewer,
                CurrentVersion = CurrentVersion,
                LatestVersion = string.IsNullOrWhiteSpace(latestVersion) ? CurrentVersion : latestVersion,
                ReleaseName = releaseName,
                ReleaseNotes = body,
                ReleaseUrl = htmlUrl,
                AssetDownloadUrl = exeUrl,
                AssetFileName = exeName,
                AssetSizeBytes = exeSize,
                AssetKind = assetKind,
                ChecksumDownloadUrl = shaUrl,
                PublishedAt = publishedAt
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                IsUpdateAvailable = false,
                CurrentVersion = CurrentVersion,
                LatestVersion = CurrentVersion,
                ErrorMessage = ex.Message
            };
        }
    }

    public async Task<string> DownloadUpdateAsync(
        UpdateCheckResult update,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.AssetDownloadUrl))
        {
            throw new InvalidOperationException("The selected release does not include a Windows executable asset.");
        }

        Directory.CreateDirectory(_updatesDirectory);

        var fileName = string.IsNullOrWhiteSpace(update.AssetFileName)
            ? $"NetPulse-{update.LatestVersion}-win-x64.exe"
            : update.AssetFileName;
        var destinationPath = Path.Combine(_updatesDirectory, fileName);
        var tempPath = destinationPath + ".download";

        if (File.Exists(tempPath))
        {
            File.Delete(tempPath);
        }

        progress?.Report(new UpdateDownloadProgress(0, update.AssetSizeBytes, 0, "Connecting to GitHub Releases..."));

        using (var request = new HttpRequestMessage(HttpMethod.Get, update.AssetDownloadUrl))
        {
            request.Headers.UserAgent.ParseAdd($"NetPulse/{CurrentVersion}");
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long totalBytes = response.Content.Headers.ContentLength ?? update.AssetSizeBytes;
            await using var remoteStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            var buffer = new byte[81920];
            long totalRead = 0;
            int read;
            while ((read = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                totalRead += read;

                double pct = totalBytes > 0 ? Math.Clamp((double)totalRead / totalBytes * 100.0, 0, 100) : 0;
                progress?.Report(new UpdateDownloadProgress(
                    totalRead,
                    totalBytes,
                    pct,
                    $"Downloading {ByteFormatter.FormatBytes(totalRead)}" +
                    (totalBytes > 0 ? $" / {ByteFormatter.FormatBytes(totalBytes)}" : string.Empty)));
            }
        }

        if (!string.IsNullOrWhiteSpace(update.ChecksumDownloadUrl))
        {
            progress?.Report(new UpdateDownloadProgress(update.AssetSizeBytes, update.AssetSizeBytes, 100, "Verifying SHA-256 checksum..."));
            try
            {
                using var shaReq = new HttpRequestMessage(HttpMethod.Get, update.ChecksumDownloadUrl);
                shaReq.Headers.UserAgent.ParseAdd($"NetPulse/{CurrentVersion}");
                using var shaRes = await _httpClient.SendAsync(shaReq, ct).ConfigureAwait(false);
                shaRes.EnsureSuccessStatusCode();

                var expectedContent = await shaRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var expectedHash = ExtractSha256Token(expectedContent);
                if (string.IsNullOrWhiteSpace(expectedHash))
                {
                    throw new InvalidDataException("Release SHA-256 checksum file did not contain a valid hash.");
                }

                await using var verifyStream = File.OpenRead(tempPath);
                var hashBytes = await SHA256.HashDataAsync(verifyStream, ct).ConfigureAwait(false);
                var actualHash = Convert.ToHexString(hashBytes);

                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Downloaded update failed SHA-256 verification (expected {expectedHash}, got {actualHash}).");
                }
            }
            catch
            {
                TryDelete(tempPath);
                throw;
            }
        }

        if (File.Exists(destinationPath))
        {
            File.Delete(destinationPath);
        }
        File.Move(tempPath, destinationPath);

        progress?.Report(new UpdateDownloadProgress(update.AssetSizeBytes, update.AssetSizeBytes, 100, "Update ready to install"));
        return destinationPath;
    }

    public static string NormalizeVersionString(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return "0.0.0";
        }

        var trimmed = version.Trim();
        if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[1..];
        }

        int plusIdx = trimmed.IndexOf('+');
        if (plusIdx >= 0)
        {
            trimmed = trimmed[..plusIdx];
        }

        return trimmed;
    }

    public static int CompareVersions(string left, string right)
    {
        var lNorm = NormalizeVersionString(left);
        var rNorm = NormalizeVersionString(right);

        var (lCore, lPre) = SplitPreRelease(lNorm);
        var (rCore, rPre) = SplitPreRelease(rNorm);

        var lParts = ParseNumericParts(lCore);
        var rParts = ParseNumericParts(rCore);
        int maxLen = Math.Max(lParts.Length, rParts.Length);

        for (int i = 0; i < maxLen; i++)
        {
            int lv = i < lParts.Length ? lParts[i] : 0;
            int rv = i < rParts.Length ? rParts[i] : 0;
            if (lv != rv)
            {
                return lv.CompareTo(rv);
            }
        }

        // Stable release > prerelease for identical numeric parts (1.1.0 > 1.1.0-beta)
        if (string.IsNullOrEmpty(lPre) && !string.IsNullOrEmpty(rPre)) return 1;
        if (!string.IsNullOrEmpty(lPre) && string.IsNullOrEmpty(rPre)) return -1;
        return string.Compare(lPre, rPre, StringComparison.OrdinalIgnoreCase);
    }

    private static (string Core, string Pre) SplitPreRelease(string v)
    {
        int dash = v.IndexOf('-');
        return dash < 0 ? (v, string.Empty) : (v[..dash], v[(dash + 1)..]);
    }

    private static int[] ParseNumericParts(string core)
    {
        var segments = core.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var nums = new int[segments.Length];
        for (int i = 0; i < segments.Length; i++)
        {
            _ = int.TryParse(segments[i], out nums[i]);
        }
        return nums;
    }

    private static string? ExtractSha256Token(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var token in text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length == 64 && token.All(Uri.IsHexDigit))
            {
                return token;
            }
        }
        return null;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }

    private static HttpClient CreateDefaultHttpClient() => new()
    {
        Timeout = TimeSpan.FromMinutes(3)
    };
}
