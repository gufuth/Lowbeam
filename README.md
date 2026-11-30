# Lowbeam

Lowbeam is an in-progress local-first Windows media workbench built around PotPlayer. The repository contains a shared fail-closed player controller, a console foundation probe, and an original native WPF workbench that presents live verified playback state, controls, session recovery, a persistent Lowbeam-owned Up Next queue, named playlists, private Recent history with verified resume positions, and a locally generated visual scene map. Internal project and executable identifiers retain the established `PotPlayerStudio` name until a separately verified migration is warranted.

The admitted target is a complete personal, local, non-commercial daily-driver on the owner's machine. Commercial redistribution, a public installer, and automatic updates are intentionally outside scope; repeatable setup, backup, rollback, diagnostics, and repair remain in scope.

Start with `AGENTS.md`, `STATUS.md`, and `docs/personal-roadmap.md`.

Build:

```powershell
dotnet build .\PotPlayerStudio.slnx
```

Run the workbench:

```powershell
.\src\PotPlayerStudio.App\bin\Debug\net10.0-windows\PotPlayerStudio.App.exe
```

Open a media file in a new controlled session (optionally with a local subtitle):

```powershell
.\src\PotPlayerStudio.App\bin\Debug\net10.0-windows\PotPlayerStudio.App.exe --open-media C:\media\example.mkv --subtitle C:\media\example.srt
```

Cold-resume the last workbench-owned session:

```powershell
.\src\PotPlayerStudio.App\bin\Debug\net10.0-windows\PotPlayerStudio.App.exe --resume-last
```

Add one or more files to Up Next without opening them immediately:

```powershell
.\src\PotPlayerStudio.App\bin\Debug\net10.0-windows\PotPlayerStudio.App.exe --queue-media C:\media\one.mkv --queue-media C:\media\two.mp4
```

Clear Up Next without deleting any media files:

```powershell
.\src\PotPlayerStudio.App\bin\Debug\net10.0-windows\PotPlayerStudio.App.exe --clear-queue
```

Export a pixel-accurate workbench preview without capturing the desktop:

```powershell
.\src\PotPlayerStudio.App\bin\Debug\net10.0-windows\PotPlayerStudio.App.exe --render-preview .\artifacts\workbench-preview.png
```

Export the deterministic Scenes surface with a local fixture (preview mode never controls playback):

```powershell
.\src\PotPlayerStudio.App\bin\Debug\net10.0-windows\PotPlayerStudio.App.exe --render-preview .\artifacts\scenes-preview.png --preview-scenes .\artifacts\foundation-60s.mp4
```

The workbench also supports drag-and-drop queueing, `Ctrl+O` to open media, `Ctrl+Shift+O` to add files, `Ctrl+Enter` to play the first queued item, and `Delete` to remove the selected queue, Recent entry, or bookmark. Scenes offers centered Overview, confidence-filtered Shots with explicit fallback, and durable Bookmarks with private thumbnails. Every chosen timestamp routes through the same verified seek controller as the main timeline. Removing or clearing an owned record never deletes the underlying media.

