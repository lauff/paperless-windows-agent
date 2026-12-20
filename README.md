# paperless-windows-agent

A small Windows program that makes selected local folders available to the
index-only paperless-ngx fork ([lauff/paperless-ngx](https://github.com/lauff/paperless-ngx)),
**read-only**. It runs in the background with an icon in the notification area and
opens one outbound WebSocket over HTTPS to paperless. No ports are opened on the PC.

- The agent **never** changes, moves, renames or deletes existing files.
- The only write: a document uploaded in paperless (app, scan) is created **once**
  as a new file in a shared folder where you allowed uploads, never overwriting
  anything. Which of these folders is used is decided by paperless' upload rules.
- Files are opened read-only and without blocking other programs.

Status: early development (milestone **v0.1 Preview**). See epic
[#18](https://github.com/lauff/paperless-windows-agent/issues/18).

## Screenshots

Rendered by CI (`PaperlessAgent.exe --screenshots <dir>`, artifact `ui-screenshots`) with
sample data; the German UI is shown.

| Tray menu | Pairing | Shared folders |
| --- | --- | --- |
| ![Tray menu](docs/screenshots/menu-Syncing.png) | ![Pairing dialog](docs/screenshots/dialog-pairing.png) | ![Shared folders](docs/screenshots/dialog-folders.png) |

## Documents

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

## License

GPL-3.0, like paperless-ngx. See [LICENSE](LICENSE).
