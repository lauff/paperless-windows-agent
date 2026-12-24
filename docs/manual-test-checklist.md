# Manual test checklist (tray app)

Run on Windows 10/11 with the published app (`PaperlessAgent-win-x64` artifact of the CI run)
and the mock server (`dotnet run --project tests/Agent.MockServer -- 8000`), or against a real
paperless once lauff/paperless-ngx#95 exists. CI also renders screenshots of every state
(`ui-screenshots` artifact, `PaperlessAgent.exe --screenshots <dir>`).

## Start and autostart
- [ ] First start without pairing: tray icon "Kopplung erforderlich", pairing dialog opens.
- [ ] Start with `--background` (as the Run key does): only the tray icon appears, no window.
- [ ] "Bei Anmeldung starten" toggles `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\PaperlessAgent`.
- [ ] Second start of the app: no second icon; the running instance opens the folder window.
- [ ] No admin prompt at any point.

## Pairing (#9)
- [ ] Paste `http://localhost:8000/#pair=XXXX-XXXX` from the mock server: URL and code fill in, "Koppeln" succeeds, toast "Mit paperless gekoppelt".
- [ ] Wrong code → "Der Code ist falsch oder abgelaufen."; six wrong codes → rate limit message.
- [ ] `http://` to a non-local host → "Nur https://-Adressen sind erlaubt."
- [ ] "Kopplung aufheben" asks for confirmation, deletes the token, icon shows "Kopplung erforderlich".

## Tray states (#8)
- [ ] Verbunden (green), Synchronisiert (blue, while hashing), Pausiert (grey with bars), Offline (amber, mock server stopped), Fehler (red, e.g. mock with `CloseOnHello = 4426`), Kopplung erforderlich (amber).
- [ ] Tooltip shows state and pending hashes; menu shows last contact, pending hashes, folders/files.
- [ ] Pause/Fortsetzen works and survives a restart.
- [ ] "Paperless öffnen" opens the server URL; "Protokollordner öffnen" opens `%LOCALAPPDATA%\PaperlessAgent\logs`.
- [ ] Icons are sharp at 100 %, 150 % and 200 % scaling, readable on dark and light taskbars.
- [ ] Sleep/resume and network off/on: the agent reconnects without user action.
- [ ] Offline for 30 minutes → one toast; no toast spam otherwise.

## Folders and modes (#10, #41, #44)
- [ ] Add a folder: appears with "Wartet auf Freigabe in Paperless" (mock: `DefaultShareState = pending`) or "Aktiviert".
- [ ] Adding a OneDrive folder shows the OneDrive warning; a network drive shows the network warning; a FAT/exFAT USB stick shows the "no stable file IDs" warning.
- [ ] Adding a folder inside an already shared folder is refused.
- [ ] Rename (F2 or "Umbenennen") keeps the share id; remove asks for confirmation and stops serving immediately.
- [ ] "Modus…" shows the four modes with explanations; the "Modus" column and the source in Paperless follow the selection. New folders are "Nur lesen".
- [ ] After an update from a version without modes, a folder that allowed uploads has the mode the source has in Paperless, at most "Nur Upload".
- [ ] "Verschieben und umbenennen": a new title renames the file, a new storage path moves it. A file that is open in Word is renamed after it was closed.
- [ ] A file that moves to another source is in the Recycle Bin and can be restored from there; on a network drive it is gone.
- [ ] "Verschieben, umbenennen und löschen" on a local drive: a deleted document's file is in the Recycle Bin; restoring the document brings it back, and Explorer no longer shows it in the bin.
- [ ] The same mode on a network drive offers a trash folder: "Ja" creates it, "Nein" deletes for good, "Abbrechen" keeps the old mode. "Papierkorb-Ordner…" and "Ausschalten" change it later; files in the former folder can still be restored.
- [ ] A local file that is too large for the Recycle Bin goes to the trash folder; without one it stays and Paperless shows why.
- [ ] With "Nur lesen" for all folders, no file in any shared folder is created, changed, moved or deleted by any change in Paperless (compare `dir /s /a` before and after).

## Installer (#13)
CI runs `installer/Test-Installer.ps1` (install, upgrade with a running agent, uninstall with
and without `REMOVEDATA=1`). On a clean Windows 11 VM additionally check:
- [ ] Double-click the MSI as a standard user: no UAC prompt; starting "Paperless Agent" from the start menu opens the pairing window.
- [ ] Start menu entry "Paperless Agent" starts the app; after logoff/logon the tray icon is back.
- [ ] Installing a newer MSI while the agent runs: the agent quits before the files are replaced (no "files in use" prompt); after starting it again settings and pairing are kept.
- [ ] Installing an older MSI over a newer one is refused.
- [ ] Uninstall in Settings → Apps: program, start menu entry and autostart are gone; `%LOCALAPPDATA%\PaperlessAgent` stays.
- [ ] `winget install --manifest <folder>` with the manifests from the release installs silently for the user.
- [ ] Signed release: the MSI and `PaperlessAgent.exe` show a valid signature (Properties → Digital signatures).

## Auto-update (#14)
Needs two signed releases (or a test repository with signed MSIs).
- [ ] Older signed version installed, newer release published: within two minutes of start the agent downloads, waits for running transfers, installs silently and restarts; toast "Paperless Agent wurde auf X aktualisiert".
- [ ] "Updates automatisch installieren" off: only the toast "Paperless Agent X ist verfügbar" and the menu entry "Version X herunterladen…".
- [ ] "Nach Updates suchen" on the newest version: toast "Paperless Agent X ist aktuell".
- [ ] Unsigned build: updates are announced, never installed.
