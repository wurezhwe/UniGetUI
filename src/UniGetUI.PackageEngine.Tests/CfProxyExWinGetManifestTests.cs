#if WINDOWS
using System.Text;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.WingetManager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Tests;

[Collection(WinGetManagerTestCollection.Name)]
public sealed class CfProxyExWinGetManifestTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        AppContext.BaseDirectory,
        nameof(CfProxyExWinGetManifestTests),
        Guid.NewGuid().ToString("N")
    );

    public CfProxyExWinGetManifestTests()
    {
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();
        Settings.Set(Settings.K.EnableCfProxyEx, false);
    }

    public void Dispose()
    {
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        if (Directory.Exists(_testRoot))
            Directory.Delete(_testRoot, recursive: true);
    }

    private static IPackage MakePackage(string version, string? newVersion = null)
    {
        WinGet manager = new();
        return newVersion is null
            ? new Package("Test App", "Publisher.TestApp", version, manager.DefaultSource, manager)
            : new Package(
                "Test App",
                "Publisher.TestApp",
                version,
                newVersion,
                manager.DefaultSource,
                manager
            );
    }

    [Theory]
    [InlineData("7zip.7zip", "26.06", "manifests/7/7zip/7zip/26.06")]
    [InlineData("Git.Git", "2.51.0", "manifests/g/Git/Git/2.51.0")]
    [InlineData(
        "Microsoft.VCRedist.2015+.x64",
        "14.44.35211.0",
        "manifests/m/Microsoft/VCRedist/2015%2B/x64/14.44.35211.0"
    )]
    public void BuildsTheCommunityRepositoryManifestPath(string id, string version, string expected)
    {
        Assert.Equal(
            expected,
            CfProxyExWinGetManifest.BuildManifestDirectoryPath(id, version)
        );
    }

    [Theory]
    [InlineData("single-segment", "1.0")]
    [InlineData("../Publisher.App", "1.0")]
    [InlineData("Publisher.App", "../1.0")]
    [InlineData("Publisher.App", "Unknown")]
    [InlineData("Publisher.App", "1.0…")]
    public void UnsafeOrEllipsizedManifestCoordinatesAreRejected(string id, string version)
    {
        Assert.Null(CfProxyExWinGetManifest.BuildManifestDirectoryPath(id, version));
    }

    [Fact]
    public void ChoosesTheTargetVersionForInstallAndUpdate()
    {
        IPackage installed = MakePackage("1.0.0", "2.0.0");
        InstallOptions options = new();

        Assert.Equal(
            "1.0.0",
            CfProxyExWinGetManifest.GetTargetVersion(
                installed,
                options,
                OperationType.Install
            )
        );
        Assert.Equal(
            "2.0.0",
            CfProxyExWinGetManifest.GetTargetVersion(installed, options, OperationType.Update)
        );

        options.Version = "1.5.0";
        Assert.Equal(
            "1.5.0",
            CfProxyExWinGetManifest.GetTargetVersion(
                installed,
                options,
                OperationType.Install
            )
        );
        Assert.Equal(
            "1.5.0",
            CfProxyExWinGetManifest.GetTargetVersion(installed, options, OperationType.Update)
        );
    }

    [Fact]
    public void CustomWinGetSelectorsUseTheNormalFlowInsteadOfManifestRewriting()
    {
        InstallOptions options = new();
        Assert.False(
            CfProxyExWinGetManifest.HasCustomWinGetSelectors(options, OperationType.Install)
        );

        options.CustomParameters_Install = ["--ignore-security-hash", "--silent"];
        Assert.False(
            CfProxyExWinGetManifest.HasCustomWinGetSelectors(options, OperationType.Install)
        );

        options.CustomParameters_Install = ["--installer-type", "wix"];
        Assert.True(
            CfProxyExWinGetManifest.HasCustomWinGetSelectors(options, OperationType.Install)
        );

        options.CustomParameters_Install = [];
        options.CustomParameters_Update = ["--scope=user"];
        Assert.True(
            CfProxyExWinGetManifest.HasCustomWinGetSelectors(options, OperationType.Update)
        );
        Assert.False(
            CfProxyExWinGetManifest.HasCustomWinGetSelectors(options, OperationType.Install)
        );
    }

    [Fact]
    public void RewritesEveryInstallerUrlToATokenScopedLocalUrl()
    {
        using CfProxyExManifestFileServer server = new();
        string yaml =
            "Installers:\n"
            + "- Architecture: x64\n"
            + "  InstallerUrl: http://proxy.example/https://downloads.example/a.exe?x=1\n"
            + "  InstallerSha256: AAA\n"
            + "- InstallerUrl: 'https://downloads.example/b.bin'\n"
            + "  InstallerSha256: BBB\n";

        string rewritten = CfProxyExWinGetManifest.RewriteInstallerUrls(yaml, server);

        string[] urlLines = rewritten
            .Split('\n')
            .Where(line =>
                line.TrimStart() is var trimmed
                && (
                    trimmed.StartsWith("InstallerUrl:", StringComparison.Ordinal)
                    || trimmed.StartsWith("- InstallerUrl:", StringComparison.Ordinal)
                )
            )
            .ToArray();
        Assert.Equal(2, urlLines.Length);
        Assert.Equal(2, server.Count);
        Assert.DoesNotContain("proxy.example/https://downloads", rewritten);
        Assert.DoesNotContain("downloads.example", rewritten);
        Assert.Contains("InstallerSha256: AAA", rewritten);
        foreach (string line in urlLines)
        {
            string localUrl = line[(line.IndexOf(':') + 1)..].Trim();
            Assert.StartsWith(server.BaseUri.AbsoluteUri, localUrl);
            Assert.True(server.TryResolve(localUrl, out _, out Uri? original));
            Assert.NotNull(original);
        }
    }

    [Fact]
    public void RejectsNonHttpInstallerUrlsInsteadOfWritingAnInvalidManifest()
    {
        using CfProxyExManifestFileServer server = new();

        Assert.Throws<CfProxyExWinGetManifestUnsupportedException>(
            () =>
                CfProxyExWinGetManifest.RewriteInstallerUrls(
                    "Installers:\n- InstallerUrl: file:///C:/setup.exe\n",
                    server
                )
        );
    }

    [Fact]
    public void ReplacesOnlyTheSelectedInstallerHashEvenWhenItPrecedesTheUrl()
    {
        string[] lines =
        [
            "Installers:",
            "- Architecture: x64",
            "  InstallerSha256: AAAA",
            "  InstallerUrl: http://192.168.1.2:1234/cf-proxy-ex-download/token/1",
            "  InstallerType: exe",
            "- Architecture: arm64",
            "  InstallerSha256: BBBB",
            "  InstallerUrl: http://192.168.1.2:1234/cf-proxy-ex-download/token/2",
            "  InstallerType: exe",
        ];

        Assert.True(
            CfProxyExWinGetManifest.TryReplaceInstallerSha256(
                lines,
                "http://192.168.1.2:1234/cf-proxy-ex-download/token/1",
                "abc123"
            )
        );

        Assert.Equal("  InstallerSha256: ABC123", lines[2]);
        Assert.Equal("  InstallerSha256: BBBB", lines[6]);
    }

    [Fact]
    public void ReplacesTheHashOfAnInlineSequenceInstallerUrl()
    {
        string[] lines =
        [
            "Installers:",
            "- InstallerUrl: http://192.168.1.2:1234/cf-proxy-ex-download/token/1",
            "  InstallerSha256: AAAA",
            "- InstallerUrl: http://192.168.1.2:1234/cf-proxy-ex-download/token/2",
            "  InstallerSha256: BBBB",
        ];

        Assert.True(
            CfProxyExWinGetManifest.TryReplaceInstallerSha256(
                lines,
                "http://192.168.1.2:1234/cf-proxy-ex-download/token/1",
                "abc123"
            )
        );

        Assert.Equal("  InstallerSha256: ABC123", lines[2]);
        Assert.Equal("  InstallerSha256: BBBB", lines[4]);
        Assert.False(
            CfProxyExWinGetManifest.TryReplaceInstallerSha256(
                lines,
                "http://192.168.1.2:1234/cf-proxy-ex-download/token/missing",
                "abc123"
            )
        );
    }

    [Fact]
    public async Task CachedInstallerIsServedOnlyThroughItsRegisteredTokenUrl()
    {
        using CfProxyExManifestFileServer server = new();
        string localUrl = server.Register(new Uri("https://downloads.example/setup.bin"));
        Assert.True(server.TryResolve(localUrl, out string id, out _));
        string file = Path.GetTempFileName();
        try
        {
            byte[] payload = Encoding.UTF8.GetBytes("cached local installer bytes");
            await File.WriteAllBytesAsync(file, payload);
            server.CacheFile(id, file);
            using HttpClient client = new();

            byte[] received = await client.GetByteArrayAsync(localUrl);
            Assert.Equal(payload, received);

            using HttpResponseMessage missing = await client.GetAsync(
                $"{server.BaseUri}cf-proxy-ex-download/not-the-token/1"
            );
            Assert.Equal(System.Net.HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void SelectionArgumentsMatchTheRequestedScopeAndArchitecture()
    {
        IPackage package = MakePackage("1.0.0");
        InstallOptions options = new()
        {
            InstallationScope = "user",
            Architecture = "x64",
        };

        IReadOnlyList<string> arguments =
            WinGetPkgOperationHelper.GetCfProxyManifestSelectionArguments(
                package,
                options,
                OperationType.Install
            );

        Assert.Equal(["--scope", "user", "--architecture", "x64"], arguments);
    }
}
#endif
