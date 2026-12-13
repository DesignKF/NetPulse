using System.Net;
using System.Text;
using System.Xml.Linq;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Core.Services;

namespace NetPulse.Core.Tests;

public sealed class AppPathsAndPackagingTests : IDisposable
{
    private readonly string _tempDir;

    public AppPathsAndPackagingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"netpulse-pkg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Fact]
    public void AppPaths_Resolve_UsesLocalAppDataForInstalledMode()
    {
        var baseDir = Path.Combine(_tempDir, "ProgramFilesNetPulse");
        var localAppData = Path.Combine(_tempDir, "LocalAppData");
        Directory.CreateDirectory(baseDir);

        var paths = AppPaths.Resolve(baseDir, [], localAppData);

        Assert.Equal(AppInstallMode.Installed, paths.InstallMode);
        Assert.False(paths.IsPortable);
        Assert.Equal("Installed Edition", paths.ModeLabel);
        Assert.Equal(Path.Combine(localAppData, "NetPulse"), paths.DataDirectory);
        Assert.Equal(Path.Combine(localAppData, "NetPulse", "settings.json"), paths.SettingsFilePath);
        Assert.Equal(Path.Combine(localAppData, "NetPulse", "netpulse.db"), paths.DatabaseFilePath);
        Assert.Equal(Path.Combine(localAppData, "NetPulse", "Updates"), paths.UpdatesDirectory);
        Assert.False(paths.StartMinimizedArg);
        Assert.False(paths.RegisterAutoStartArg);
    }

    [Theory]
    [InlineData("NetPulse.portable")]
    [InlineData("portable.flag")]
    public void AppPaths_Resolve_DetectsPortableModeViaMarkerFile(string markerFileName)
    {
        var baseDir = Path.Combine(_tempDir, $"Portable_{markerFileName}");
        var localAppData = Path.Combine(_tempDir, "LocalAppData");
        Directory.CreateDirectory(baseDir);
        File.WriteAllText(Path.Combine(baseDir, markerFileName), string.Empty);

        var paths = AppPaths.Resolve(baseDir, [], localAppData);

        Assert.Equal(AppInstallMode.Portable, paths.InstallMode);
        Assert.True(paths.IsPortable);
        Assert.Equal("Portable Edition", paths.ModeLabel);
        Assert.Equal(Path.Combine(baseDir, "Data"), paths.DataDirectory);
        Assert.Equal(Path.Combine(baseDir, "Data", "settings.json"), paths.SettingsFilePath);
        Assert.Equal(Path.Combine(baseDir, "Data", "netpulse.db"), paths.DatabaseFilePath);
        Assert.Equal(Path.Combine(baseDir, "Data", "Updates"), paths.UpdatesDirectory);
    }

    [Fact]
    public void AppPaths_Resolve_ParsesPortableMinimizedAndAutostartFlags()
    {
        var baseDir = Path.Combine(_tempDir, "CliArgs");
        var localAppData = Path.Combine(_tempDir, "LocalAppData");
        Directory.CreateDirectory(baseDir);

        var paths = AppPaths.Resolve(
            baseDir,
            ["--PORTABLE", "--Minimized", "--register-autostart"],
            localAppData);

        Assert.True(paths.IsPortable);
        Assert.True(paths.StartMinimizedArg);
        Assert.True(paths.RegisterAutoStartArg);
        Assert.Equal(Path.Combine(baseDir, "Data"), paths.DataDirectory);
    }

    [Fact]
    public async Task GitHubUpdateService_SelectsInstallerOrStandaloneAssetBasedOnInstallMode()
    {
        const string releaseJson = """
            {
              "tag_name": "v1.3.0",
              "name": "NetPulse v1.3.0",
              "body": "Windows Installer + Portable Edition + NetLimiter features.",
              "html_url": "https://github.com/DesignKF/NetPulse/releases/tag/v1.3.0",
              "assets": [
                {
                  "name": "NetPulse-win-x64.exe",
                  "size": 75000000,
                  "browser_download_url": "https://example.invalid/NetPulse-win-x64.exe"
                },
                {
                  "name": "NetPulse-win-x64.exe.sha256",
                  "size": 84,
                  "browser_download_url": "https://example.invalid/NetPulse-win-x64.exe.sha256"
                },
                {
                  "name": "NetPulse-Setup-1.3.0-win-x64.exe",
                  "size": 78000000,
                  "browser_download_url": "https://example.invalid/NetPulse-Setup-1.3.0-win-x64.exe"
                },
                {
                  "name": "NetPulse-Setup-1.3.0-win-x64.exe.sha256",
                  "size": 98,
                  "browser_download_url": "https://example.invalid/NetPulse-Setup-1.3.0-win-x64.exe.sha256"
                }
              ]
            }
            """;

        var settings = new InMemorySettingsService();

        var installedClient = new HttpClient(new StaticResponseHandler(releaseJson));
        var installedUpdater = new GitHubUpdateService("1.2.0", settings, installedClient, _tempDir, preferInstaller: true);
        var installedResult = await installedUpdater.CheckForUpdatesAsync();

        Assert.True(installedResult.IsUpdateAvailable);
        Assert.Equal(UpdateAssetKind.InstallerExecutable, installedResult.AssetKind);
        Assert.Equal("NetPulse-Setup-1.3.0-win-x64.exe", installedResult.AssetFileName);
        Assert.Equal("https://example.invalid/NetPulse-Setup-1.3.0-win-x64.exe.sha256", installedResult.ChecksumDownloadUrl);

        var portableClient = new HttpClient(new StaticResponseHandler(releaseJson));
        var portableUpdater = new GitHubUpdateService("1.2.0", settings, portableClient, _tempDir, preferInstaller: false);
        var portableResult = await portableUpdater.CheckForUpdatesAsync();

        Assert.True(portableResult.IsUpdateAvailable);
        Assert.Equal(UpdateAssetKind.StandaloneExecutable, portableResult.AssetKind);
        Assert.Equal("NetPulse-win-x64.exe", portableResult.AssetFileName);
        Assert.Equal("https://example.invalid/NetPulse-win-x64.exe.sha256", portableResult.ChecksumDownloadUrl);
    }

    [Fact]
    public async Task GitHubUpdateService_InstalledMode_FallsBackToStandaloneWhenReleaseHasNoSetupAsset()
    {
        const string legacyReleaseJson = """
            {
              "tag_name": "v1.3.0",
              "name": "NetPulse v1.3.0",
              "html_url": "https://github.com/DesignKF/NetPulse/releases/tag/v1.3.0",
              "assets": [
                {
                  "name": "NetPulse-win-x64.exe",
                  "size": 75000000,
                  "browser_download_url": "https://example.invalid/NetPulse-win-x64.exe"
                }
              ]
            }
            """;

        var updater = new GitHubUpdateService(
            "1.2.0",
            new InMemorySettingsService(),
            new HttpClient(new StaticResponseHandler(legacyReleaseJson)),
            _tempDir,
            preferInstaller: true);

        var result = await updater.CheckForUpdatesAsync();

        Assert.True(result.IsUpdateAvailable);
        Assert.Equal(UpdateAssetKind.StandaloneExecutable, result.AssetKind);
        Assert.Equal("NetPulse-win-x64.exe", result.AssetFileName);
    }

    [Fact]
    public void UpdateScriptBuilder_BuildRunInstallerAndRestartScript_IncludesSilentFlagsAndRelaunch()
    {
        var elevatedScript = UpdateScriptBuilder.BuildRunInstallerAndRestartScript(
            currentPid: 4321,
            installerExePath: @"C:\Users\O'Brien\Updates\NetPulse-Setup-1.3.0-win-x64.exe",
            relaunchExePath: @"C:\Program Files\NetPulse\NetPulse.exe",
            runElevated: true);

        Assert.Contains("$targetPid = 4321", elevatedScript);
        Assert.Contains(@"C:\Users\O''Brien\Updates\NetPulse-Setup-1.3.0-win-x64.exe", elevatedScript);
        Assert.Contains("'/VERYSILENT'", elevatedScript);
        Assert.Contains("'/SUPPRESSMSGBOXES'", elevatedScript);
        Assert.Contains("'/NORESTART'", elevatedScript);
        Assert.Contains("'/CLOSEAPPLICATIONS'", elevatedScript);
        Assert.Contains("Start-Process -FilePath $relaunch -Verb RunAs", elevatedScript);

        var standardScript = UpdateScriptBuilder.BuildRunInstallerAndRestartScript(
            currentPid: 100,
            installerExePath: @"C:\Temp\setup.exe",
            relaunchExePath: @"C:\NetPulse\NetPulse.exe",
            runElevated: false);

        Assert.DoesNotContain("-Verb RunAs", standardScript);
        Assert.Contains("Start-Process -FilePath $relaunch", standardScript);
    }

    [Fact]
    public void StartupTaskXmlBuilder_IncludesMinimizedArgumentsAndEscapesXml()
    {
        var xml = StartupTaskXmlBuilder.BuildLogonTaskXml(
            @"C:\Program Files\NetPulse\NetPulse.exe",
            arguments: "--minimized --flag & test");

        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal("--minimized --flag & test", doc.Descendants(ns + "Arguments").Single().Value);
    }

    private sealed class InMemorySettingsService : ISettingsService
    {
        private UserSettings _settings = new();
        public UserSettings Load() => _settings;
        public void Save(UserSettings settings) => _settings = settings;
    }

    private sealed class StaticResponseHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(resp);
        }
    }
}
