# ADR 0001: Process model

- Status: accepted (2026-12-20, decided by the owner in the project discussion)
- Issue: [#2](https://github.com/lauff/paperless-windows-agent/issues/2)

## Context

The agent must run unobtrusively in the background, see the folders the user
works with (including mapped network drives and user profile folders) and must
not need admin rights for the default installation (epic #18). Two models were
considered:

| Aspect                        | Per-user engine, started at logon            | Windows service                                   |
| ----------------------------- | -------------------------------------------- | ------------------------------------------------- |
| Admin rights for install      | No (per-user MSI, `HKCU\…\Run`)              | Yes                                               |
| Sees mapped network drives    | Yes, exactly what the user sees              | No (drive mappings are per logon session)         |
| File access                   | User's own ACLs                              | Needs ACLs for the service account per folder     |
| DPAPI token scope             | Current user                                 | Machine or service account                        |
| Runs without logged-on user   | No                                           | Yes                                               |
| Tray communication            | In-process                                   | IPC (named pipe), second process                  |
| Attack surface                | Runs with the user's rights only             | Long-running privileged process                   |

## Decision

1. **The engine runs per user in the user's session**, started at logon via the
   `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` key (set by the installer and
   the tray autostart toggle). No admin rights, no service account.
2. **One process for v0.1/v1.0:** the tray app hosts the engine in-process
   (`Agent.Tray` → `Agent.Host`). Simpler install, update and diagnostics; the engine
   is isolated by catching and logging failures per component and restarting the
   connection loop, so a fault does not take down the tray.
3. **A Windows service stays possible later.** The engine is self-contained in
   `Agent.Host` and does not depend on any UI type:
   - `Agent.Host` already runs headless (`PaperlessAgent.Host.exe`) and is built on
     `Microsoft.Extensions.Hosting`; adding `UseWindowsService()` turns it into a service host.
   - The tray talks to the engine only through `IAgentStatus`/`IAgentControl`
     interfaces. Today they are in-process objects; for a service they would be
     backed by a named pipe without changing the tray UI.
   - Storage paths come from one `AgentPaths` abstraction (today
     `%LOCALAPPDATA%\PaperlessAgent`), and token protection from `ITokenProtector`
     (today DPAPI current user; a service would use machine scope with ACLs).

## Consequences

- The agent only serves files while the user is logged on. paperless treats the
  device as offline otherwise; index, OCR text, thumbnails and archive versions stay
  available on the server.
- A future service variant needs: an MSI feature that installs the service (admin),
  a per-folder ACL check in the folder management UI, a named-pipe implementation of
  `IAgentStatus`/`IAgentControl`, and machine-scope token protection.
