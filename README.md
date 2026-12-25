# paperless-windows-agent

A small Windows program that makes selected local folders available to the
index-only paperless-ngx fork ([lauff/paperless-ngx](https://github.com/lauff/paperless-ngx)),
with a mode per folder. It runs in the background with an icon in the notification area and
opens one outbound WebSocket over HTTPS to paperless. No ports are opened on the PC.

- You choose per folder what Paperless may do, and the agent enforces it:

  | Mode | Paperless may |
  | --- | --- |
  | Read only (default) | read the files |
  | Upload only | also create new files |
  | Move and rename | also rename and move files, e.g. when you change a title or a storage path |
  | Move, rename and delete | also delete the file of a document that you delete in Paperless |

- The **content** of a file is never changed, and no file is ever replaced: if a name is
  taken, the new file is called `name (PPL-1).pdf`.
- When a file moves to another source, the old one goes to the Recycle Bin after the new one was
  checked. On drives without a Recycle Bin (e.g. network drives) it is deleted.
- The file of a deleted document goes to the Recycle Bin, too. For drives without one you can choose
  a **trash folder**, one for all shared folders. Paperless can restore files from both. Without a
  trash folder, files on such drives are deleted for good.
- Files are opened read-only and without blocking other programs.

**Status: beta, not yet ready for production.** The agent and the paperless-ngx fork are running
in a beta test; the [releases](https://github.com/lauff/paperless-windows-agent/releases) so far
are pre-releases and the installer is not code-signed. Remaining work: epic
[#18](https://github.com/lauff/paperless-windows-agent/issues/18).

## Features

- **Shared folders with a mode each**, enforced by the agent: see the table above and
  [Modes](https://github.com/lauff/paperless-ngx/blob/dev/_fork/WINDOWS_AGENT.md#4-modes-uploads-renaming-moving-and-deleting).
- **Delete and restore** through the Recycle Bin or a trash folder:
  [Deleting](https://github.com/lauff/paperless-ngx/blob/dev/_fork/WINDOWS_AGENT.md#deleting).
- **Pairing** with a link or a one-time code; the device token is stored encrypted for the
  Windows user: [Pair the PC](https://github.com/lauff/paperless-ngx/blob/dev/_fork/WINDOWS_AGENT.md#1-pair-the-pc).
- **Changes are reported right away**, and moved files are recognized. While the PC is off,
  Paperless keeps its index and continues later:
  [What happens when the PC is off](https://github.com/lauff/paperless-ngx/blob/dev/_fork/WINDOWS_AGENT.md#3-what-happens-when-the-pc-is-off).
- **OneDrive files that are only online are skipped**, so the agent never triggers downloads:
  [Choose and enable folders](https://github.com/lauff/paperless-ngx/blob/dev/_fork/WINDOWS_AGENT.md#2-choose-and-enable-folders).
- **Tray menu:** state and progress, pause and resume, start at logon, log folder, and a
  diagnostics export without the access token or documents.
- **Bandwidth limit**, by default 1024 KiB/s on metered connections: `bandwidth_limit_kbps` and
  `metered_bandwidth_limit_kbps` in `%LOCALAPPDATA%\PaperlessAgent\settings.json` (0 = unlimited).
- **Own certificate authority** for self-hosted servers: path of a PEM file in `custom_ca_file` in
  the same `settings.json`.
- **Installer** per user, without admin rights: [Install](#install). **Update check** once a day:
  [Updates](#updates).

## Screenshots

Rendered by CI (`PaperlessAgent.exe --screenshots <dir>`, artifact `ui-screenshots`) with
sample data; the German UI is shown.

| Tray menu | Pairing | Shared folders |
| --- | --- | --- |
| ![Tray menu](docs/screenshots/menu-Syncing.png) | ![Pairing dialog](docs/screenshots/dialog-pairing.png) | ![Shared folders](docs/screenshots/dialog-folders.png) |

## Documents

- Setup guide (pairing, folders, reverse proxy, troubleshooting):
  [WINDOWS_AGENT.md](https://github.com/lauff/paperless-ngx/blob/dev/_fork/WINDOWS_AGENT.md)
- Protocol (contract with the server):
  [WINDOWS_AGENT_PROTOCOL.md](https://github.com/lauff/paperless-ngx/blob/dev/_fork/WINDOWS_AGENT_PROTOCOL.md)
- Server side: [lauff/paperless-ngx#95](https://github.com/lauff/paperless-ngx/issues/95)
- Protocol conformance fixtures (shared with the server): [conformance/](conformance/)
- Architecture decisions: [docs/adr/](docs/adr/)
- Conventions for contributors and coding agents: [AGENTS.md](AGENTS.md)

## Layout

| Path                 | Content                                                                 |
| -------------------- | ----------------------------------------------------------------------- |
| `src/Agent.Core`     | Protocol, local index, hashing, request handlers. No UI, OS-neutral.    |
| `src/Agent.Host`     | Background engine (`Microsoft.Extensions.Hosting`), also runs headless. |
| `src/Agent.Tray`     | Notification area app (WinForms, Windows only), hosts the engine.       |
| `tests/Agent.Tests`  | xUnit unit and integration tests.                                       |
| `tests/Agent.MockServer` | Mock Paperless server for integration tests.                        |
| `installer`          | Per-user MSI (WiX v7), installer test, winget manifests, signing.       |
| `conformance/v1`     | Protocol conformance fixtures (JSON), replayed against the agent.       |

## Build

Requires the .NET 10 SDK.

```sh
dotnet build PaperlessAgent.sln
dotnet test PaperlessAgent.sln
dotnet format PaperlessAgent.sln --verify-no-changes
```

The tray project targets `net10.0-windows`; it builds on Linux/macOS
(`EnableWindowsTargeting`) but only runs on Windows.

### Tests against the real server

`tests/Agent.Tests/Live` runs the agent engine against the fork's server: pairing, handshake,
share reports, share states and revocation over the REST API, and the server's `windows_agent`
adapter (list, changes, download, stat, upload, move, delete) through `Live/adapter_probe.py`, which runs in
the server's Python environment. The tests are skipped unless a server is configured:

```sh
export PAPERLESS_AGENT_LIVE_URL=http://127.0.0.1:8000/   # loopback only for plain HTTP
export PAPERLESS_AGENT_LIVE_USER=admin                    # an admin account
export PAPERLESS_AGENT_LIVE_PASSWORD=…
export PAPERLESS_AGENT_LIVE_SERVER_SRC=~/paperless-ngx/src     # for the adapter tests (uv on PATH)
dotnet test tests/Agent.Tests --filter Category=Live
```

The server needs `PAPERLESS_SOURCES_AGENT_ALLOW_INSECURE=true` for plain WebSockets on
loopback. The [Live server](.github/workflows/live-server.yml) workflow starts the fork's
`dev` branch from source and runs these tests on every change and daily.

## Install

Download `PaperlessAgent-<version>-x64.msi` from the
[releases](https://github.com/lauff/paperless-windows-agent/releases) and run it. It installs
for the current user only (no admin rights) to `%LOCALAPPDATA%\Programs\Paperless Agent`,
adds a start menu entry and starts the agent at every logon; after the first install start it
from the start menu to pair it. Updates install over the old version.
Uninstall in *Settings → Apps*; settings, index and logs in `%LOCALAPPDATA%\PaperlessAgent`
stay unless you uninstall with `msiexec /x <msi> REMOVEDATA=1`.

Silent install: `msiexec /i PaperlessAgent-<version>-x64.msi /qn`.

## Updates

The agent checks GitHub Releases once a day, and right away when Paperless reports that it
needs a newer agent. A newer stable release is downloaded to `%LOCALAPPDATA%\PaperlessAgent\updates`,
checked against `SHA256SUMS.txt` and its Authenticode signature (valid chain, same publisher as
the installed agent), and installed silently once no download or upload is running. The agent
restarts and shows "updated to X". Tampered, unsigned or differently signed packages are
refused. Turn off *Updates automatisch installieren* in the tray menu to only be notified;
*Nach Updates suchen* checks immediately. Unsigned (development) builds only announce updates.

> **Current policy (owner decision, 2026-12-20): releases are not code-signed.** Without a
> signature the agent cannot verify a package, so auto-update only **announces** new versions
> (toast and the menu entry *Version X herunterladen…*); installing the new MSI is a manual
> step. Signing, and with it automatic installation, starts as soon as the secrets
> `SIGNING_CERT_PFX_BASE64` and `SIGNING_CERT_PASSWORD` are configured; no code change is needed.
`PAPERLESS_AGENT_NO_UPDATE=1` disables the updater.

## Releases

Push a tag `vX.Y.Z` (or `vX.Y.Z-rc.1` for a pre-release). The
[release workflow](.github/workflows/release.yml) runs the tests, publishes the app
self-contained (no .NET runtime needed), builds the MSI, signs program and installer when the
secrets `SIGNING_CERT_PFX_BASE64` (base64 PFX) and `SIGNING_CERT_PASSWORD` exist, and
publishes a GitHub Release with the MSI, `SHA256SUMS.txt` and the winget manifests
(`lauff.PaperlessAgent`). Without a certificate the MSI is named `…-unsigned.msi`.

The installer uses WiX v7 under its Open Source Maintenance Fee EULA (accepted in
`installer/Agent.Installer.wixproj`).

## License

GPL-3.0, like paperless-ngx. See [LICENSE](LICENSE).
