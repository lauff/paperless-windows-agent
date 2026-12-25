# Conventions

Rules for everyone working on this repository, humans and coding agents.

## Hard rules

1. **The mode of a folder is the limit.** The user selects it in the agent, and the agent checks
   it for every request, whatever the server asks for: Read Only, Upload Only (new files),
   Move-Rename, Move-Rename-Delete. New folders are Read Only. The **content** of an existing file is never changed
   in any mode. Files are read with `FileAccess.Read` and
   `FileShare.ReadWrite | FileShare.Delete` only, so the user's programs are never blocked.
2. **Nothing is ever replaced or lost.** There are exactly three places that write to a shared folder:
   - *Uploads* (`UploadHandler`): a temp file created with `FileMode.CreateNew`, then renamed
     without replacing an existing file (`name (PPL-1).pdf` on conflict). Temp files and folders
     an upload created are removed on any failure.
   - *Moving and removing* (`IFileOperations`): only a file that is still the one the server
     knows (ID, size, time), and only in one atomic step that refuses an existing target. Never
     `File.Move`, which silently copies across volumes.
   - *The trash folder on another volume* (`VerifiedCopy`), in both directions: copy to a temp file,
     read it back and compare, rename without replacing, and only then delete the old file.

   Removed files go to the Recycle Bin if the drive has one, and otherwise to the trash folder the
   user selected (`TrashFolder`, one per agent). A file is deleted for good only to complete a
   move, to take back an unchanged upload of this agent, to purge it from the trash folder, or
   because its document was deleted, its drive has no Recycle Bin and the user switched the trash
   folder off. The Recycle Bin is never emptied, and in the trash folder only files that the agent
   put there are touched.
3. **Path containment.** Every path from the server is resolved against the share root;
   `..`, alternate data streams, device names and reparse points that leave the share
   are refused (`outside_share`).
4. **Security.** Outbound connection only, TLS always validated (optional pinned CA,
   never "accept any certificate"), device token stored with DPAPI (current user).
   Logs never contain tokens or file contents.
5. **Protocol.** The protocol is defined in
   [WINDOWS_AGENT_PROTOCOL.md](https://github.com/lauff/paperless-ngx/blob/dev/_fork/WINDOWS_AGENT_PROTOCOL.md)
   in the server repository. Change it only together with the server
   (lauff/paperless-ngx); incompatible changes need a new protocol version.

## Language

- All development artifacts are in **English**: code, comments, docs, issues,
  commits, pull requests.
- The UI is **German**. Source strings are English in `.resx` files with a German
  translation (`*.de.resx`); never hard-code UI text.

## Code

- .NET 10, C# latest, nullable reference types, warnings as errors,
  `dotnet format` clean. Central package versions in `Directory.Packages.props`.
- `Agent.Core` stays OS-neutral and testable on Linux: Windows-only APIs sit behind
  interfaces or `OperatingSystem.IsWindows()` checks. Tests that need Windows use
  `[WindowsFact]`/`[WindowsTheory]` and skip elsewhere.
- Library code uses `ConfigureAwait(false)`; UI code does not.
- JSON via `System.Text.Json` source generation (trim/AOT friendly).
- Process model: see [docs/adr/0001-process-model.md](docs/adr/0001-process-model.md).

## Tests

- Every change comes with unit tests; protocol behavior is covered by integration
  tests against the in-repo mock server (`tests/Agent.MockServer`) until the real
  server exists.
- CI (GitHub Actions) runs on `windows-latest` (all tests) and `ubuntu-latest`
  (portable tests, format check).

## Documentation of features

**Every new feature is documented** (owner's rule, 2026-12-25), in the same PR as the code. A PR that
adds or changes a feature is not finished without:

1. **A description in the documentation:** what it does, how to use it, settings and limits. Setup and
   use together with Paperless go into
   [WINDOWS_AGENT.md](https://github.com/lauff/paperless-ngx/blob/dev/_fork/WINDOWS_AGENT.md) in the
   server repository (a separate PR there), everything else into `README.md` or a file in `docs/`.
2. **A short entry in the overview** in [README.md](README.md), section "Features": one line for users
   with a link to the description. If a feature is changed or removed, update its entry.

Bug fixes and internal changes need no entry.

## Workflow

- Every new requirement gets an issue first: before implementing anything that is not
  covered by an existing issue, open one that documents the requirement (problem,
  expected behavior, acceptance criteria, affected areas, open questions).
- When in doubt whether the owner asked for exactly this (scope, design or priority
  open), label the issue `needs-approval` and start only after the owner approved it
  (then remove the label). Explicitly requested requirements may start right away but
  still get their issue.
- One pull request per issue or small group of issues, with a detailed description
  and `Closes #…`. PRs target `main`.
- Code PRs are merged once CI is green; documentation-only PRs after a local check.
- Mark the issue you are working on with the label `in-progress` when you start it, so
  parallel work does not collide. Remove the label when its PR is merged or the work stops
  (blocked, handed over, abandoned); an issue that is only partly done keeps the label only
  while someone is still working on it.
