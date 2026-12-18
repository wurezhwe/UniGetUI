using System.Net.Http;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;

namespace UniGetUI.Core.Tools.Tests;

public sealed class CfProxyExRegionRoutingTests : IDisposable
{
    private readonly string _testRoot;

    public CfProxyExRegionRoutingTests()
    {
        _testRoot = Path.Combine(
            Path.GetTempPath(),
            nameof(CfProxyExRegionRoutingTests),
            Guid.NewGuid().ToString("N")
        );
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();
        CfProxyExRegionRouting.CountryCodeProviderOverride = null;
        CfProxyExRegionRouting.ResetCacheForTests();
    }

    [Fact]
    public async Task DisabledMasterSwitchNeverUsesProxyOrDetectsRegion()
    {
        int calls = 0;
        Settings.Set(Settings.K.EnableCfProxyEx, false);
        Settings.Set(Settings.K.DisableCfProxyExAutoRegion, false);
        CfProxyExRegionRouting.CountryCodeProviderOverride = _ =>
        {
            calls++;
            return Task.FromResult<string?>("US");
        };

        Assert.False(await CfProxyExRegionRouting.ShouldUseProxyAsync());
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ManualModeUsesProxyWithoutDetectingRegion()
    {
        int calls = 0;
        Settings.Set(Settings.K.EnableCfProxyEx, true);
        Settings.Set(Settings.K.DisableCfProxyExAutoRegion, true);
        CfProxyExRegionRouting.CountryCodeProviderOverride = _ =>
        {
            calls++;
            return Task.FromResult<string?>("CN");
        };

        Assert.True(await CfProxyExRegionRouting.ShouldUseProxyAsync());
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("CN", false)]
    [InlineData("cn", false)]
    [InlineData("US", true)]
    [InlineData("HK", true)]
    [InlineData("", true)]
    public async Task AutomaticModeRoutesMainlandChinaDirectlyAndOtherRegionsThroughProxy(
        string countryCode,
        bool expectedProxy
    )
    {
        Settings.Set(Settings.K.EnableCfProxyEx, true);
        Settings.Set(Settings.K.DisableCfProxyExAutoRegion, false);
        CfProxyExRegionRouting.CountryCodeProviderOverride = _ =>
            Task.FromResult<string?>(countryCode);

        Assert.Equal(expectedProxy, await CfProxyExRegionRouting.ShouldUseProxyAsync());
    }

    [Fact]
    public async Task UnknownOrFailedRegionDetectionFallsBackToProxy()
    {
        Settings.Set(Settings.K.EnableCfProxyEx, true);
        Settings.Set(Settings.K.DisableCfProxyExAutoRegion, false);

        CfProxyExRegionRouting.CountryCodeProviderOverride = _ =>
            Task.FromResult<string?>(null);
        Assert.True(await CfProxyExRegionRouting.ShouldUseProxyAsync());

        CfProxyExRegionRouting.ResetCacheForTests();
        CfProxyExRegionRouting.CountryCodeProviderOverride = _ =>
            throw new HttpRequestException("network unavailable");
        Assert.True(await CfProxyExRegionRouting.ShouldUseProxyAsync());
    }

    [Fact]
    public async Task CachesDetectedRegionForRepeatedDecisions()
    {
        int calls = 0;
        Settings.Set(Settings.K.EnableCfProxyEx, true);
        Settings.Set(Settings.K.DisableCfProxyExAutoRegion, false);
        CfProxyExRegionRouting.CountryCodeProviderOverride = _ =>
        {
            calls++;
            return Task.FromResult<string?>("CN");
        };

        Assert.False(await CfProxyExRegionRouting.ShouldUseProxyAsync());
        Assert.False(await CfProxyExRegionRouting.ShouldUseProxyAsync());
        Assert.False(CfProxyExRegionRouting.ShouldUseProxy());
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("github.com", true)]
    [InlineData("api.github.com", true)]
    [InlineData("raw.githubusercontent.com", true)]
    [InlineData("objects.githubusercontent.com", true)]
    [InlineData("release-assets.githubusercontent.com", true)]
    [InlineData("downloads.example.com", false)]
    [InlineData("github.com.evil.example", false)]
    public void RecognizesGitHubInstallerHosts(string host, bool expected) =>
        Assert.Equal(expected, CfProxyExRegionRouting.IsGitHubHost(host));

    [Fact]
    public async Task MainlandAutoModeStillProxiesGitHubTargets()
    {
        Settings.Set(Settings.K.EnableCfProxyEx, true);
        Settings.Set(Settings.K.DisableCfProxyExAutoRegion, false);
        CfProxyExRegionRouting.CountryCodeProviderOverride = _ =>
            Task.FromResult<string?>("CN");

        Assert.True(
            await CfProxyExRegionRouting.ShouldUseProxyForUriAsync(
                new Uri("https://github.com/clash-verge-rev/clash-verge-rev/releases/download/v2.6.0/setup.exe")
            )
        );
        Assert.True(
            await CfProxyExRegionRouting.ShouldUseProxyForUriAsync(
                new Uri("https://objects.githubusercontent.com/github-production-release-asset/file.exe")
            )
        );
        Assert.False(
            await CfProxyExRegionRouting.ShouldUseProxyForUriAsync(
                new Uri("https://downloads.example.com/setup.exe")
            )
        );
    }

    [Fact]
    public async Task NonMainlandAutoModeProxiesEveryTargetHost()
    {
        Settings.Set(Settings.K.EnableCfProxyEx, true);
        Settings.Set(Settings.K.DisableCfProxyExAutoRegion, false);
        CfProxyExRegionRouting.CountryCodeProviderOverride = _ =>
            Task.FromResult<string?>("US");

        Assert.True(
            await CfProxyExRegionRouting.ShouldUseProxyForUriAsync(
                new Uri("https://downloads.example.com/setup.exe")
            )
        );
        Assert.True(
            await CfProxyExRegionRouting.ShouldUseProxyForUriAsync(
                new Uri("https://github.com/owner/repo/releases/download/v1/setup.exe")
            )
        );
    }

    [Fact]
    public void FactoryFollowsRegionDecisionAndForcedFactoryAlwaysUsesCfProxyEx()
    {
        Settings.Set(Settings.K.EnableCfProxyEx, true);
        Settings.Set(Settings.K.DisableCfProxyExAutoRegion, false);
        Settings.SetValue(Settings.K.CfProxyExURL, "http://proxy.example/");

        CfProxyExRegionRouting.CountryCodeProviderOverride = _ =>
            Task.FromResult<string?>("CN");
        using (HttpClientHandler direct = CoreTools.CreateInstallerDownloadHttpClientHandler())
            Assert.IsNotType<CfProxyExHttpClientHandler>(direct);

        CfProxyExRegionRouting.ResetCacheForTests();
        CfProxyExRegionRouting.CountryCodeProviderOverride = _ =>
            Task.FromResult<string?>("US");
        using (HttpClientHandler proxied = CoreTools.CreateInstallerDownloadHttpClientHandler())
            Assert.IsType<CfProxyExHttpClientHandler>(proxied);

        using HttpClientHandler forced = CoreTools.CreateCfProxyExHttpClientHandler();
        Assert.IsType<CfProxyExHttpClientHandler>(forced);
    }

    [Fact]
    public void TargetAwareFactoryUsesProxyForGitHubEvenOnMainland()
    {
        Settings.Set(Settings.K.EnableCfProxyEx, true);
        Settings.Set(Settings.K.DisableCfProxyExAutoRegion, false);
        Settings.SetValue(Settings.K.CfProxyExURL, "http://proxy.example/");
        CfProxyExRegionRouting.CountryCodeProviderOverride = _ =>
            Task.FromResult<string?>("CN");

        using (
            HttpClientHandler github = CoreTools.CreateInstallerDownloadHttpClientHandler(
                new Uri("https://github.com/owner/repo/releases/download/v1/setup.exe")
            )
        )
            Assert.IsType<CfProxyExHttpClientHandler>(github);

        using (
            HttpClientHandler other = CoreTools.CreateInstallerDownloadHttpClientHandler(
                new Uri("https://downloads.example.com/setup.exe")
            )
        )
            Assert.IsNotType<CfProxyExHttpClientHandler>(other);
    }

    [Fact]
    public async Task CancellationIsNotConvertedIntoARegionDecision()
    {
        Settings.Set(Settings.K.EnableCfProxyEx, true);
        Settings.Set(Settings.K.DisableCfProxyExAutoRegion, false);
        CfProxyExRegionRouting.CountryCodeProviderOverride = _ =>
            new TaskCompletionSource<string?>().Task;
        using CancellationTokenSource cts = new();
        cts.CancelAfter(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CfProxyExRegionRouting.ShouldUseProxyAsync(cts.Token)
        );
    }

    public void Dispose()
    {
        CfProxyExRegionRouting.CountryCodeProviderOverride = null;
        CfProxyExRegionRouting.ResetCacheForTests();
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        if (Directory.Exists(_testRoot))
            Directory.Delete(_testRoot, recursive: true);
    }
}
