using System.Text.Json;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;

namespace UniGetUI.Core.Tools;

/// <summary>
/// Decides whether an installer download should use cf-proxy-ex. Manual mode uses it whenever
/// the master switch is enabled. Automatic mode checks the current public egress country and
/// uses direct downloads from mainland China, and cf-proxy-ex from other regions. If the
/// country cannot be determined, cf-proxy-ex is used so traffic is not silently bypassed.
/// </summary>
public static class CfProxyExRegionRouting
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FailureCacheLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(4);
    private static readonly Uri[] CountryEndpoints =
    [
        new("https://api.country.is/"),
        new("https://ipwho.is/"),
        new("https://api.ip.sb/geoip"),
    ];
    private static readonly string[] GitHubHostSuffixes =
    [
        "github.com",
        "githubusercontent.com",
        "githubassets.com",
        "github.io",
        "ghcr.io",
    ];

    private static readonly object CacheLock = new();
    private static string? _cachedCountryCode;
    private static DateTimeOffset _cacheExpiresAt = DateTimeOffset.MinValue;
    private static Task<string?>? _pendingDetection;

    /// <summary>Test seam; production code queries the public endpoints below.</summary>
    internal static Func<CancellationToken, Task<string?>>? CountryCodeProviderOverride { get; set; }

    internal static void ResetCacheForTests()
    {
        lock (CacheLock)
        {
            _cachedCountryCode = null;
            _cacheExpiresAt = DateTimeOffset.MinValue;
            _pendingDetection = null;
        }
    }

    /// <summary>
    /// Synchronous wrapper used by the handler factory. The first automatic check can wait
    /// up to the probe timeout; later calls use the cached result.
    /// </summary>
    public static bool ShouldUseProxy() =>
        ShouldUseProxyAsync(CancellationToken.None).GetAwaiter().GetResult();

    public static async Task<bool> ShouldUseProxyAsync(CancellationToken cancellationToken = default)
    {
        if (!Settings.Get(Settings.K.EnableCfProxyEx))
            return false;
        if (Settings.Get(Settings.K.DisableCfProxyExAutoRegion))
            return true;

        string? countryCode = await GetCountryCodeAsync(cancellationToken).ConfigureAwait(false);
        return countryCode is null || !IsMainlandChina(countryCode);
    }

    /// <summary>
    /// Decides for one concrete target URL. In automatic mode GitHub-hosted files always use
    /// cf-proxy-ex, because direct GitHub downloads are unreliable from mainland China.
    /// Other hosts follow the egress-country decision.
    /// </summary>
    public static async Task<bool> ShouldUseProxyForUriAsync(
        Uri targetUri,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(targetUri);
        if (!Settings.Get(Settings.K.EnableCfProxyEx))
            return false;
        if (Settings.Get(Settings.K.DisableCfProxyExAutoRegion))
            return true;
        if (IsGitHubHost(targetUri.Host))
            return true;
        return await ShouldUseProxyAsync(cancellationToken).ConfigureAwait(false);
    }

    public static bool ShouldUseProxyForUri(Uri targetUri) =>
        ShouldUseProxyForUriAsync(targetUri, CancellationToken.None).GetAwaiter().GetResult();

    public static bool IsGitHubHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;
        string normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        return GitHubHostSuffixes.Any(suffix =>
            normalized.Equals(suffix, StringComparison.Ordinal)
            || normalized.EndsWith("." + suffix, StringComparison.Ordinal)
        );
    }

    internal static bool IsMainlandChina(string? countryCode) =>
        string.Equals(countryCode?.Trim(), "CN", StringComparison.OrdinalIgnoreCase);

    internal static string? NormalizeCountryCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        string code = value.Trim().ToUpperInvariant();
        return code.Length == 2 && code.All(char.IsAsciiLetter) ? code : null;
    }

    private static async Task<string?> GetCountryCodeAsync(CancellationToken cancellationToken)
    {
        Task<string?> detection;
        lock (CacheLock)
        {
            if (DateTimeOffset.UtcNow < _cacheExpiresAt)
                return _cachedCountryCode;
            _pendingDetection ??= DetectCountryCodeAsync();
            detection = _pendingDetection;
        }

        string? countryCode;
        try
        {
            countryCode = NormalizeCountryCode(
                await detection.WaitAsync(cancellationToken).ConfigureAwait(false)
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Debug("Could not determine the current egress country: " + ex.Message);
            countryCode = null;
        }

        bool newlyResolved = false;
        lock (CacheLock)
        {
            if (ReferenceEquals(_pendingDetection, detection))
            {
                _cachedCountryCode = countryCode;
                _cacheExpiresAt =
                    DateTimeOffset.UtcNow
                    + (countryCode is null ? FailureCacheLifetime : CacheLifetime);
                _pendingDetection = null;
                newlyResolved = true;
            }
        }

        if (newlyResolved)
        {
            if (countryCode is null)
            {
                Logger.Warn(
                    "cf-proxy-ex automatic region routing could not determine the current egress country; using cf-proxy-ex."
                );
            }
            else
            {
                Logger.Info(
                    $"cf-proxy-ex automatic region routing detected egress country {countryCode}; "
                        + (
                            IsMainlandChina(countryCode)
                                ? "using direct downloads."
                                : "using cf-proxy-ex."
                        )
                );
            }
        }

        return countryCode;
    }

    private static async Task<string?> DetectCountryCodeAsync()
    {
        if (CountryCodeProviderOverride is { } provider)
        {
            try
            {
                return NormalizeCountryCode(
                    await provider(CancellationToken.None).ConfigureAwait(false)
                );
            }
            catch (Exception ex)
            {
                Logger.Debug("Region detection provider failed: " + ex.Message);
                return null;
            }
        }

        using CancellationTokenSource timeout = new(ProbeTimeout);
        List<Task<string?>> pending =
        [
            .. CountryEndpoints.Select(endpoint =>
                ProbeCountryCodeAsync(endpoint, timeout.Token)
            ),
        ];
        while (pending.Count > 0)
        {
            Task<string?> completed = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(completed);
            string? countryCode = null;
            try
            {
                countryCode = NormalizeCountryCode(await completed.ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                Logger.Debug("Region detection request failed: " + ex.Message);
            }
            if (countryCode is not null)
            {
                timeout.Cancel();
                return countryCode;
            }
        }
        return null;
    }

    private static async Task<string?> ProbeCountryCodeAsync(
        Uri endpoint,
        CancellationToken cancellationToken
    )
    {
        try
        {
            using HttpClient client = new(CoreTools.GenericHttpClientParameters)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(CoreData.UserAgentString);
            using HttpResponseMessage response = await client
                .GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            if (response.Content.Headers.ContentLength is > 64 * 1024)
                return null;
            string json = await response.Content
                .ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            if (json.Length > 64 * 1024)
                return null;

            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            if (
                document.RootElement.TryGetProperty("success", out JsonElement success)
                && success.ValueKind == JsonValueKind.False
            )
                return null;
            if (
                document.RootElement.TryGetProperty("country_code", out JsonElement countryCode)
                && countryCode.ValueKind == JsonValueKind.String
            )
                return NormalizeCountryCode(countryCode.GetString());
            if (
                document.RootElement.TryGetProperty("country", out JsonElement country)
                && country.ValueKind == JsonValueKind.String
            )
                return NormalizeCountryCode(country.GetString());
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Debug($"Region probe {endpoint.Host} failed: {ex.Message}");
            return null;
        }
    }
}
