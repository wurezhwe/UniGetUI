# cf-proxy-ex installer downloads and WinGet manifest support

UniGetUI can download installers directly through a
[cf-proxy-ex](https://github.com/1234567Yang/cf-proxy-ex) deployment. cf-proxy-ex is a
**URL-prefix reverse proxy**, not an HTTP forward proxy: a target is requested as
`<proxy-site>/<absolute-target-url>`, and its password is sent in the `__PROXY_PWD__`
cookie. UniGetUI uses that form directly; it does not install a system proxy or intercept
other applications' HTTPS connections.

## Configure

1. Open **Settings → Internet and proxy settings** in the desktop app, or the **Internet**
   section in the terminal UI.
2. Under **cf-proxy-ex installer proxy**, enable **Use cf-proxy-ex for WinGet and installer
   downloads**.
3. Enter the proxy site's base URL, for example `https://your-proxy.example/`. Enter the site
   URL only: do not append a target URL, query string or fragment.
4. Enter the deployment's password if it uses one. In the terminal UI, use
   **Set cf-proxy-ex password…**.
5. **Automatically switch cf-proxy-ex by region** is enabled by default: from mainland China
   non-GitHub downloads go directly and GitHub downloads use cf-proxy-ex; other regions use
   cf-proxy-ex. Disable it to always use cf-proxy-ex whenever the master switch is on.

The password is stored in the operating system credential vault and is not included in
settings exports. The URL and enable switch are ordinary settings.

## Automatic region routing

When **Automatically switch cf-proxy-ex by region** is enabled (the default), UniGetUI checks
the current public egress country before an installer download or a WinGet manifest
install/update:

- Mainland China (`CN`): non-GitHub downloads go directly, without cf-proxy-ex.
  - **Exception:** GitHub-hosted files always use cf-proxy-ex from mainland China, because
    direct GitHub downloads are unreliable there. This covers `github.com`,
    `*.githubusercontent.com`, `*.githubassets.com`, `*.github.io` and `ghcr.io`.
  - For WinGet manifest installs/updates, the installer hosts are resolved first. Direct
    WinGet is used only when every resolved host is outside GitHub; GitHub or unknown hosts
    use cf-proxy-ex.
- Any other country or region: downloads go through cf-proxy-ex.
- If the country cannot be determined (for example all probes fail), cf-proxy-ex is used so
  traffic is not silently bypassed.

The check queries `api.country.is`, `ipwho.is` and `api.ip.sb/geoip` directly (through the
ordinary custom HTTP proxy setting, if one is configured), not through cf-proxy-ex. Results are
cached for five minutes; a failed detection is retried after 30 seconds. The decision applies
to the same direct installer downloads and WinGet manifest flows described above. Disabling
the option keeps the manual behavior: cf-proxy-ex is used whenever the master switch is on.

## Direct installer downloads

While enabled, the following are mapped to
`<proxy-site>/<absolute-target-url>` and sent with the URL-encoded password cookie:

- **Download installer** actions for packages that report an installer URL, in the desktop
  app, the terminal UI and the local API (`DownloadOperation`).
- The installer filename and size lookups that those downloads use
  (`CoreTools.GetFileName` and `CoreTools.GetFileSizeAsLong`).
- Web installer-feed indexes and their installer downloads (`FeedListing`, `FeedStaging`).
- The installer payload selected for a WinGet manifest install/update, as described below.

When **Download the full WinGet manifest** is enabled alongside cf-proxy-ex, UniGetUI uses
its own downloader for that action instead of `winget download`.

## WinGet manifest installs and updates

When cf-proxy-ex is enabled, a WinGet operation for the community `winget` source and the
system WinGet CLI uses this path instead of letting WinGet download from the original URL:

1. UniGetUI resolves the package's target version (the explicit install version or the
   update's new version) and locates its standard multi-file manifest under
   `manifests/<first-letter>/<publisher>/<package>/<version>/` in `microsoft/winget-pkgs`.
   It reads the GitHub directory page first (decoding cf-proxy-ex's HTML wrapper and GitHub's
   embedded page data); the GitHub contents API is only a fallback when the page cannot be
   parsed. Retries cover cf-proxy-ex's transient connection resets.
2. The YAML files are fetched through cf-proxy-ex. Each `InstallerUrl` is replaced with a
   token-scoped URL on a temporary local HTTP file server. WinGet is a packaged application,
   so Windows blocks it from using `127.0.0.1`; the server binds an ephemeral port on the
   machine's routed IPv4 address only and advertises that address. URLs contain a random
   128-bit token. The server only answers GET/HEAD for the installer entries registered by
   that manifest; it is not an HTTP proxy.
3. UniGetUI runs `winget show --manifest <rewritten-directory>` with the same scope and
   architecture arguments that the installation will use. This lets WinGet itself select
   the installer entry. UniGetUI then downloads that selected installer directly through
   cf-proxy-ex, with the password cookie, into a temporary cache file.
4. The original `InstallerSha256` of the selected entry is replaced by the SHA-256 of the
   bytes actually downloaded. This is what allows the manifest install to proceed without
   the administrator-only `InstallerHashOverride` policy. **The original publisher hash and
   installer signature are not verified on this path.** Download trust therefore relies on
   the TLS connection to the configured cf-proxy-ex site and on the proxy operator's
   integrity. The hash written into the manifest only describes the downloaded local bytes
   so that WinGet can transfer them from the local file server.
5. UniGetUI calls `winget install --manifest <directory>` or
   `winget update --manifest <directory>` with the usual WinGet selection, scope, silent/
   interactive, force, agreement and custom-argument options; installs also pass an
   explicit installation location. The temporary HTTP server serves the cached file for the
   selected entry to WinGet. The manifest directory, cache and server are removed when the
   operation finishes.

### Requirements and fallbacks

- The local-manifest policy must be enabled in WinGet. If it is not, enable it once as an
  administrator with `winget settings --enable LocalManifestFiles`. UniGetUI does not change
  that policy itself.
- A non-loopback IPv4 address must be available for WinGet's packaged downloader to reach
  the temporary local file server.
- Only the community `winget` source with the system WinGet CLI is parsed this way.
  `msstore` and other sources, the bundled Pinget CLI, unknown/ellipsized versions, missing
  manifests and unrecognised manifest shapes use WinGet's normal flow and log a message.
- Scope and architecture chosen in UniGetUI are passed to both `winget show` and the final
  install/update. If custom WinGet parameters contain selectors such as `--scope`,
  `--architecture`, `--version` or `--installer-type`, the package uses WinGet's normal flow.
- Only the selected package's own installer is fetched through cf-proxy-ex. Package
  dependencies and Windows features are still resolved by WinGet's normal path.
- WinGet rejects `--location` together with `update --manifest`. Updates on this path
  therefore keep the installed location; a custom update location is not applied. Fresh
  installs still honor a custom install location.
- If cf-proxy-ex returns its password page or an HTTP error while fetching the manifest or
  installer, the operation fails with a visible error. It does not silently fall back to a
  direct download on a network/auth failure.
- The existing WinGet normal flow remains responsible for uninstall, pinning, portable
  link cleanup and operations not covered above.

## Protocol and failure behaviour

- The base URL is normalized to end with `/`. Only absolute `http://` and `https://` targets
  are proxied. Query strings are preserved and fragments are not sent over HTTP.
- URLs already in `<proxy-site>/<target-url>` form are not prefixed again.
- The password is sent only to the proxy site in `__PROXY_PWD__=<URL-encoded password>`,
  scoped to the base path. Redirects keep the cookie and are followed through the proxy.
- A missing or invalid proxy URL fails the request with an explicit error instead of
  silently falling back to direct access.
- A cf-proxy-ex password page or 403 access page becomes a clear authentication error; it
  is never written as an installer.

## Security notes

The operator of a cf-proxy-ex site can see target URLs and unencrypted response content,
including short-lived signed query strings. Use a proxy deployment you trust.

Enabling cf-proxy-ex for WinGet intentionally replaces the original manifest hash check
with the actual-hash handoff described above and does not verify installer signatures.
Disable the setting if you need WinGet's original publisher-hash and signature behavior.
