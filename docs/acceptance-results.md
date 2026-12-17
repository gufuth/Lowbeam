# Acceptance Results

> **Historical (v1, PotPlayer era).** These results predate the switch to `libmpv` (`DECISIONS.md` D-008). Current results: `STATUS.md` (94/94 acceptance checks).

## M0 Inventory and continuity

Date: 2026-11-05

- Repository and continuity files: pass.
- Original research preservation and SHA-256 manifest: pass.
- Windows, hardware, storage, audio, display, SDK, FFmpeg, and PotPlayer inventory: pass with HDR/audio-format details still pending.
- Ownership and recovery boundary: pass for current changes.

## M1 Foundation partial results

Date: 2026-11-05

- PotPlayer 26.10.21.0 x64 installation from verified package metadata: pass.
- Executable and companion DLL Authenticode validation to Kakao Corp.: pass.
- Exact process path, hash, window class, and bounded responsiveness: pass.
- .NET 10 foundation probe build: pass with zero warnings and zero errors.
- No-player state: pass (`notFound`).
- One-player identity state: pass (`ready`).
- Multiple-player safety state: pass (`ambiguous`; no target selected).
- Synthetic H.264/AAC fixture open and technical readback: pass for duration, stopped state, volume, mute, speed, dimensions, and FPS.
- Clean process launch with the intended 60-second fixture: pass; PID-targeted readback reported 59,989 ms duration, 640 x 360, 24 fps, running state, and advancing position.
- Forced clean launch (`/new`) through the shared controller: pass; exact returned PID/start time retained and requested filename plus technical state required before success.
- Subtitle launch route (`/sub=`) with a local SRT fixture: request delivered and media verified; subtitle activation remains unverified because no qualified subtitle-state readback is available.
- Full current-media path callback: fail; no callback payload on this build with the attempted bounded receivers.
- Play, pause, active position, 4,000 ms seek, volume setter/restore, mute setter/restore, and speed setter/restore: pass with immediate readback.
- Switching an already-running instance to a new path: not admitted; observed launcher behavior and retained queue state were inconsistent, while full-path readback remains unavailable.
- Shared core refactor: pass; the console probe and WPF app build against the same controller implementation.
- WPF shell build: pass with zero warnings and zero errors.
- WPF runtime smoke test: pass; one responsive `PotPlayer Studio` window opened while exactly one existing player remained running.
- Pixel render at 1280 x 800: pass for layout integrity and live stopped-state presentation; generated under ignored `artifacts/workbench-preview.png`.
- Workbench restart while player remained running: pass; the exact saved PID/start time and owned media title reconnected automatically without opening another player.
- Cold paused-session recovery: pass within the documented three-second keyframe tolerance; new verified process restored media near the saved position and returned paused state.
- Cold playing-session recovery: pass; new verified process resumed near the saved position and returned running state.
- Atomic per-user recovery state: pass at `%LOCALAPPDATA%\PotPlayerStudio\session.json`; schema/version, owned paths, PID/start time, position, play state, volume, mute, speed, and timestamp recorded.
- Local-only `.dsf` archive build: pass structurally; source and generated derivative remain ignored and non-redistributable.
- Native skin activation: pass in the admitted private runtime. The original proof appeared in PotPlayer's real Skins menu; the current `Lowbeam-Graphite.dsf` uses purpose-built video layout/assets rather than the stock video layout. Literal exact-PID captures now verify the density-correct title/transport/timeline, skin-defined popup and normal/fullscreen geometry. Installed Program Files assets remain unchanged.
- Studio-owned Up Next: pass for multi-file add, deterministic preview population, atomic persistence, fresh-process reload, clear, and an empty final test state. Player-owned queue readback remains unavailable, so the workbench does not claim PotPlayer queue synchronization.
- Populated queue pixel render: pass for three items, selection surfaces, count, clear/remove controls, and Play Next enabled state.
- Monitor work-area behavior: pass for a normal live launch and first maximize; no second maximize/restore cycle was needed to expose the full right and bottom controls.
- Semantic accent review: pass for one additional pale continuity color (`#E8C98E`) with a restricted time/resume/restored-position role; inactive and disabled states remain neutral.
- Contextual guidance: pass for live mouse and keyboard access to the first information controls, plain-language content, exposed automation names, and Escape dismissal.
- Compact workbench: pass at the 900 × 620 logical-pixel minimum after fixing the transport status/action collision; all primary controls remained inside the usable window.
- 150% DPI workbench: pass; the 1280 × 800 logical window rendered at 1920 × 1200 physical pixels without clipped rails, title controls or transport actions.
- Private runtime synchronization: pass for signed source verification, SHA-256 manifest, project-owned LocalAppData target, private skin-as-default, preserved reference skin, one-generation rollback, and read-only verification mode.
- Private runtime launch: pass; the workbench launched and verified the exact private executable/PID against the 12-second fixture.
- Queue-bound playback policy: pass; the private INI contains `OpenWithSameName=0` and the player remained on `foundation-12s.mp4` after end-of-media instead of advancing to neighboring fixtures.
- Pinned update policy: pass; the private INI contains `CheckAutoUpdate=0` and automatic download is disabled. The shared Roaming INI used to create the preset was removed and the pre-first-launch Mini64 registry snapshot was restored.
- Private restart persistence: pass; a clean second launch opened `foundation-8s.mp4` from the private executable while the custom skin hash still matched that runtime's `Default.dsf` and the installed Program Files skin remained untouched.
- Direct subtitle-state readback, PotPlayer-owned queue synchronization, and workbench UI-automation control clicks: not run.

## Lowbeam visual, playlist, and runtime hardening milestone

Date: 2026-11-06

- Lowbeam design pass: pass for product identity, graphite structure, warm off-white typography, restrained amber action/continuity roles, cool technical support, controlled illumination, tactile button travel, and visible keyboard focus definitions.
- Empty-session language: pass; the center hero reads `Ready for media` and uses Lowbeam product language. PotPlayer remains named only where engine behavior or an integration boundary must be explained.
- Before/after evidence: pass; the original state is preserved in `../../outputs/Lowbeam-before.png` and the current WPF implementation in `../../outputs/Lowbeam-after.png`.
- Minimum-size Lowbeam render: pass at 900 × 620 logical pixels on the current 150% scale. The first render exposed a clipped Up Next action row; signal-card spacing was corrected and the final render keeps the queue and transport actions visible.
- Named playlist store: 5/5 behavioral checks pass for round trip, missing-item honesty, changed-item honesty, name validation, and duplicate suppression.
- Private-runtime app admission: 2/2 checks pass for a verified fixture and fail-closed missing-runtime behavior.
- Owned-session retirement identity: pass; exact private executable path, runtime root, PID start time, responsive window, and expected media title are all required before a prior player can receive a normal close request. Wrong media, reused PID/start time, and wrong-root cases are refused.
- Strict private settings fixture: pass for a valid runtime; duplicate, missing, and incorrect policy values are all rejected under Windows PowerShell 5.1.
- Installed private runtime: pass in read-only verification for component 26.10.21.0, pinned Kakao signer/thumbprint, pinned player and companion hashes, `Lowbeam-Graphite.dsf`, strict INI policy, and manifest evidence.
- Purpose-built viewer structure: pass. Versioned SVG/TXT/XML source renders original 8-bit transparent Lowbeam chrome and brand assets. The admitted DSF contains the brand/chrome/top/bottom files, selects those files in `VideoSkin.xml`, and does not select the recognizable stock `TopCommon.txt`/`BottomVideo.txt` video layout.
- Runtime launch: pass for a real 60-second owned media path. Lowbeam launched the exact private `PotPlayerMini64.exe` PID/path, retained responsive viewer/workbench windows and kept the installed global PotPlayer copy out of the transaction.
- Literal visual/control proof: not performed. The Windows desktop bridge enumerates the exact PotPlayer viewer window but rejects binding with an internal owner-mismatch error whose reported expected/current owners are textually identical. Resetting the bridge did not clear it. No after screenshot or control-state claim is inferred from structural/runtime evidence.
- Replacement-session live regression: pass; Lowbeam opened and verified `foundation-60s.mp4`, then opened and verified `foundation-12s.mp4`, closed the exact prior owned process normally, and left one player window without using forced termination.
- Recent history store: pass for atomic round trip, stable open-order during progress updates, bounded local persistence, and retained missing/changed entries.
- Recent visual surface: pass in the deterministic WPF renderer at 900 × 620 logical pixels and current 150% scale; three resume states, availability, selection, start-over, remove, and primary resume actions remain fully visible.
- Preview isolation: pass; deterministic renders no longer read the user's real session, queue, playlist, or history records.
- Moved-file relinking: pass for playlist and Recent records; explicit same-size replacement preserves durable item ID, playlist order and resume position, while wrong-size files are refused without changing the record.
- Solution build: pass with zero warnings and zero errors; 22/22 dependency-free app acceptance checks pass.
- Source formatting: pass with no changes required.
- Live Library interaction, refreshed native-skin control click, and final screen-reader pass: pending until visible desktop control is available again.

## Scene navigation milestone

Date: 2026-11-06

- FFmpeg admission: pass for exact byte length and SHA-256 across `ffmpeg.exe`, `ffprobe.exe`, and eight effective shared DLLs. Missing or changed files fail closed before probing.
- Timestamp policy: pass; six scenes across a 60-second duration produce centered, evenly spaced positions at 5, 15, 25, 35, 45, and 55 seconds.
- Real extraction: pass against `foundation target ü space 8s.mp4`; four 320 × 180 JPEG derivatives were created through the argument-list path with no quoting loss.
- Cache reuse and repair: pass; an unchanged second request used the verified cache, while a same-length thumbnail mutation failed SHA-256 validation and triggered a clean rebuild.
- Cancellation: pass; a cancelled scene job exits before cache creation and leaves no partial artifact.
- Compact visual QA: pass at 900 × 620 logical pixels. Three full scene cards remain visible per row, the lower rows scroll, scene/time labels remain legible, and the default bright Windows scrollbar was replaced with a restrained Lowbeam-native treatment.
- Normal visual QA: pass at 1100 × 720 logical pixels with four cards per row and complete header/footer actions.
- Source safety: pass; scene generation and explicit rebuild touch only recognized files inside the exact Lowbeam cache key and do not modify source media.
- Live seek contract: pass at the scene-09 target of 42.5 seconds; the exact private PID reported 42.239 seconds and the controller returned verified. An ended-media attempt correctly failed readback instead of claiming success, which tightened the Scenes footer to require the control result itself. Literal mouse click-through remains pending because the desktop-control bridge could not obtain WPF accessibility state.
- Shot detector: pass on a reproducible 8-second four-shot fixture. Confidence filtering finds 2/4/6-second cuts, midpoint construction yields 1/3/5/7-second representatives, minimum-gap suppression prevents duplicate near-cuts, processing is timeout/cancellation bounded, and no-cut media uses the centered fallback.
- Shot thumbnail identity: pass; generated `SHOT 01–04` cards retain the 1/3/5/7-second representative positions, use a mode-and-position-specific cache key, and reuse the verified cache without colliding with centered scenes.
- Shot UI compact render: pass at 900 × 620 for four detected shots with Shots visibly active and contextual seek language switched to “shot.”
- No-cut UI compact render: pass at 900 × 620; Shots remains the requested active mode while the footer plainly reports centered fallback and the cards retain `SCENE` identity.
- Bookmark store: pass for atomic round trip, stable IDs/order/timestamps, ready-state reload, near-duplicate suppression, honest missing state, same-size moved-file relink and wrong-size refusal.
- Bookmark thumbnails: pass through the same mode-specific, position-bound, hash-verified cache used by Scenes; bookmark IDs remain associated with their exact cards for safe removal.
- Named notes/ranges: pass for normalized 1–80 character names, optional notes capped at 500 characters, at-least-one-second normalized ranges, near-range duplicate detection, atomic round trip and exact point/range identity. Schema-v1 point bookmarks load without invented annotation fields and save forward as schema v2.
- Wired annotation journey: pass in implementation for Save current, Start range, truthful Finish range state, explicit cancel, contextual name/note editor, contextual removal and keyboard Delete. Every exposed action has a real state transition; no media mutation or decorative control was added.
- Bookmark compact render: pass at 900 × 620 for named points and ranges. Card titles, `start–end` labels, selected private-note preview, Save current, Start range, Details and contextual seek language remain fully inside the surface.
- Accessibility: pass for workbench range/cancel/details names and the native editor's name/note fields, close/cancel/save controls and range identity. Literal screen-reader narration remains a separate live desktop-evidence item.
- Range export binding: pass; a saved range supplies the exact original path, start and duration to the bounded NVEncC plan. Only a separately validated MP4 result is attached to the durable record, and comparison receives that exact source/result pair plus the saved start as right-video timestamp alignment. Ordinary feature-length offsets remain admitted while offsets beyond 24 hours fail bounded.
- Progressive disclosure: pass in implementation; preview/cancel/compare live inside the selected saved moment's Details menu. Point records and ranges over 60 seconds cannot launch the preview. Compare remains disabled until the persisted result exists. Status text names progress, cancellation cleanup, failure and the external-window boundary.
- Solution build: pass with zero warnings and zero errors; formatter clean; 51/51 acceptance checks pass.

## Playlist folders milestone

Date: 2026-11-06

- Legacy migration: pass; schema-v1 playlists without a folder field load into the explicit `Unfiled` fallback without losing playlist identity or items.
- Folder persistence: pass; normalized folder names survive an atomic save/load round trip.
- Naming policy: pass; duplicate playlist names are rejected within one folder while the same useful name remains available in a different folder.
- Folder reassignment: pass; moving a playlist preserves its durable playlist ID, item IDs and item order while updating only the folder and modification time.
- Wired Library workflow: pass for folder filtering, counts, folder-aware save, explicit move, delete, load, reorder, remove and Locate enablement. Folder creation is intentionally implicit when saving or moving into a new name, so no empty-folder or dead-control state is introduced.
- Compact visual QA: pass at 900 × 620. The first render exposed a compressed detail pane, clipped action and bright system scrollbar; rail widths, vertical allocation, action language and the scrollbar treatment were corrected and rerendered.
- Solution build: pass with zero warnings and zero errors. Source formatting is clean and 24/24 acceptance checks pass.

## Keyboard and accessibility engineering milestone

Date: 2026-11-06

- Dead-control removal: pass; the visible disabled Settings placeholder was removed instead of presenting a control with no implemented result.
- Surface navigation: pass; Ctrl+1–5 routes to Now Playing, Library, Up Next, visual navigation and Recent. Ctrl+2, Ctrl+4 and Ctrl+5 were live-tested against the Release app; Escape closed the overlay and restored visible focus to Now Playing.
- List parity: pass in implementation for Enter on selected Up Next/playlist/Recent/visual-moment rows and Delete on owned queue, playlist, playlist-item, Recent and bookmark rows. Destructive meaning remains scoped to Lowbeam records; media files are never deleted.
- Slider parity: pass; arrow, Page Up/Down, Home and End changes on timeline and volume now commit through the same verified controller path used by the mouse.
- Accessible metadata: pass in a constructed WPF-window acceptance check for the five rail destinations, queue/playlist collections, transport controls, slider help text and five polite live-status regions. A static audit also finds explicit names on every interactive control.
- Visual regression: pass at 900 × 620 after removing the dead rail control; main surfaces, queue actions and transport remain aligned.
- Evidence boundary: the Windows control backend still returned no WPF accessibility tree even after the metadata pass. Literal screen-reader narration is therefore pending and is not counted as verified.
- Solution build: pass with zero warnings and zero errors; formatter clean; 26/26 acceptance checks pass.

## Existing timed-text search milestone

Date: 2026-11-06

- Input boundary: pass for local `.srt` and `.vtt` only, a 16 MB source cap, strict UTF-8 or Unicode BOM decoding, canonical full paths and path/length/write-time source identity.
- SRT ingest: pass for numbered cues, comma-millisecond timestamps, multiline content, basic markup removal and HTML entity decoding.
- WebVTT ingest: pass for the required header, cue identifiers, minute timestamps, cue settings and qualified NOTE/header metadata exclusion.
- Search: pass for case-insensitive phrase matching, previous/next context, exact cue timestamp retention, 120-character query bounds and a 100-result cap.
- Failure honesty: pass for missing, changed, malformed, unsupported and overlong-query states. A stale timed-text source is removed from the active index before seek.
- UI behavior: pass in implementation for sidecar discovery, explicit SRT/VTT choice, local-only indexing, search/clear, keyboard Down/Enter, selection, double-click and verified-controller seek. Choosing text does not restart playback or change the requested PotPlayer subtitle.
- Compact visual QA: pass at 900 × 620 with four deterministic matches, source/format/cue provenance, timestamp hierarchy, context, selection, scrolling and an honestly disabled preview seek.
- Evidence boundary: parser/search identity is verified; literal live search-result seek remains pending desktop evidence and CORE-06 stays Implemented but unverified.
- Solution build: pass with zero warnings and zero errors; formatter clean; 29/29 acceptance checks pass.

## Generated local transcript job boundary

Date: 2026-11-06

- Worker/model admission: pass; exact paths, byte lengths and SHA-256 hashes are checked before media is read. A changed model fails closed with a truthful mismatch.
- Audio preparation: pass against the real 8-second media fixture; the admitted FFmpeg runtime creates local mono 16-bit/16 kHz PCM WAV for the worker through an argument-list launch and local-only protocol allowlist.
- Output admission: pass; deterministic worker SRT is parsed by the same bounded timed-text service used by Transcript Search before it becomes a result.
- Cache identity: pass; source path/length/write-time, engine/version, model hash, output length and output hash are stored atomically. An unchanged request reuses the cache; transcript tampering reruns the worker.
- Cancellation hygiene: pass; an already-cancelled job creates no state. Runtime and worker execution paths both carry cancellation, bounded timeouts and owned process-tree termination.
- Production adapter: implemented for the documented whisper.cpp CLI SRT route. A real runtime/model has not yet been acquired or admitted, so UI generation and quality/performance claims remain pending.
- Solution build: pass with zero warnings and zero errors; formatter clean; 32/32 acceptance checks pass.

## Private local speech runtime and Transcript wiring

Date: 2026-11-06

- Runtime build: pass from the official whisper.cpp v1.9.5 tag using Visual Studio 2022 Community, CUDA 12.8 and the RTX 4070 SUPER's compute capability 8.9. The component remains under Lowbeam's LocalAppData root.
- Complete admission: pass for `whisper-cli.exe`, five same-directory runtime DLLs and the 487,601,967-byte multilingual small model. The atomic runtime manifest round trips; changing a companion DLL fails closed.
- Real GPU proof: pass; the worker reported CUDA device 0 as RTX 4070 SUPER, loaded the small model on GPU, and converted a 4.1-second spoken fixture to valid SRT in 758 ms total. The invented word “Lowbeam” was misheard, which remains explicit quality-tuning evidence.
- UI wiring: implemented for Generate locally, live stage text, Cancel, exact-active-media recheck, validated result loading, cache provenance and local-only/original-unchanged language. The control has an accessible name and no placeholder state.
- Evidence boundary: the deterministic job/cache path and direct GPU worker are verified. Literal in-app button activation against representative media remains pending because screen control was released at the owner's request.
- Solution build: pass with zero warnings and zero errors; formatter clean; 33/33 acceptance checks pass.

## Playlist convenience extension

Date: 2026-11-06

- Progressive disclosure: pass in implementation; one selected-item Send to… control owns Play now, Play next and Add to end instead of adding three persistent buttons or a separate dashboard.
- Playback semantics: Play now uses the existing verified owned-launch transaction without mutating Up Next. Play next inserts or moves the selected path to index zero without starting playback. Add to end uses existing duplicate suppression and does not restart playback.
- Reversible removal: pass for stable queue identity and original-index restoration. Undo is visible only after removal, is single-use, persists the restored queue and never touches the media file.
- Refresh: explicit Library refresh reloads the durable local playlist store while preserving stored curated item order and the current folder/playlist selection when still present.
- Accessibility/design: the action and Undo controls have explicit names; the menu uses the existing graphite/amber visual language rather than the default bright system menu. Ctrl+Z is scoped to keyboard focus inside Up Next so it does not steal text-edit undo.
- Evidence boundary: behavior and constructed-window metadata are verified; compact/live click-through remains pending because screen control is released.
- Solution build: pass with zero warnings and zero errors; formatter clean; 34/34 acceptance checks pass.

## RTX Video availability boundary

Date: 2026-11-06

- Runtime evidence: pass against the admitted private PotPlayer 26.10.21.0 package. Exact English history and resource markers bind GPU Super Resolution to the built-in D3D11 renderer and expose RTX Video HDR separately.
- GPU evidence: pass; a bounded, non-shell `nvidia-smi` query returned NVIDIA GeForce RTX 4070 SUPER and driver 616.92.
- State honesty: pass; the diagnostic reports VSR available while leaving configuration and processing activity `NotVerified`. HDR route availability is reported separately from still-unverified display eligibility.
- Failure boundary: pass in the deterministic fixture; incomplete runtime evidence does not admit the route, and an RTX-capable fixture never promotes availability into configured or active state.
- Change boundary: pass; no private-player setting, NVIDIA global setting, Windows HDR state or driver was modified.
- Solution build: pass with zero warnings and zero errors; formatter clean; 35/35 acceptance checks pass.

## Private viewer control and VSR configuration

Date: 2026-11-07

- Bridge diagnosis: reproduced. The desktop helper enumerates the private PotPlayer viewer but rejects binding because its owner validator reports that the window no longer belongs to an owner string that is visibly identical to the current owner string.
- Exact-target fallback: pass. The diagnostic requires the admitted private executable path, one PID/start identity, responsive `PotPlayer64` top-level class and foreground readback before sending a whitelisted key. F5 visibly opened the owned Preferences dialog; no reparenting, injection, global hook, guessed command ID or coordinate automation is used.
- Standard-control evidence: pass. The owned Preferences tree exposed its real pages and controls. Video Renderer offered `Built-in Direct3D 11 Video Renderer`; VSR and RTX HDR were separate checkboxes; fullscreen-exclusive was separately off.
- Reversibility: pass for the current checkpoint. The exact pre-change private INI was copied and hash-matched before mutation. Program Files, global NVIDIA settings, Windows HDR and the driver were untouched.
- Configuration: pass. Apply selected built-in D3D11 and VSR only. Live control readback reported both on; restart persisted `VideoRen2=15` and `UseD3D11VSR=1`; RTX HDR and fullscreen-exclusive remained off. The installed qualification now reports available / `VerifiedOn` / activity `NotVerified`.
- Fullscreen behavior: pass through the explicit Alt+Enter route. The exact viewer expanded from 524×360 to the 1280×800 desktop and returned to 524×360 while retaining the same private PID/start identity.
- Active-state honesty: pending. Titled GDI capture records Lowbeam chrome but not the Direct3D video/OSD plane, so it cannot prove the renderer's `Resize` line or VSR activity. No GPU-load inference is substituted.
- Visual finding (initial capture): failed against the final premium bar because the 96-DPI sprites were enlarged at the 150% desktop scale, slider thumbs read as bright white beads and the missing custom-popup primitives forced a white Windows menu.
- 150% native-skin repair: pass for the identified scaling defect. The build renders Lowbeam chrome/brand at 144 DPI, remaps every Lowbeam source crop/color/menu coordinate by 1.5× and retains logical control geometry. Literal capture and exact-window inventory show 524×360 windowed, 1280×800 fullscreen and a clean return to 524×360.
- Native menu repair: pass. The skin now supplies `CustomPopupMenuDef` and `CustomPopupMenuAlt` frame, separator, check and radio materials. The exact Preferences controls selected the simple menu and skin-defined style, applied and committed with OK. Literal capture shows a dark Lowbeam owner-drawn menu rather than the white fallback.
- Persistence/repair: pass. Normal exit retained `SkinDarkMenu=1` and `SkinPopupMenuStyle=2`; a complete private-runtime repair retained those keys plus `VideoRen2=15` and `UseD3D11VSR=1`. The runtime repair now seeds the active private INI before enforcing required safety keys.
- Overall visual acceptance: still open. These concrete defects are fixed, but compact/maximized states, all hover/pressed controls and playback-with-visible-video still require literal review before calling the entire native viewer production-polished.
- Solution build: pass with zero warnings and zero errors; formatter clean; 55/55 acceptance checks pass.

## External original/result comparison boundary

Date: 2026-11-06

- Package provenance: pass for the immutable upstream `20261004 "osaka"` release. The Windows archive and SBOM match GitHub's published SHA-256 digests; archive entry paths were inspected before extraction.
- Complete admission: pass for the retained archive, SBOM, hash-pinned Lowbeam manifest and all 23 extracted runtime files. Missing, added or changed files fail closed.
- Command contract: pass; `--version` reports `video-compare 20261004-osaka`, and the actual help output confirms separate left/right paths, display-fit, loop and time-shift options.
- Identity/alignment boundary: pass; argument-list construction retains Unicode/space-bearing source and result paths, disables automatic options files, and adds a bounded invariant-culture time shift only when explicitly requested.
- Real window proof: pass with the 12-second 1280×720 source and a generated 640×360 derivative. The external window title named both files, remained responsive, and closed with exit code 0.
- Color honesty: pass as evidence, not as color qualification. The tool warned that missing fixture color metadata caused an assumed limited-range Rec.709 interpretation; the eventual UI must surface this condition.
- UI boundary: the external runtime and launch adapter are qualified, but no Lowbeam control is exposed until the export/derivative journey can bind exact identities and show alignment/color warnings coherently.
- Solution build: pass with zero warnings and zero errors; formatter clean; 38/38 acceptance checks pass.

## Review-only similar-video boundary

Date: 2026-11-06

- Package provenance: pass for fixed upstream Video Duplicate Finder CLI v4.1.1 on Windows x64. The archive matches GitHub's published SHA-256; the tagged AGPL-3.0 license, archive and exact five-file runtime manifest are retained together.
- Interface verification: pass against actual `--version`, root help and `scan-and-compare --help`. The selected release documents classic, pHash, audio partial-clip and optional neural modes plus explicit dry-run/trash/permanent-delete actions.
- Safe admission: pass; Lowbeam's launch plan contains classic matching, JSON output, explicit include/database/result paths, media-read parallelism 1 and matching parallelism 1. It contains no action, delete, AI-download, pHash or audio-partial flags.
- Real scan: pass for four controlled local files. One three-item review group retained exact identities for the original, restored copy and alternate downscaled edit; the unrelated file stayed out and every media hash remained unchanged.
- Mutable-state correction: pass after discovering that a missing custom database folder caused VDF to fall back beside its executable. The adapter now pre-creates the per-job database directory, captures the path-bearing runtime log into the job, and leaves no database/log in the component directory.
- Cancellation: pass; a one-millisecond cancellation terminated the owned process tree and removed the exact partial job. The shared scan gate prevents concurrent jobs from mixing the upstream mutable log.
- Review boundary: parser caps file size, groups and items; rejects result paths outside selected folders; and exposes no deletion method. Successful results say explicitly that nothing was deleted or moved.
- UI journey: implemented inside Library from one available playlist item. The scan root is the selected file's exact folder, subfolders require an explicit check, progress/cancel/status are real, groups retain exact filenames/paths/technical metadata, a selected result can use the existing verified playback route, and no delete/move action exists.
- Deterministic visual QA: pass at 1120 × 720. The contained review pane preserves the Library header/footer, clearly labels local/classic/review-only behavior, exposes folder scope and subfolder choice, shows group/file hierarchy without clipping, and keeps the primary action distinct.
- Live UI boundary: pending for a real scan/cancel/play click-through through the desktop bridge. Backend runtime, real fixture scan, cancellation cleanup, result containment and deterministic UI evidence remain valid.
- Solution build: pass with zero warnings and zero errors; formatter clean; 42/42 acceptance checks pass.

## Hard-to-hear multilingual transcription addendum

Date: 2026-11-07

- Current prerequisite: the admitted whisper.cpp 1.9.5 CUDA runtime uses a multilingual small model rather than an English-only model. Existing extraction preserves the source and creates a private 16-bit/16 kHz mono work file, but language selection and quiet-speech retry behavior have not yet been audited or qualified.
- Required UI/evidence: English, Spanish, French and Auto-detect belong in the existing Transcript workflow. Spoken language remains unchanged unless translation is separately requested. Mixed-language recordings require segment-level evidence; one recording-wide detection result is not accepted as sufficient.
- Required quiet-speech path: transcribe original audio first; for a selected range, retain an alternative retry with deliberately relaxed/bypassed speech filtering where supported plus overlapping context. Do not globally disable safeguards, trim silence, or use amplitude alone as proof that speech exists.
- Cleanup boundary: no cleanup backend is admitted. Amplification and speech isolation are not assumed superior, never replace the original, and cannot invalidate an original transcript merely by producing more words.
- Pending authorized fixture matrix: quiet clean speech, muffled speech, speech under music/background noise, English, Spanish, French, language changes, silence and noise-only sections. Each must be checked for missed real speech, invented speech, literal words and subtitle timing. Fluent text alone does not pass; unresolved sections may remain unclear/inaudible.
- Language routing/cache identity: pass at the deterministic boundary. Auto, English, Spanish and French map only to `auto`, `en`, `es` and `fr`; translation is never enabled; the chosen language is part of the cache identity, so one language cannot silently reuse another language's result.
- Hard-to-hear range ownership: pass at the deterministic boundary. The action is available only from an explicit saved range up to ten minutes. One source-derived mono WAV includes three seconds of neighboring context; the ordinary recognition pass runs first; the second pass is separately labeled and relaxes only whisper.cpp's no-speech skip threshold for that range. VAD remains off, the source is never trimmed or replaced, and no cleanup backend is implied.
- Alternative retention/timing: pass at the deterministic boundary. Original and relaxed SRT files have distinct paths and hashes, are offset back to source time, retain only cues overlapping the selected range, and fall back honestly to `[unclear or inaudible]` when a pass yields no cue. More words never auto-win. Both alternatives remain available for side-by-side review, original replay and a deliberate load into Transcript search.
- Acoustic quality: partially evaluated with nine authorized synthetic fixtures. Quiet/muffled English and explicit English/Spanish/French were exact; noisy English had one substitution; whole-record Auto lost the first two languages in an English/Spanish/French recording; silence invented `you`; and relaxed noise-only output invented non-lexical text. Invalid ordinary output now falls back to unclear/inaudible. Real-speaker and natural code-switching evidence remains pending.
- Editable review: pass in implementation and deterministic tests. Original and relaxed text can be corrected or marked unclear; a deliberate Use action creates a separate reviewed SRT bound to the exact selected range and loads only that reviewed copy into search.
- Export/source safety: pass. Export creates a new SRT, refuses an existing destination and leaves original media plus both generated alternatives byte-unchanged. The 1120 × 720 review render contains both editable panes, unclear/export actions, deliberate Use actions and original replay without clipping.
- Status: implemented and synthetically evaluated, but real-speaker acoustic and live playback-timing verification remain pending.

## Windows Open with and Settings boundary

Date: 2026-11-07

- Registration scope: pass in implementation and deterministic tests for per-user `.mp4` only. Lowbeam writes its owned ProgID, application capability and OpenWithProgids entries; it does not write the `.mp4` default or Windows `UserChoice`.
- Activation identity: pass at the command boundary. The registered shell command contains the exact current `PotPlayerStudio.App.exe` path followed by `--open-media "%1"`, which reaches the existing owned launch transaction.
- Truthful lifecycle: pass for empty, complete and deliberately tampered registry states. Settings reports not registered/available/needs repair, repairs the exact command, removes only owned state, and leaves the shared extension key intact.
- Owner control: pass in design and implementation. Registering does not select a default; the visible Windows defaults action opens the operating system's own chooser only after a user click.
- Hardware cohesion: pass in implementation. The same Settings surface reports RTX route availability, configuration and confirmed activity separately and exposes no unverified enhancement toggle.
- Visual/accessibility QA: pass in deterministic renders at 1120 × 720 and the scroll-bounded 900 × 620 minimum. All actions have accessible names and status feedback is a polite live region.
- Live Windows boundary: unverified. No actual HKCU registration was taken during this checkpoint; Explorer Open with/default selection, double-click, sidecar behavior and exact private-player PID/media proof remain pending.
- Solution build: pass with zero warnings and zero errors; formatter clean; the current cumulative suite is 55/55.

## Bounded NVEncC enhanced-preview boundary

Date: 2026-11-06

- Package provenance: pass for official NVEncC 9.40 x64. The 244,221,309-byte archive matches GitHub's published SHA-256, and traversal-safe extraction retained the tagged license notices plus all 27 runtime files.
- Complete admission: pass for archive, license, generated manifest, executable and every effective companion file. Added, missing or changed runtime files fail closed.
- Hardware/runtime gate: pass; the unmodified package reports the RTX 4070 SUPER, current driver and available H.264/HEVC/AV1 routes. No optional model pack, installer, system setting or dependency repair was used.
- Command boundary: pass against actual 9.40 help. The first preset is H.264 quality/QVBR with mild unsharp processing, audio/chapter/user-metadata copy, VFR timestamps and automatic declared color signaling. It is limited to a new 1–60 second MP4.
- Failure correction: pass. A real attempt combining opaque data copy with chapter copy failed because MP4 could not mux the input's `bin_data` chapter representation. The admitted adapter omits `--data-copy`; the failed partial artifact remains in the proof directory rather than being disguised as success.
- Non-destructive boundary: pass; source and output identities remain distinct, an existing destination fails closed before launch, output lives in a unique Lowbeam job and cancellation removes only that exact owned partial job.
- Real encode: pass for a 12-second H.264/AAC/chaptered BT.709 fixture on the RTX 4070 SUPER. Result video/audio starts and durations match at 0.000/12.000 seconds; BT.709 limited-range signaling, both chapters and user title/comment metadata are retained; complete decode exits 0.
- Audio honesty: pass as a documented container behavior. AAC remuxing normalized the source's negative priming packet, so Lowbeam validates audible timing/shape and decode health without making a false byte-identity claim.
- UI boundary: the runtime, adapter and actual output are locally qualified; the existing export journey must still present source/result identity, progress, cancellation, result validation and failure details before a user-facing action is exposed.
- Solution build: pass with zero warnings and zero errors; formatter clean; 45/45 acceptance checks pass.

M1 is not complete.

