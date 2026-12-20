# Notes for Claude

Read [AGENTS.md](AGENTS.md) before every change; its rules apply in full.

@AGENTS.md

Additional notes:

- The server side lives in the fork [lauff/paperless-ngx](https://github.com/lauff/paperless-ngx)
  (branch `dev`, protocol in `_fork/WINDOWS_AGENT_PROTOCOL.md`). PRs for this agent go
  only to `lauff/paperless-windows-agent`.
- Chat with the owner is in German; everything in the repository is English
  (except the German UI translation).
- Local development on Linux works for everything except the tray UI at runtime
  and Windows-only tests (DPAPI, NTFS file IDs); CI covers those on Windows.
