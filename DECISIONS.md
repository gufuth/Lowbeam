# Lowbeam Decisions

## D-001 Keep PotPlayer as the playback engine

Date: 2026-11-05

Status: Superseded by D-008 (Lowbeam v2)

PotPlayer performs playback. The workbench and controller may coordinate supported actions, but the project will not embed the player through window reparenting, capture it into a browser player, inject code, or silently substitute a different playback engine.

## D-002 Provisional workbench stack

Date: 2026-11-05

Status: Accepted

Use C# with WPF on .NET 10 LTS and SQLite unless a later gate produces concrete contrary evidence. The project pins SDK 10.0.403. The controller is shared by the probe and workbench, and the WPF runtime slice builds and runs locally.

## D-003 Prove integration before interface polish

Date: 2026-11-05

Status: Accepted baseline

The first executable is a bounded, read-only discovery probe. Playback commands, queue synchronization, and a native skin follow only after published mechanisms and a pinned player build are inspected. A screen or remembered toggle is never accepted as evidence of working integration.

## D-004 Keep proprietary skin assets out of the repository

Date: 2026-11-05

Status: Superseded by D-008 (Lowbeam v2)

The installed PotPlayer skin may be used as a local compatibility reference and local-only transformation proof. Its source and generated derivative remain ignored. Production artwork must be independently created, and commercial use or redistribution requires the appropriate Kakao permission.

## D-005 Leave Windows default choice with the owner

Date: 2026-11-07

Status: Accepted

Register only Lowbeam-owned per-user Open with capabilities for formats that have passed representative playback admission. The application may inspect, repair and remove those exact entries, but it never writes the extension default or Windows `UserChoice`. The owner selects any default in Windows. Initial admission is deliberately limited to `.mp4`; every additional extension requires its own playback/activation evidence.

## D-006 Control owner-drawn PotPlayer windows by verified identity, not embedding

Date: 2026-11-07

Status: Superseded by D-008 (Lowbeam v2)

PotPlayer's owner-drawn viewer is enumerated by the desktop bridge but rejected by its owner validator even when both reported owner strings are identical. Lowbeam may therefore enumerate only the exact admitted private PID, require the `PotPlayer64` class and same executable/start identity, foreground-verify the target, and send a small whitelisted input set with bounded readback. Standard owned Preferences controls may be inventoried and operated by their real class/title/state. Reparenting, injection, global hooks, guessed command IDs and coordinate-based embedding remain prohibited.

## D-007 Keep native viewer identity inside supported skin primitives

Date: 2026-11-07

Status: Superseded by D-008 (Lowbeam v2)

Use the private PotPlayer skin engine for title, transport, timeline and popup identity. At the current 150% display scale, render versioned independent SVG artwork at 144 DPI and remap bitmap-source coordinates while retaining logical geometry. Supply `CustomPopupMenuDef`/`CustomPopupMenuAlt` materials so the real native menu carries Lowbeam identity. Do not replace menus or playback with fake WPF/browser overlays, reparenting, window capture or coordinate-positioned facsimiles.

## D-008 Switch playback engine to native libmpv (Lowbeam v2)

Date: 2026-11-30

Status: Accepted

Lowbeam v2 replaced PotPlayer with native `libmpv` (`libmpv-2.dll`) inside the `.NET 10` WPF shell across Watch, Pictures, and Sound modes. No proprietary PotPlayer binaries or skin assets are shipped in this repository. All core AI features run locally on demand with `0 MB` idle compute VRAM; optional Gemini transcription scripts (`GeminiApiKeyStore.cs`, `gemini_transcribe.py`) are unused unless a user supplies their own key.

D-001, D-006 and D-007 are superseded by this decision. D-004 still applies: no PotPlayer skin assets or derivatives are committed.

## D-009 Optional cloud GPU worker stays opt-in

Date: 2026-12-17

Status: Accepted

`CloudGpuService` and `colab/lowbeam_cloud_worker.ipynb` let a user send a job to their own Colab session through their own rclone remote. It is disabled by default (`CloudGpuSettings.Enabled = false`), and nothing leaves the machine until the user turns it on and configures the remote. Local CUDA workers remain the default path for every feature.

