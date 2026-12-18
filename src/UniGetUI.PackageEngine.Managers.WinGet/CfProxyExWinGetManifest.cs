#if WINDOWS
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.WingetManager;

internal enum CfProxyExWinGetManifestStatus
{
    Prepared,
    Unsupported,
    Failed,
}

internal sealed record CfProxyExWinGetManifestResult(
    CfProxyExWinGetManifestStatus Status,
    CfProxyExWinGetManifest? Manifest,
    string Message
);

/// <summary>
/// Resolves a WinGet community-repository manifest without downloading the installer
/// through WinGet. The manifest YAML is fetched through cf-proxy-ex, every InstallerUrl is
/// replaced with a local URL served by this object, and WinGet is then asked to install
/// from the rewritten local manifest. The local file server only serves the URLs registered
/// for that manifest; its downloads still go through the cf-proxy-ex handler with the auth
/// cookie. It is not an HTTP proxy and does not intercept other programs.
/// </summary>
internal sealed class CfProxyExWinGetManifest : IDisposable
{
    private const string WingetRepository = "microsoft/winget-pkgs";
    private const string WingetBranch = "master";
    private const int MaxManifestFileCount = 32;
    private const int MaxManifestFileBytes = 2 * 1024 * 1024;
    private const int MaxTreePageBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ListingCacheLifetime = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<
        string,
        (DateTimeOffset ExpiresAt, string[] Files)
    > ListingCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _directory;
    private readonly string _cacheDirectory;
    private readonly CfProxyExManifestFileServer _fileServer;
    private bool _disposed;

    private CfProxyExWinGetManifest(string directory, CfProxyExManifestFileServer fileServer)
    {
        _directory = directory;
        _cacheDirectory = directory + "-cache";
        _fileServer = fileServer;
    }

    internal string ManifestDirectory => _directory;

    internal static async Task<CfProxyExWinGetManifestResult> PrepareAsync(
        IPackage package,
        InstallOptions options,
        OperationType operation,
        Action<string>? log,
        CancellationToken cancellationToken
    )
    {
        if (
            operation is not (OperationType.Install or OperationType.Update)
            || !package.Source.Name.Equals("winget", StringComparison.OrdinalIgnoreCase)
            || package.Source.IsVirtualManager
        )
        {
            return new(
                CfProxyExWinGetManifestStatus.Unsupported,
                null,
                "The package is not from the WinGet community repository."
            );
        }

        if (HasCustomWinGetSelectors(options, operation))
        {
            return new(
                CfProxyExWinGetManifestStatus.Unsupported,
                null,
                "Custom WinGet selectors (for example --scope, --architecture, --version or --installer-type) are left to WinGet's normal flow."
            );
        }

        string? version = GetTargetVersion(package, options, operation);
        if (version is null)
        {
            return new(
                CfProxyExWinGetManifestStatus.Unsupported,
                null,
                "The package has no concrete version in the WinGet community repository path."
            );
        }

        string? manifestPath = BuildManifestDirectoryPath(package.Id, version);
        if (manifestPath is null)
        {
            return new(
                CfProxyExWinGetManifestStatus.Unsupported,
                null,
                "The package identifier or version cannot be mapped safely to a winget-pkgs manifest path."
            );
        }

        string listingKey = manifestPath;
        string[] fileNames;
        try
        {
            if (
                ListingCache.TryGetValue(listingKey, out var cached)
                && cached.ExpiresAt > DateTimeOffset.UtcNow
            )
            {
                fileNames = cached.Files;
            }
            else
            {
                fileNames = await GetManifestFileNamesAsync(manifestPath, cancellationToken)
                    .ConfigureAwait(false);
                if (fileNames.Length == 0)
                {
                    return new(
                        CfProxyExWinGetManifestStatus.Unsupported,
                        null,
                        "The WinGet community repository has no standard multi-file manifest for this package version."
                    );
                }

                ListingCache[listingKey] = (
                    DateTimeOffset.UtcNow + ListingCacheLifetime,
                    fileNames
                );
            }
        }
        catch (CfProxyExWinGetManifestUnsupportedException ex)
        {
            return new(CfProxyExWinGetManifestStatus.Unsupported, null, ex.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warn(
                $"Could not list the cf-proxy-ex WinGet manifest for {package.Id} {version}: {ex.Message}"
            );
            return new(
                CfProxyExWinGetManifestStatus.Failed,
                null,
                "The WinGet manifest could not be read through cf-proxy-ex: " + ex.Message
            );
        }

        string? directory = null;
        CfProxyExManifestFileServer? fileServer = null;
        try
        {
            directory = Path.Join(
                Path.GetTempPath(),
                "UniGetUI",
                "cf-proxy-ex",
                "winget-manifests",
                Guid.NewGuid().ToString("N")
            );
            Directory.CreateDirectory(directory);
            fileServer = new CfProxyExManifestFileServer();
            int rewrittenUrls = 0;
            foreach (string fileName in fileNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[] bytes = await DownloadManifestFileAsync(
                        manifestPath,
                        fileName,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                string yaml = Encoding.UTF8.GetString(bytes);
                string rewritten = RewriteInstallerUrls(yaml, fileServer);
                if (!ReferenceEquals(rewritten, yaml))
                    rewrittenUrls++;
                await File.WriteAllTextAsync(
                        Path.Join(directory, fileName),
                        rewritten,
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            if (rewrittenUrls == 0)
            {
                fileServer.Dispose();
                TryDeleteDirectory(directory);
                return new(
                    CfProxyExWinGetManifestStatus.Unsupported,
                    null,
                    "The WinGet manifest does not contain a standard InstallerUrl entry."
                );
            }

            log?.Invoke(
                $"Parsed WinGet manifest for {package.Id} {version}; rewrote {fileServer.Count} installer URL(s) to the local file endpoint."
            );
            return new(
                CfProxyExWinGetManifestStatus.Prepared,
                new CfProxyExWinGetManifest(directory, fileServer),
                ""
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            fileServer?.Dispose();
            if (directory is not null)
                TryDeleteDirectory(directory);
            throw;
        }
        catch (CfProxyExWinGetManifestUnsupportedException ex)
        {
            fileServer?.Dispose();
            if (directory is not null)
                TryDeleteDirectory(directory);
            return new(CfProxyExWinGetManifestStatus.Unsupported, null, ex.Message);
        }
        catch (Exception ex)
        {
            fileServer?.Dispose();
            if (directory is not null)
                TryDeleteDirectory(directory);
            Logger.Warn(
                $"Could not prepare the cf-proxy-ex WinGet manifest for {package.Id} {version}: {ex.Message}"
            );
            return new(
                CfProxyExWinGetManifestStatus.Failed,
                null,
                "The WinGet manifest or installer could not be downloaded through cf-proxy-ex: "
                    + (ex.InnerException is null ? ex.Message : ex.Message + " (" + ex.InnerException.Message + ")")
            );
        }
    }

    internal static string? GetTargetVersion(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        string version;
        if (operation is OperationType.Update)
        {
            version = options.Version.Length > 0 ? options.Version : package.NewVersionString;
        }
        else
        {
            version = options.Version.Length > 0 ? options.Version : package.VersionString;
        }

        version = version.Trim();
        if (
            version.Length == 0
            || version is "Unknown"
            || version.Contains('…')
            || version.Contains('/')
            || version.Contains('\\')
            || version.Split('.').Any(segment => segment is "" or "." or "..")
        )
            return null;
        return version;
    }

    internal static bool HasCustomWinGetSelectors(
        InstallOptions options,
        OperationType operation
    )
    {
        var custom = WinGetPkgOperationHelper.ReadCustomInstallSelectors(
            operation is OperationType.Update
                ? options.CustomParameters_Update
                : options.CustomParameters_Install
        );
        return custom.Unsupported.Count > 0
            || custom.Version is not null
            || custom.Scope is not null
            || custom.Architecture is not null;
    }

    internal static string? BuildManifestDirectoryPath(string packageId, string version)
    {
        packageId = packageId.Trim();
        version = version.Trim();
        if (
            packageId.Length == 0
            || packageId.Contains('…')
            || version.Length == 0
            || version is "Unknown"
            || version.Contains('…')
            || version.Contains('/')
            || version.Contains('\\')
            || version.Split('.').Any(segment => segment is "" or "." or "..")
        )
            return null;
        string[] parts = packageId.Split('.');
        if (
            parts.Length < 2
            || parts.Any(part =>
                part.Length == 0
                || part is "." or ".."
                || part.Any(character =>
                    char.IsControl(character)
                    || char.IsWhiteSpace(character)
                    || character is '/' or '\\' or '?' or '#' or '%' or ':'
                )
            )
        )
            return null;

        StringBuilder path = new("manifests/");
        path.Append(char.ToLowerInvariant(parts[0][0]));
        foreach (string part in parts)
        {
            path.Append('/');
            path.Append(Uri.EscapeDataString(part));
        }

        path.Append('/');
        path.Append(Uri.EscapeDataString(version));
        return path.ToString();
    }

    /// <summary>
    /// Replaces every InstallerUrl scalar in a YAML manifest with a registered local URL.
    /// The original cf-proxy-ex-rewritten URL is kept in the file server mapping.
    /// </summary>
    internal static string RewriteInstallerUrls(string yaml, CfProxyExManifestFileServer server)
    {
        string normalized = yaml.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        int count = 0;
        for (int index = 0; index < lines.Length; index++)
        {
            string line = lines[index];
            if (!TryGetInstallerUrlValueStart(line, out int valueStart))
                continue;
            string value = line[valueStart..].Trim();
            if (value.Length == 0)
                continue;
            char quote = value[0] is '"' or '\'' ? value[0] : '\0';
            if (quote != '\0')
            {
                if (value.Length < 2 || value[^1] != quote)
                    throw new CfProxyExWinGetManifestUnsupportedException(
                        "A manifest InstallerUrl has an unterminated quoted value."
                    );
                value = value[1..^1];
            }

            if (
                !Uri.TryCreate(value, UriKind.Absolute, out Uri? installerUri)
                || installerUri.Scheme is not ("http" or "https")
            )
                throw new CfProxyExWinGetManifestUnsupportedException(
                    "A manifest InstallerUrl is not an absolute HTTP(S) URL."
                );

            string localUrl = server.Register(installerUri);
            lines[index] = line[..valueStart] + " " + localUrl;
            count++;
        }

        if (count == 0)
            return yaml;
        return string.Join("\n", lines);
    }

    private static bool TryGetInstallerUrlValueStart(string line, out int valueStart)
    {
        int keyStart = line.Length - line.TrimStart().Length;
        // InstallerUrl is normally a mapping key inside a "- Architecture: ..." item,
        // but YAML also allows the key to be the first entry of the sequence item
        // ("- InstallerUrl: ..."). Accept both layouts.
        if (line.AsSpan(keyStart).StartsWith("- ", StringComparison.Ordinal))
        {
            keyStart += 2;
            while (keyStart < line.Length && line[keyStart] == ' ')
                keyStart++;
        }
        if (!line.AsSpan(keyStart).StartsWith("InstallerUrl:", StringComparison.Ordinal))
        {
            valueStart = 0;
            return false;
        }
        valueStart = keyStart + "InstallerUrl:".Length;
        return true;
    }

    private static async Task<string[]> GetManifestFileNamesAsync(
        string manifestPath,
        CancellationToken cancellationToken
    )
    {
        try
        {
            string[]? files = await GetManifestFileNamesFromHtmlAsync(
                    manifestPath,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (files is { Length: > 0 })
                return files;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Debug(
                $"WinGet manifest directory HTML could not be parsed; trying GitHub contents API: {ex.Message}"
            );
        }

        return await GetManifestFileNamesFromApiAsync(manifestPath, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<string[]?> GetManifestFileNamesFromHtmlAsync(
        string manifestPath,
        CancellationToken cancellationToken
    )
    {
        using HttpClient client = new(CoreTools.CreateInstallerDownloadHttpClientHandler())
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(CoreData.UserAgentString);
        string url = $"https://github.com/{WingetRepository}/tree/{WingetBranch}/{manifestPath}";
        byte[]? bytes = await DownloadBytesWithRetriesAsync(
                client,
                url,
                MaxTreePageBytes,
                maxAttempts: 6,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (bytes is null)
            return null;
        string html = Encoding.UTF8.GetString(bytes);

        string decoded = UnwrapCfProxyExHtml(html);
        const string embeddedMarker =
            "<script type=\"application/json\" data-target=\"react-app.embeddedData\">";
        int jsonStart = decoded.IndexOf(embeddedMarker, StringComparison.Ordinal);
        if (jsonStart < 0)
            return null;
        jsonStart += embeddedMarker.Length;
        int jsonEnd = decoded.IndexOf("</script>", jsonStart, StringComparison.Ordinal);
        if (jsonEnd < 0)
            return null;
        using JsonDocument document = JsonDocument.Parse(decoded[jsonStart..jsonEnd]);
        if (
            !document.RootElement.TryGetProperty("payload", out JsonElement payload)
            || !payload.TryGetProperty("codeViewTreeRoute", out JsonElement route)
            || !route.TryGetProperty("tree", out JsonElement tree)
            || !tree.TryGetProperty("items", out JsonElement items)
            || items.ValueKind != JsonValueKind.Array
        )
            return null;

        List<string> files = [];
        foreach (JsonElement item in items.EnumerateArray())
        {
            if (
                item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("name", out JsonElement nameElement)
                && nameElement.ValueKind == JsonValueKind.String
                && item.TryGetProperty("contentType", out JsonElement typeElement)
                && typeElement.ValueKind == JsonValueKind.String
                && typeElement.GetString() == "file"
            )
            {
                string? name = nameElement.GetString();
                if (
                    name is not null
                    && name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
                    && !name.Contains('/')
                    && !name.Contains('\\')
                )
                    files.Add(name);
            }
        }

        if (files.Count > MaxManifestFileCount)
            throw new CfProxyExWinGetManifestUnsupportedException(
                "The WinGet manifest directory contains too many YAML files."
            );
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files.ToArray();
    }

    private static string UnwrapCfProxyExHtml(string html)
    {
        // cf-proxy-ex injects its HTML conversion script by replacing the document with
        // a script that embeds the original response as comma-separated UTF-8 byte values.
        const string marker = "const originalBodyBase64Encoded = \"";
        int start = html.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return html;
        start += marker.Length;
        int end = html.IndexOf('"', start);
        if (end < 0)
            return html;
        string[] values = html[start..end].Split(',');
        byte[] bytes = GC.AllocateUninitializedArray<byte>(values.Length);
        for (int index = 0; index < values.Length; index++)
        {
            if (!byte.TryParse(values[index].Trim(), out bytes[index]))
                return html;
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private static async Task<string[]> GetManifestFileNamesFromApiAsync(
        string manifestPath,
        CancellationToken cancellationToken
    )
    {
        using HttpClient client = new(CoreTools.CreateInstallerDownloadHttpClientHandler())
        {
            Timeout = ApiTimeout,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(CoreData.UserAgentString);
        string apiUrl =
            $"https://api.github.com/repos/{WingetRepository}/contents/{manifestPath}?ref={WingetBranch}";
        HttpResponseMessage? response = null;
        try
        {
            // The cf-proxy-ex deployment can exit through different Cloudflare egress
            // addresses, some of which may have exhausted GitHub's unauthenticated API
            // quota. Retry a few times before giving up.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                using HttpRequestMessage request = new(HttpMethod.Get, apiUrl);
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.TryAddWithoutValidation(
                    "X-GitHub-Api-Version",
                    "2022-11-28"
                );
                response = await client
                    .SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (
                    response.StatusCode
                        is not (
                            HttpStatusCode.Forbidden
                            or HttpStatusCode.TooManyRequests
                            or HttpStatusCode.BadGateway
                            or HttpStatusCode.ServiceUnavailable
                        )
                    || attempt == 2
                )
                    break;
                response.Dispose();
                response = null;
                await Task.Delay(TimeSpan.FromMilliseconds(400 * (attempt + 1)), cancellationToken)
                    .ConfigureAwait(false);
            }

            if (response is null)
                throw new InvalidOperationException("GitHub contents API did not return a response.");
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new CfProxyExWinGetManifestUnsupportedException(
                        "The WinGet community repository has no manifest directory for this package version."
                    );
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException(
                        $"GitHub contents API returned HTTP {(int)response.StatusCode}."
                    );
                string json = await response.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);
                using JsonDocument document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                    throw new CfProxyExWinGetManifestUnsupportedException(
                        "The WinGet community repository did not return a manifest directory listing."
                    );

                List<string> files = [];
                foreach (JsonElement item in document.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    if (
                        !item.TryGetProperty("name", out JsonElement nameElement)
                        || nameElement.ValueKind != JsonValueKind.String
                        || !item.TryGetProperty("type", out JsonElement typeElement)
                        || typeElement.ValueKind != JsonValueKind.String
                        || typeElement.GetString() != "file"
                    )
                        continue;
                    string? name = nameElement.GetString();
                    if (
                        name is null
                        || !name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
                        || name.Contains('/')
                        || name.Contains('\\')
                    )
                        continue;
                    files.Add(name);
                }

                if (files.Count > MaxManifestFileCount)
                    throw new CfProxyExWinGetManifestUnsupportedException(
                        "The WinGet manifest directory contains too many YAML files."
                    );
                files.Sort(StringComparer.OrdinalIgnoreCase);
                return files.ToArray();
            }
        }
        finally
        {
            response?.Dispose();
        }
    }

    private static async Task<byte[]> DownloadManifestFileAsync(
        string manifestPath,
        string fileName,
        CancellationToken cancellationToken
    )
    {
        using HttpClient client = new(CoreTools.CreateInstallerDownloadHttpClientHandler())
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(CoreData.UserAgentString);
        string escapedPath = $"{manifestPath}/{Uri.EscapeDataString(fileName)}";
        string blobUrl =
            $"https://github.com/{WingetRepository}/blob/{WingetBranch}/{escapedPath}";
        byte[]? bytes = await DownloadBytesWithRetriesAsync(
                client,
                blobUrl,
                MaxTreePageBytes,
                maxAttempts: 6,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (bytes is not null)
        {
            byte[]? fromBlob = TryExtractManifestFromBlobHtml(
                Encoding.UTF8.GetString(bytes)
            );
            if (fromBlob is not null)
                return fromBlob;
        }

        string rawUrl =
            $"https://raw.githubusercontent.com/{WingetRepository}/{WingetBranch}/{manifestPath}/{Uri.EscapeDataString(fileName)}";
        bytes = await DownloadBytesWithRetriesAsync(
                client,
                rawUrl,
                MaxManifestFileBytes,
                maxAttempts: 10,
                cancellationToken
            )
            .ConfigureAwait(false);
        return bytes
            ?? throw new InvalidOperationException(
                $"Downloading manifest file {fileName} through cf-proxy-ex failed after retries."
            );
    }

    private static byte[]? TryExtractManifestFromBlobHtml(string html)
    {
        string decoded = UnwrapCfProxyExHtml(html);
        const string embeddedMarker =
            "<script type=\"application/json\" data-target=\"react-app.embeddedData\">";
        int jsonStart = decoded.IndexOf(embeddedMarker, StringComparison.Ordinal);
        if (jsonStart < 0)
            return null;
        jsonStart += embeddedMarker.Length;
        int jsonEnd = decoded.IndexOf("</script>", jsonStart, StringComparison.Ordinal);
        if (jsonEnd < 0)
            return null;
        using JsonDocument document = JsonDocument.Parse(decoded[jsonStart..jsonEnd]);
        if (
            !document.RootElement.TryGetProperty("payload", out JsonElement payload)
            || !payload.TryGetProperty(
                "codeViewBlobLayoutRoute.StyledBlob",
                out JsonElement styledBlob
            )
            || !styledBlob.TryGetProperty("rawLines", out JsonElement rawLines)
            || rawLines.ValueKind != JsonValueKind.Array
        )
            return null;

        StringBuilder text = new();
        foreach (JsonElement line in rawLines.EnumerateArray())
        {
            if (line.ValueKind != JsonValueKind.String)
                return null;
            text.Append(line.GetString());
            text.Append('\n');
        }
        if (text.Length == 0 || text.Length > MaxManifestFileBytes)
            return null;
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static async Task<byte[]?> DownloadBytesWithRetriesAsync(
        HttpClient client,
        string url,
        int maxBytes,
        int maxAttempts,
        CancellationToken cancellationToken
    )
    {
        Exception? lastFailure = null;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken
            );
            timeout.CancelAfter(ApiTimeout);
            try
            {
                using HttpRequestMessage request = new(HttpMethod.Get, url);
                using HttpResponseMessage response = await client
                    .SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        timeout.Token
                    )
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if (
                        response.StatusCode
                            is HttpStatusCode.BadGateway
                                or HttpStatusCode.ServiceUnavailable
                                or HttpStatusCode.TooManyRequests
                        && attempt < maxAttempts - 1
                    )
                    {
                        await Task.Delay(
                                TimeSpan.FromMilliseconds(250 * (attempt + 1)),
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                        continue;
                    }
                    return null;
                }

                if (response.Content.Headers.ContentLength > maxBytes)
                {
                    throw new CfProxyExWinGetManifestUnsupportedException(
                        "A WinGet manifest response is unexpectedly large."
                    );
                }
                byte[] bytes = await response.Content
                    .ReadAsByteArrayAsync(timeout.Token)
                    .ConfigureAwait(false);
                if (bytes.Length > maxBytes)
                {
                    throw new CfProxyExWinGetManifestUnsupportedException(
                        "A WinGet manifest response is unexpectedly large."
                    );
                }
                return bytes;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (CfProxyExAuthenticationException)
            {
                // A password page is a definitive answer; retrying it cannot help and would
                // hide the actionable authentication error behind a generic network failure.
                throw;
            }
            catch (Exception ex)
                when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                lastFailure = ex;
                if (attempt < maxAttempts - 1)
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), cancellationToken)
                        .ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException(
            "cf-proxy-ex closed the connection before the manifest response completed after "
                + maxAttempts
                + " attempts.",
            lastFailure
        );
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Asks WinGet which installer entry it would select from the rewritten manifest,
    /// downloads that selected installer through cf-proxy-ex, and replaces the entry's
    /// original SHA-256 with the hash of the bytes actually downloaded. This avoids the
    /// admin-only InstallerHashOverride policy while still not trusting the manifest hash.
    /// </summary>
    internal async Task PrepareSelectedInstallerAsync(
        string? executablePath,
        string executableCallArgs,
        IReadOnlyList<string> selectionArguments,
        Action<string>? log,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            throw new InvalidOperationException("The WinGet CLI executable path is not available.");
        string arguments =
            $"{executableCallArgs} show --manifest {CoreTools.EscapeCommandLineArgument(_directory)} "
            + "--accept-source-agreements --disable-interactivity --output-locale en-US "
            + string.Join(" ", selectionArguments);
        ProcessStartInfo startInfo = new()
        {
            FileName = executablePath,
            Arguments = arguments.Trim(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using Process process =
            Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start WinGet to select a manifest installer.");
        // Drain both pipes for the lifetime of the process. Cancellation is handled below by
        // killing the process, after which these readers complete.
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken
        );
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            try
            {
                await Task.WhenAll(stdoutTask, stderrTask)
                    .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
                when (ex is TimeoutException or OperationCanceledException or IOException)
            {
            }
            if (cancellationToken.IsCancellationRequested)
                throw;
            throw new InvalidOperationException("WinGet timed out while selecting the manifest installer.");
        }
        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                "WinGet could not read the rewritten manifest: "
                    + TailForMessage(stdout, stderr)
            );
        }

        string localUrl = ExtractLocalInstallerUrl(stdout);
        if (localUrl.Length == 0)
        {
            throw new CfProxyExWinGetManifestUnsupportedException(
                "WinGet did not select an applicable installer from the rewritten manifest: "
                    + TailForMessage(stdout, stderr)
            );
        }
        await PrepareInstallerFromLocalUrlAsync(localUrl, log, cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task PrepareInstallerFromLocalUrlAsync(
        string localUrl,
        Action<string>? log,
        CancellationToken cancellationToken
    )
    {
        if (!_fileServer.TryResolve(localUrl, out string installerId, out Uri? originalUrl))
            throw new CfProxyExWinGetManifestUnsupportedException(
                "WinGet did not report a UniGetUI local installer URL for this manifest."
            );

        log?.Invoke(
            $"Downloading the WinGet-selected installer for this manifest through cf-proxy-ex ({originalUrl!.Host})…"
        );
        Directory.CreateDirectory(_cacheDirectory);
        string installerFile = Path.Join(
            _cacheDirectory,
            $"selected-installer-{installerId}.bin"
        );
        string actualHash = await DownloadInstallerThroughCfProxyExAsync(
                originalUrl!,
                installerFile,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (!UpdateInstallerSha256(localUrl, actualHash))
            throw new InvalidOperationException(
                "The selected InstallerUrl could not be matched with its InstallerSha256 line."
            );
        _fileServer.CacheFile(installerId, installerFile);
        log?.Invoke(
            $"Downloaded the selected installer through cf-proxy-ex; replaced the original manifest hash with the downloaded file's actual SHA-256 ({actualHash})."
        );
    }

    private string ExtractLocalInstallerUrl(string stdout)
    {
        string prefix =
            _fileServer.BaseUri.AbsoluteUri + "cf-proxy-ex-download/";
        int start = stdout.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0)
            return "";
        int end = start + prefix.Length;
        while (end < stdout.Length)
        {
            char character = stdout[end];
            if (
                !(
                    char.IsAsciiLetterOrDigit(character)
                    || character is '/' or '-' or '_'
                )
            )
                break;
            end++;
        }
        return stdout[start..end].TrimEnd('/');
    }

    private static async Task<string> DownloadInstallerThroughCfProxyExAsync(
        Uri originalUrl,
        string destination,
        CancellationToken cancellationToken
    )
    {
        const int maxAttempts = 4;
        Exception? lastFailure = null;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await DownloadInstallerOnceAsync(
                        originalUrl,
                        destination,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (CfProxyExAuthenticationException)
            {
                // Wrong proxy password or an access page is definitive; do not retry and do
                // not turn it into a generic network error.
                throw;
            }
            catch (InvalidOperationException)
            {
                // A definite HTTP error response from the installer host is not transient.
                throw;
            }
            catch (Exception ex)
                when (ex
                    is HttpRequestException
                        or IOException
                        or SocketException
                        or TaskCanceledException
                        or InvalidDataException
                )
            {
                lastFailure = ex;
                TryDeleteFile(destination);
                if (attempt < maxAttempts - 1)
                {
                    await Task.Delay(
                            TimeSpan.FromMilliseconds(500 * (attempt + 1)),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
            }
        }

        throw new InvalidOperationException(
            "The selected installer download through cf-proxy-ex did not complete after "
                + maxAttempts
                + " attempts.",
            lastFailure
        );
    }

    private static async Task<string> DownloadInstallerOnceAsync(
        Uri originalUrl,
        string destination,
        CancellationToken cancellationToken
    )
    {
        using HttpClientHandler handler = CoreTools.CreateInstallerDownloadHttpClientHandler();
        handler.AutomaticDecompression = DecompressionMethods.None;
        using HttpClient client = new(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(CoreData.UserAgentString);
        using HttpRequestMessage request = new(HttpMethod.Get, originalUrl);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        using HttpResponseMessage response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"The selected installer URL returned HTTP {(int)response.StatusCode}."
            );

        await using Stream input = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        await using FileStream output = new(
            destination,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 64 * 1024,
            useAsync: true
        );
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        int read;
        while (
            (read = await input
                .ReadAsync(buffer.AsMemory(), cancellationToken)
                .ConfigureAwait(false)) > 0
        )
        {
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (output.Length == 0)
            throw new InvalidDataException("The selected installer download was empty.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private bool UpdateInstallerSha256(string localUrl, string actualHash)
    {
        foreach (string file in Directory.GetFiles(_directory, "*.yaml"))
        {
            string[] lines = File.ReadAllLines(file);
            if (!TryReplaceInstallerSha256(lines, localUrl, actualHash))
                continue;
            File.WriteAllText(
                file,
                string.Join("\n", lines) + "\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            );
            return true;
        }
        return false;
    }

    internal static bool TryReplaceInstallerSha256(
        string[] lines,
        string localUrl,
        string actualHash
    )
    {
        for (int index = 0; index < lines.Length; index++)
        {
            string trimmed = lines[index].TrimStart();
            if (
                !TryGetInstallerUrlValueStart(lines[index], out int valueStart)
                || !lines[index][valueStart..].Trim().EndsWith(localUrl, StringComparison.Ordinal)
            )
                continue;
            int itemIndent = lines[index].Length - trimmed.Length;
            int itemStart = index;
            if (!trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                for (int candidate = index - 1; candidate >= 0; candidate--)
                {
                    string candidateTrimmed = lines[candidate].TrimStart();
                    int candidateIndent = lines[candidate].Length - candidateTrimmed.Length;
                    if (
                        candidateIndent <= itemIndent
                        && candidateTrimmed.StartsWith("- ", StringComparison.Ordinal)
                    )
                    {
                        itemStart = candidate;
                        break;
                    }
                }
            }

            int itemEnd = lines.Length;
            for (int candidate = index + 1; candidate < lines.Length; candidate++)
            {
                string candidateTrimmed = lines[candidate].TrimStart();
                int candidateIndent = lines[candidate].Length - candidateTrimmed.Length;
                if (
                    candidateIndent <= itemIndent
                    && candidateTrimmed.StartsWith("- ", StringComparison.Ordinal)
                )
                {
                    itemEnd = candidate;
                    break;
                }
            }

            for (int hashIndex = itemStart; hashIndex < itemEnd; hashIndex++)
            {
                string candidate = lines[hashIndex].TrimStart();
                if (!candidate.StartsWith("InstallerSha256:", StringComparison.Ordinal))
                    continue;
                int indent = lines[hashIndex].Length - candidate.Length;
                lines[hashIndex] = lines[hashIndex][..indent]
                    + "InstallerSha256: "
                    + actualHash.ToUpperInvariant();
                return true;
            }
        }
        return false;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string TailForMessage(string stdout, string stderr)
    {
        string combined = string.Join(
            " ",
            (stdout + "\n" + stderr)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .TakeLast(4)
        );
        return combined.Length > 600 ? combined[^600..] : combined;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _fileServer.Dispose();
        TryDeleteDirectory(_directory);
        TryDeleteDirectory(_cacheDirectory);
    }
}

internal sealed class CfProxyExWinGetManifestUnsupportedException(string message) : Exception(message);

/// <summary>
/// A token-scoped local HTTP file relay for the rewritten WinGet manifest. WinGet is a
/// packaged app, so Windows blocks its connections to 127.0.0.1; the server therefore binds
/// a random port on the machine's routed IPv4 address only and advertises that address. The
/// unguessable token in every URL keeps other hosts from reading its mapped installers.
/// Unlike an HTTP proxy it accepts only GET/HEAD for the registered per-manifest URLs.
/// </summary>
internal sealed class CfProxyExManifestFileServer : IDisposable
{
    private const int MaxRequestHeaderBytes = 16 * 1024;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentDictionary<string, Uri> _targets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _cachedFiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();
    private readonly string _token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    private int _nextId;
    private bool _disposed;

    internal CfProxyExManifestFileServer()
    {
        IPAddress localAddress = GetRoutedLocalIPv4Address();
        // Bind only the address advertised to WinGet, not every interface on the machine.
        _listener = new TcpListener(localAddress, 0);
        _listener.Start();
        BaseUri = new Uri($"http://{localAddress}:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    private static IPAddress GetRoutedLocalIPv4Address()
    {
        try
        {
            using Socket probe = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(new IPEndPoint(IPAddress.Parse("1.1.1.1"), 53));
            if (
                probe.LocalEndPoint is IPEndPoint local
                && !IPAddress.IsLoopback(local.Address)
                && local.Address.AddressFamily == AddressFamily.InterNetwork
            )
                return local.Address;
        }
        catch (SocketException) { }

        foreach (NetworkInterface networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (
                networkInterface.OperationalStatus is not OperationalStatus.Up
                || networkInterface.NetworkInterfaceType is NetworkInterfaceType.Loopback
            )
                continue;
            foreach (
                UnicastIPAddressInformation address in networkInterface
                    .GetIPProperties()
                    .UnicastAddresses
            )
            {
                if (
                    address.Address.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(address.Address)
                )
                    return address.Address;
            }
        }

        throw new CfProxyExWinGetManifestUnsupportedException(
            "No non-loopback IPv4 address is available for WinGet's packaged downloader to reach the local manifest file server."
        );
    }

    internal Uri BaseUri { get; }
    internal int Count => _targets.Count;

    internal string Register(Uri originalUrl)
    {
        string id = Interlocked.Increment(ref _nextId).ToString(
            System.Globalization.CultureInfo.InvariantCulture
        );
        if (!_targets.TryAdd(id, originalUrl))
            throw new InvalidOperationException("Could not register a manifest installer URL.");
        return $"{BaseUri}cf-proxy-ex-download/{_token}/{id}";
    }

    internal bool TryResolve(string localUrl, out string id, out Uri? originalUrl)
    {
        string prefix = $"{BaseUri}cf-proxy-ex-download/{_token}/";
        id = "";
        originalUrl = null;
        if (!localUrl.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        id = localUrl[prefix.Length..];
        if (id.Length == 0 || id.Contains('/') || !_targets.TryGetValue(id, out originalUrl))
            return false;
        return true;
    }

    internal void CacheFile(string id, string path) => _cachedFiles[id] = path;

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
                when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                break;
            }

            client.NoDelay = true;
            _clients[client] = 0;
            _ = Task.Run(() => ServeClientAsync(client));
        }
    }

    private async Task ServeClientAsync(TcpClient client)
    {
        try
        {
            using (client)
            await using (NetworkStream stream = client.GetStream())
            using (
                StreamReader reader = new(
                    stream,
                    Encoding.ASCII,
                    detectEncodingFromByteOrderMarks: false,
                    bufferSize: 4096,
                    leaveOpen: true
                )
            )
            {
                string? requestLine = await reader
                    .ReadLineAsync(_stop.Token)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                    return;
                string[] parts = requestLine.Split(' ', 3);
                if (parts.Length < 3)
                    return;
                string method = parts[0];
                string target = parts[1];
                string? range = null;
                int headerBytes = requestLine.Length;
                while (
                    await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false) is { Length: > 0 }
                    header
                )
                {
                    headerBytes += header.Length;
                    if (headerBytes > MaxRequestHeaderBytes)
                        return;
                    int colon = header.IndexOf(':');
                    if (
                        colon > 0
                        && header[..colon].Trim().Equals("Range", StringComparison.OrdinalIgnoreCase)
                    )
                        range = header[(colon + 1)..].Trim();
                }

                if (method is not ("GET" or "HEAD") || !TryResolve(BaseUri + target.TrimStart('/'), out string id, out Uri? original))
                {
                    await WriteErrorAsync(stream, 404, "Not Found", "Unknown download.", _stop.Token)
                        .ConfigureAwait(false);
                    return;
                }

                if (_cachedFiles.TryGetValue(id, out string? cachedPath))
                    await ServeCachedFileAsync(stream, method, cachedPath, _stop.Token)
                        .ConfigureAwait(false);
                else
                    await RelayAsync(stream, method, original!, range, _stop.Token)
                        .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
            when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            _clients.TryRemove(client, out _);
        }
    }

    private static async Task RelayAsync(
        Stream output,
        string method,
        Uri original,
        string? range,
        CancellationToken cancellationToken
    )
    {
        try
        {
            using HttpClientHandler handler = CoreTools.CreateInstallerDownloadHttpClientHandler();
            handler.AutomaticDecompression = DecompressionMethods.None;
            using HttpClient client = new(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(CoreData.UserAgentString);
            using HttpRequestMessage request = new(new HttpMethod(method), original);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            if (!string.IsNullOrEmpty(range))
                request.Headers.TryAddWithoutValidation("Range", range);
            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            bool hasBody =
                method == "GET"
                && (int)response.StatusCode is not (204 or 304)
                && (int)response.StatusCode / 100 != 1;
            bool hasLength = response.Content.Headers.ContentLength is not null;
            bool useChunked = hasBody && !hasLength;
            StringBuilder head = new();
            head.Append(
                $"HTTP/1.1 {(int)response.StatusCode} {response.ReasonPhrase ?? "Response"}\r\n"
            );
            foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers)
            {
                if (IsHopByHop(header.Key))
                    continue;
                foreach (string value in header.Value)
                    head.Append($"{header.Key}: {value}\r\n");
            }
            foreach (
                KeyValuePair<string, IEnumerable<string>> header in response.Content.Headers
            )
            {
                if (IsHopByHop(header.Key))
                    continue;
                foreach (string value in header.Value)
                    head.Append($"{header.Key}: {value}\r\n");
            }
            if (useChunked)
                head.Append("Transfer-Encoding: chunked\r\n");
            head.Append("Connection: close\r\n\r\n");
            await output
                .WriteAsync(Encoding.Latin1.GetBytes(head.ToString()), cancellationToken)
                .ConfigureAwait(false);

            if (hasBody)
            {
                await using Stream body = await response.Content
                    .ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);
                byte[] buffer = new byte[64 * 1024];
                int read;
                while (
                    (read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false))
                    > 0
                )
                {
                    if (useChunked)
                    {
                        await output
                            .WriteAsync(
                                Encoding.ASCII.GetBytes($"{read:X}\r\n"),
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                        await output
                            .WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                            .ConfigureAwait(false);
                        await output
                            .WriteAsync(Encoding.ASCII.GetBytes("\r\n"), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await output
                            .WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                if (useChunked)
                    await output
                        .WriteAsync(Encoding.ASCII.GetBytes("0\r\n\r\n"), cancellationToken)
                        .ConfigureAwait(false);
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (CfProxyExAuthenticationException ex)
        {
            await WriteErrorAsync(output, 502, "Bad Gateway", ex.Message, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            await WriteErrorAsync(
                    output,
                    502,
                    "Bad Gateway",
                    "The installer download through cf-proxy-ex failed: " + ex.Message,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await WriteErrorAsync(output, 502, "Bad Gateway", ex.Message, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task ServeCachedFileAsync(
        Stream output,
        string method,
        string path,
        CancellationToken cancellationToken
    )
    {
        await using FileStream file = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            useAsync: true
        );
        string head =
            "HTTP/1.1 200 OK\r\n"
            + "Content-Type: application/octet-stream\r\n"
            + $"Content-Length: {file.Length}\r\n"
            + "Accept-Ranges: none\r\n"
            + "Connection: close\r\n\r\n";
        await output
            .WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken)
            .ConfigureAwait(false);
        if (method == "GET")
            await file.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool IsHopByHop(string name) =>
        name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Proxy-Authenticate", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
        || name.Equals("TE", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Trailer", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase);

    private static async Task WriteErrorAsync(
        Stream output,
        int statusCode,
        string reason,
        string message,
        CancellationToken cancellationToken
    )
    {
        byte[] body = Encoding.UTF8.GetBytes(message);
        string head =
            $"HTTP/1.1 {statusCode} {reason}\r\n"
            + "Content-Type: text/plain; charset=utf-8\r\n"
            + $"Content-Length: {body.Length}\r\n"
            + "Connection: close\r\n\r\n";
        await output
            .WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken)
            .ConfigureAwait(false);
        await output.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _stop.Cancel();
        _listener.Stop();
        foreach (TcpClient client in _clients.Keys)
        {
            try
            {
                client.Dispose();
            }
            catch (ObjectDisposedException) { }
        }
        try
        {
            _acceptLoop.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException) { }
        _stop.Dispose();
    }
}
#endif
