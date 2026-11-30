# Recovery and Removal Boundaries

## Current safe state

- .NET SDK 10.0.403 and PotPlayer 26.10.21.0 x64 were installed through WinGet for this project.
- PotPlayer's original skin files, NVIDIA settings, display settings, audio settings, browser settings, and file associations were not modified by project code.
- Pre-first-launch registry exports are preserved under the ignored artifact backup directory.
- The attempted project skin copy into Program Files was denied; no installed skin file was created or replaced.
- PotPlayer created ordinary per-user playlist state while opening synthetic test media. Those third-party settings are not project-owned and must not be deleted broadly.
- PotPlayer Studio owns `%LOCALAPPDATA%\PotPlayerStudio\session.json`, an atomic schema-versioned last-session record. Removing it resets only workbench recovery; it does not remove media or PotPlayer state.

## Ownership rule

Only paths and settings explicitly listed in `manifests/ownership.json` may be removed by project cleanup. User media, supplied research originals, unrelated applications, global PATH entries, and machine-wide settings are never owned by the project.

## Current removal

Removal of the project repository still requires a direct user request. Shared third-party packages must be removed only through WinGet or the vendor uninstaller, after checking that no other work depends on them. Do not delete PotPlayer's per-user folders as project cleanup.

