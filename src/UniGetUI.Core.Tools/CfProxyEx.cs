using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
using UniGetUI.Core.SettingsEngine;

namespace UniGetUI.Core.Tools;

/// <summary>
/// A request could not be delivered through cf-proxy-ex because the proxy answered
/// with its password page instead of forwarding the request.
/// </summary>
public sealed class CfProxyExAuthenticationException : HttpRequestException
{
    public CfProxyExAuthenticationException()
        : base(
            "cf-proxy-ex returned its password page instead of the requested resource. "
                + "Check the cf-proxy-ex URL and password in Internet settings."
        )
    { }
}

/// <summary>
/// Helpers for cf-proxy-ex, a URL-prefix reverse proxy. A target URL is requested as
/// &lt;proxy-base&gt;/&lt;absolute-target-url&gt; and the proxy password is sent in a cookie.
/// This is not an HTTP forward proxy and must not be passed to tools that expect one.
/// </summary>
public static class CfProxyEx
{
    internal const string PasswordCookieName = "__PROXY_PWD__";
    internal const string PasswordPageCookieMarker = "__PROXY_PWD__";
    internal const string ForbiddenPageMarker = "You do not have access to view this webpage.";

    /// <summary>
    /// Parses a cf-proxy-ex site URL and normalizes its path so target URLs can be appended.
    /// </summary>
    public static bool TryNormalizeBaseUri(
        string? value,
        [NotNullWhen(true)] out Uri? baseUri
    )
    {
        baseUri = null;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out Uri? parsed))
            return false;

        if (!IsHttpUri(parsed) || parsed.UserInfo.Length > 0)
            return false;

        if (!string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
            return false;

        UriBuilder builder = new(parsed)
        {
            Path = parsed.AbsolutePath.TrimEnd('/') + "/",
            Query = string.Empty,
            Fragment = string.Empty,
        };
        baseUri = builder.Uri;
        return true;
    }

    public static Uri NormalizeBaseUri(string? value)
    {
        if (!TryNormalizeBaseUri(value, out Uri? baseUri))
        {
            throw new FormatException(
                "The cf-proxy-ex URL must be an absolute http:// or https:// site URL without "
                    + "credentials, a query string or a fragment."
            );
        }

        return baseUri;
    }

    /// <summary>
    /// Builds an HttpClientHandler that requests every http(s) URL through the given
    /// cf-proxy-ex site. Pass a null or empty password for a proxy without a password.
    /// </summary>
    public static HttpClientHandler CreateHttpClientHandler(string? proxyUrl, string? password)
    {
        return new CfProxyExHttpClientHandler(NormalizeBaseUri(proxyUrl), password);
    }

    /// <summary>
    /// Maps an absolute target URL to the URL-prefix form understood by cf-proxy-ex.
    /// Targets that are already in that form are returned unchanged so rewritten URLs
    /// received from the proxy are not prefixed twice.
    /// </summary>
    public static Uri GetProxiedUri(Uri proxyBaseUri, Uri targetUri)
    {
        ArgumentNullException.ThrowIfNull(proxyBaseUri);
        ArgumentNullException.ThrowIfNull(targetUri);

        if (!proxyBaseUri.IsAbsoluteUri || !IsHttpUri(proxyBaseUri))
        {
            throw new ArgumentException(
                "The cf-proxy-ex base URL must be an absolute http:// or https:// URL.",
                nameof(proxyBaseUri)
            );
        }

        proxyBaseUri = NormalizeBaseUri(proxyBaseUri.AbsoluteUri);

        if (!targetUri.IsAbsoluteUri || !IsHttpUri(targetUri))
        {
            throw new ArgumentException(
                "cf-proxy-ex can only request absolute http:// or https:// URLs.",
                nameof(targetUri)
            );
        }

        if (IsAlreadyProxied(proxyBaseUri, targetUri))
        {
            string embedded = targetUri.AbsolutePath[GetBasePath(proxyBaseUri).Length..];
            if (
                Uri.TryCreate(embedded, UriKind.Absolute, out Uri? proxiedTarget)
                && proxyBaseUri.Host.Equals(
                    proxiedTarget.Host,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                throw new InvalidOperationException(
                    "The cf-proxy-ex proxy cannot be used to request its own URL."
                );
            }

            return targetUri;
        }

        if (SameOrigin(proxyBaseUri, targetUri))
        {
            throw new InvalidOperationException(
                "The cf-proxy-ex proxy cannot be used to request its own URL."
            );
        }

        string target = targetUri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped);
        if (
            !Uri.TryCreate(proxyBaseUri.AbsoluteUri + target, UriKind.Absolute, out Uri? proxied)
            || !SameOrigin(proxyBaseUri, proxied)
        )
        {
            throw new ArgumentException("The target URL could not be mapped to cf-proxy-ex.");
        }

        return proxied;
    }

    public static bool IsAlreadyProxied(Uri proxyBaseUri, Uri targetUri)
    {
        if (!targetUri.IsAbsoluteUri || !SameOrigin(proxyBaseUri, targetUri))
            return false;

        string basePath = GetBasePath(proxyBaseUri);
        if (!targetUri.AbsolutePath.StartsWith(basePath, StringComparison.OrdinalIgnoreCase))
            return false;

        string remainder = targetUri.AbsolutePath[basePath.Length..];
        return remainder.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || remainder.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetBasePath(Uri proxyBaseUri) =>
        proxyBaseUri.AbsolutePath.EndsWith('/')
            ? proxyBaseUri.AbsolutePath
            : proxyBaseUri.AbsolutePath + "/";

    private static bool SameOrigin(Uri left, Uri right) =>
        left.Scheme.Equals(right.Scheme, StringComparison.OrdinalIgnoreCase)
        && left.Host.Equals(right.Host, StringComparison.OrdinalIgnoreCase)
        && left.Port == right.Port;

    private static bool IsHttpUri(Uri uri) =>
        uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
        || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Rewrites requests to the cf-proxy-ex URL-prefix form and carries its password cookie.
/// Inherits HttpClientHandler so automatic redirects, cookies and decompression continue
/// to use the runtime implementation and remain NativeAOT-safe.
/// </summary>
internal sealed class CfProxyExHttpClientHandler : HttpClientHandler
{
    private readonly Uri _proxyBaseUri;

    internal CfProxyExHttpClientHandler(Uri proxyBaseUri, string? password)
    {
        _proxyBaseUri = CfProxyEx.NormalizeBaseUri(proxyBaseUri.AbsoluteUri);
        UseProxy = false;
        AllowAutoRedirect = true;
        AutomaticDecompression = DecompressionMethods.All;
        UseCookies = true;
        CookieContainer = new CookieContainer();

        if (!string.IsNullOrEmpty(password))
        {
            Cookie cookie = new(
                CfProxyEx.PasswordCookieName,
                Uri.EscapeDataString(password),
                _proxyBaseUri.AbsolutePath
            )
            {
                Secure = _proxyBaseUri.Scheme.Equals(
                    Uri.UriSchemeHttps,
                    StringComparison.OrdinalIgnoreCase
                ),
            };
            CookieContainer.Add(_proxyBaseUri, cookie);
        }
    }

    internal Uri ProxyBaseUri => _proxyBaseUri;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        if (
            request.RequestUri is not { IsAbsoluteUri: true } target
            || (
                !target.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !target.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            )
        )
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        request.RequestUri = CfProxyEx.GetProxiedUri(_proxyBaseUri, target);
        HttpResponseMessage response = await base
            .SendAsync(request, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await RejectAuthenticationPageAsync(response, cancellationToken).ConfigureAwait(false);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static async Task RejectAuthenticationPageAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        if (
            !string.Equals(
                response.Content.Headers.ContentType?.MediaType,
                "text/html",
                StringComparison.OrdinalIgnoreCase
            )
        )
            return;

        HttpContent originalContent = response.Content;
        byte[] body = await originalContent
            .ReadAsByteArrayAsync(cancellationToken)
            .ConfigureAwait(false);
        if (IsAuthenticationPage(body))
            throw new CfProxyExAuthenticationException();

        // The body was buffered to inspect it, so put it back for the caller, preserving
        // the headers the server sent (Content-Type, Content-Encoding, Content-Length...).
        ByteArrayContent replacement = new(body);
        foreach (KeyValuePair<string, IEnumerable<string>> header in originalContent.Headers)
            replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
        response.Content = replacement;
        originalContent.Dispose();
    }

    private static bool IsAuthenticationPage(byte[] body)
    {
        string html = Encoding.UTF8.GetString(body);
        if (html.Contains(CfProxyEx.PasswordPageCookieMarker, StringComparison.Ordinal))
        {
            return html.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase)
                || html.Contains("setPassword", StringComparison.Ordinal);
        }

        return html.Contains("403 Forbidden", StringComparison.OrdinalIgnoreCase)
            && html.Contains(CfProxyEx.ForbiddenPageMarker, StringComparison.Ordinal);
    }
}
