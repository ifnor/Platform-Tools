# Architecture

## Executable boundaries

- `src/PlatformTools.Core` contains the shared protocol models, `.ptlink` codec, Cloudflare login/publishing, Access configuration, client proxy lifecycle, listener ownership and connection instructions. It has no Avalonia or other package dependencies. Existing `PlatformTools.App.Models` / `.Services` namespaces are retained to preserve callers during extraction.
- `src/PlatformTools.App` is the Avalonia desktop executable. Its controls, settings, service list and UI translation adapter remain here. `LocalizationService` forwards language selection to the shared `RuntimeText` messages.
- `src/PlatformTools.Cli` is a separate console executable named `platform-tools`. `CliOptions` validates command contracts, `CliEnvironment` selects writable data/executable paths, and `CliApplication` coordinates the shared runtime with console output. The entry point handles Ctrl+C, SIGTERM and SIGHUP and waits for asynchronous child cleanup. No desktop lifetime is initialized.
- Both executables honor `PLATFORMTOOLS_CLOUDFLARED` when explicitly set; CLI additionally searches PATH if no bundled binary exists. CLI data defaults to the current user's data directory, with `--data-dir` overriding it before shared services initialize.
- CLI imports use the same bounded parser; exports use exclusive creation and cannot overwrite existing files. Public web share profiles use the public URL scheme rather than the origin scheme. Normal logs remain redacted; private headless Access URLs are only printed with `--show-auth-url`.

The model/process service paths below are relative to `PlatformTools.Core`; desktop views, settings, list management and UI-specific services remain relative to `PlatformTools.App`.

- `Views/`: responsive Avalonia screens for home, publishing, connecting, and settings.
- `Models/ShareProfile.cs`: validated, credential-free `.ptlink` payload and URL-safe share-code encoding.
- `Services/CloudflaredService.cs`: account-less HTTP/HTTPS Quick Tunnel process lifecycle and URL parsing.
- `Services/NamedTunnelService.cs`: browser login, named-tunnel reuse/creation, DNS routing, local ingress configuration, and process lifecycle.
- `Services/CloudflareAccessService.cs`: Access application and email allow-policy creation using a short-lived in-memory API token.
- `Models/ServiceProtocols.cs`: protocol capabilities, origin/client defaults and TCP application presets, shared by editing, validation and client launch.
- `Services/ClientConnectionService.cs`: serialized client lifecycle, startup cancellation/timeout, unexpected-exit handling, retained cleanup failures and bounded redacted logs. It permits one active session and never silently replaces it.
- `Services/ClientProxyProcess.cs`: injectable process boundary for cloudflared arguments, output, readiness and shutdown.
- `Services/ListenerOwnership.cs`: passive ownership checks for a loopback listener (Windows IP Helper, Linux `/proc`, macOS `/usr/sbin/lsof`). No TCP health-check connection is made through the proxy. Failure to inspect is a startup error rather than an assumed success.
- `Controls/ConnectionDetails`: reusable connection fields, actual-port display, copy action and platform-specific guidance; command generation lives in `Services/ConnectionInstructions.cs`.
- `Services/OriginProbe.cs`: bounded source-side TCP reachability check, reused by the editor and published service cards. Results are separate from tunnel state.
- `Services/CloudflaredManager.cs`: platform asset selection, version discovery, and official binary updates.
- `Services/GitHubTransfer.cs`: shared origin-first GitHub transport with four public mirror fallbacks, bounded metadata/header/idle timeouts, cancellation, per-attempt temporary files and size/SHA256 verification. Authenticated requests use only the origin. Application updates retain their SHA256 manifest check; cloudflared downloads use a pinned release tag and its API digest before replacing the installed binary. Desktop controls receive channel status through `IProgress<string>`; they retain ownership of their operation lifecycle.
- `Services/AppSettingsService.cs`: atomic non-secret preferences and recent-history persistence.
- `Services/LocalizationService.cs`: runtime Chinese/English UI translation.

Every child process is started with an argument list rather than a shell command, preventing user input from becoming shell syntax. Long-running tunnel processes are terminated when the user stops a connection or closes the application.

Client states are Stopped, Starting, Ready, Stopping and Failed. Ready means the local proxy owns its listening socket; it does not assert an Access login or remote business-protocol handshake. Import and port edits are disabled while a client session is active. MainWindow waits for client and publisher cleanup before permitting closure. A proxy that fails to stop stays attached for a cleanup retry.

The optional v1 share field `ClientPreset` identifies a TCP application preset. SSH usernames and SMB share names remain local connection-page inputs; credentials are not added to the payload. Non-web origins require a host and explicit port, and reject user information, paths, query strings and fragments.
