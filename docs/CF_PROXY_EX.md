# cf-proxy-ex installer downloads

UniGetUI can route installers that it downloads itself through a
[cf-proxy-ex](https://github.com/1234567Yang/cf-proxy-ex) deployment. This is useful when a
GitHub release or another installer host is reachable through a cf-proxy-ex site but not
directly.

cf-proxy-ex is a **URL-prefix reverse proxy**, not an HTTP forward proxy. It serves a target
URL at `<proxy-site>/<absolute-target-url>` and authenticates clients with a cookie. UniGetUI
therefore implements it as a separate download proxy, not as an HTTP proxy URL.

## Configure

1. Open **Settings → Internet and proxy settings** in the desktop app, or the **Internet** section
   in the terminal UI.
2. Under **cf-proxy-ex installer proxy**, enable **Use cf-proxy-ex for installer downloads**.
3. Enter the proxy site's base URL, for example `https://your-proxy.example/`. Enter the site
   URL only: do not append a target URL, query string or fragment.
4. Enter the deployment's password if it uses one. In the terminal UI, use
   **Set cf-proxy-ex password…**. Leave the password empty for a deployment without
   authentication.

The password is stored in the operating system credential vault, separately from the ordinary
settings, and is not included when settings are exported. The URL and the enable switch are
ordinary settings and are exported with the rest of the configuration.

## What uses the proxy

While enabled, the following downloads are mapped to
`<proxy-site>/<absolute-target-url>`:

- **Download installer** actions for packages that report an installer URL, in the desktop app,
  the terminal UI and the local API (`DownloadOperation`).
- The installer filename and size lookups that those downloads use (`CoreTools.GetFileName` and
  `CoreTools.GetFileSizeAsLong`).
- Web installer-feed indexes and their installer downloads, so installing or updating a package
  from a web feed through the Windows installer-feed manager or the macOS package-feed manager
  also downloads through the proxy.

The final file goes through the normal installer verification steps: a published SHA-256 hash
and/or the platform's Authenticode signature checks still apply where the package provides
them.

If **Download the full WinGet manifest** is enabled while cf-proxy-ex is active, UniGetUI uses
its own installer downloader for that download instead of the `winget download` process. This
keeps the download inside the proxy-enabled path.

## What does not use the proxy

Package-manager commands are **not** changed by this setting. In particular, a normal
`winget install`, WinGet updates, and installs run by `pip`, `npm`, Chocolatey, Scoop, Cargo or
other CLIs still connect to their own sources. Those tools expect a standard HTTP proxy and
cannot use a URL-prefix reverse proxy. Continue to use **Connect the internet using a custom
proxy** for tools that support an HTTP proxy.

Package search results, package details and icons also keep using their existing HTTP paths;
this option only covers installer downloads and installer feeds. When a package can only be
installed by its CLI and that CLI cannot reach the source, use **Download installer** to fetch
the installer through cf-proxy-ex and run it afterwards.

## Protocol and failure behaviour

- The base URL is normalized to end with `/`. Only absolute `http://` and `https://` target URLs
  can be proxied.
- The target's path and query string are preserved in the prefix; a fragment is not sent over
  HTTP. A URL that is already in `<proxy-site>/<target-url>` form is not prefixed again, so
  links rewritten by cf-proxy-ex continue to work.
- The password is sent only to the proxy site in the cookie
  `__PROXY_PWD__=<URL-encoded password>`, scoped to the proxy base path. cf-proxy-ex removes
  its own cookies before forwarding the request.
- Redirects returned by cf-proxy-ex keep the password cookie and are followed through the
  proxy.
- Enabling cf-proxy-ex with a missing or invalid proxy URL fails the download with an explicit
  error instead of silently bypassing the proxy.
- If cf-proxy-ex answers with its password page or its 403 access page, the download fails
  with a message asking you to check the URL and password. It is never saved as an installer.

## Security notes

The operator of a cf-proxy-ex site can see the target URLs requested through it and the
unencrypted content of those responses. Installer URLs sometimes contain short-lived signed
query strings. Use a proxy deployment you trust, and prefer an HTTPS proxy site when your
deployment supports one.

The proxy password is not written to logs, the configuration directory or exported settings.
It is present in the request cookie to the configured proxy site and in process memory while a
download is active.
