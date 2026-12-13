# Local and system service validation

## FTP update, 2026-10-07

- Current Release suite: **275 passed**, no skipped tests. Windows/Linux x64 actual rclone download and integrity validation passed.
- Real FTP clients on Windows and Ubuntu/WSL: directory listing, 8 MiB upload/download hash, download resume, read-only mutations denied, wrong password rejected, traversal and external links rejected. Linux CLI also passed port collision, a single passive port, SIGTERM exit and listener cleanup.
- FTPS failed the standard encrypted-data negotiation test (`PBSZ 0` returned 550); no FTPS endpoint/configuration is exposed. Only loopback FTP is supported, without CF publishing.
- GUI builds; native inspection was blocked by the Windows Rclone firewall permission prompt, which was left for the user. Complete GUI start/stop verification is pending.
- See [FTP details and reproduction scripts](FTP_SERVER.md). Custom P2P remote control remains unimplemented; no new distributable archive was built.

## SSH / RDP update, 2026-10-07

- Current Release suite: **255 passed**, no skipped tests. Shared provider handles inspection, plans, execution/elevation and post-operation verification for SSH/RDP.
- Windows OpenSSH installation manually confirmed by the user completed: installer exited, sshd registered as Stopped / Manual. No additional start/stop/uninstall was issued.
- RDP Windows read-only inspection and Ubuntu/WSL self-contained CLI inspection/install-plan checks passed. Actual RDP enabling, xrdp installation and interactive desktop login remain unverified. See [RDP details](RDP_SERVER.md) and [SSH details](SSH_SERVER.md).
- Windows GUI with isolated configuration: SSH/RDP selector, real status and action-button availability visually checked. No RDP settings were changed.
- FTP was added in the subsequent update above; custom P2P remote control remains unimplemented. No distributable archive was produced during the SSH/RDP update.

## HTTP/S rewrite

Current source, 2026-10-07 (service-only scope):

- Release suite: **229 passed**, no skipped tests. Removed tests of retired generated file pages/uploads; added static hosting, TLS, configuration migration and CLI serve coverage. This count is not directly comparable to the old feature suite below.
- HTTP: empty-root 204; user index.html served unchanged with text/html; CSS MIME; no attachment disposition or app-injected CSP; subdirectory trailing-slash redirects preserve the query; missing index returns an empty 404 without preventing startup; POST rejected.
- Files: literal percent/Unicode names, HEAD, Range and changed-file If-Range; hidden files, traversal, device names and Windows junctions excluded; linked document roots rejected.
- HTTPS: actual TLS handshake against a generated fixture certificate with fingerprint pinning in the test client. A normal untrusted client rejects it. Fixed the Windows Schannel ephemeral-PEM-key issue by reimporting into a disposable key container. Production does not bypass certificate validation or install certificates.
- Lifecycle: occupied-port startup fails; stop/cancel releases the listener; existing manager tests cover local/public transitions, config reload and cancellation. New CLI test starts a real listener and verifies cancellation releases it.
- Legacy preview config: test-page migrates to empty HTTP; files migrates to static HTTP with the directory preserved and uploads disabled.
- Windows GUI: launched the Release build with an isolated empty configuration; inspected the service-source menu and HTTPS form, including scrolling to certificate/private-key fields and the fixed save/cancel controls. Reused LocalServiceEditor and existing dialogs, rather than adding a separate page. No service was published during this UI check.
- The HTTP/S rewrite did not implement system services; subsequent SSH/RDP changes are recorded above. See todo.md for remaining work.

The current HTTP/S implementation has not yet been retested through public CF or on Linux/macOS. Earlier public file-sharing results below apply only to the retired local.3 implementation. No new distributable was built in this round.

## Historical validation: local.3 file-sharing prototype (retired)

Verified on Windows x64 on 2026-10-07 with local build `0.3.12-local.3` and official cloudflared 2026.9.1.

- Release test suite: 234 passed. Includes loopback startup/stop, read-only defaults, configuration persistence, folder navigation/search/pagination, literal percent-encoded filenames, range downloads and changed-file `If-Range` handling.
- Upload tests cover current-folder placement, Unicode filenames, page-token validation, duplicate rejection, streamed size limits, extra-file rejection, disconnected-upload cleanup, traversal/hidden/device filename rejection and symbolic link/junction exclusion.
- The file page was visually inspected in a narrow browser viewport. The browser automation file chooser did not respond, so browser-button upload interaction is not claimed as verified. Upload HTTP behavior was verified directly instead.
- A real CF Quick Tunnel served the current built-in file service. Synthetic 64 KiB and 2 MiB files uploaded with HTTP 201 and downloaded with matching SHA256. Range requests returned HTTP 206 with the expected bytes; duplicate uploads returned HTTP 409; public folder search passed.
- The first 2 MiB attempt exceeded the test client's 60-second timeout and left no partial file. A retry with a 180-second client timeout passed. This validates functionality, not a throughput guarantee. The existing local TUN configuration was not changed.
- The 2 MiB roundtrip SHA256 was `2BA70FBC47517AF4899DE485B30932C33B8A374A5EB1F35C4799F8F7F79D69E8`.
- The test origin and Quick Tunnel were stopped after validation. Only generated test files were shared; account credentials and real user files were not used.
- Windows x64 self-contained ZIP extraction hashes matched the publish output, the extracted GUI started and remained responsive, and the package excluded configuration, credentials and debug symbols.

Not verified in this round: own-domain Access policies, maximum-size uploads through different Cloudflare plans, Linux/macOS GUI behavior, and ARM64 packages. Uploads are opt-in, default to 50 MiB per file, and never replace existing files. Cloudflare may enforce a smaller request limit than the local setting.
