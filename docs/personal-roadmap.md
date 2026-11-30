# Lowbeam Personal Roadmap to 100%

Updated: 2026-11-07

## Completion target

`100%` means a dependable personal daily-driver on the owner's current Windows machine. It does not mean a commercial product, public redistribution, a general-purpose installer, automatic updates, or support for unknown computers.

Percentages advance only when the corresponding exit evidence is recorded. Research, mockups, and code that has not run successfully do not count as completion.

## Build order

| Phase | Outcome | Depends on | Exit evidence |
| --- | --- | --- | --- |
| 1. Feel and window reliability | Tactile native controls, semantic color system, elegant contextual guidance, correct maximize/restore behavior, keyboard focus, DPI and accessibility | Current WPF shell | Normal and maximized launches fit every active display work area; hover, press, disabled, focus and help states are visually inspected; every admitted tool has a plain-language explanation; keyboard-only smoke test passes |
| 2. Private native skin | Replace the recolored stock proof with a purpose-built Lowbeam playback surface and repeatable activation/repair route | Stable visual language from phase 1 | Actual video playback is unmistakably Lowbeam rather than recognizable stock PotPlayer; the native surface, transport, title chrome, empty/loading states and workbench share one system; the skin loads from the private runtime, survives restart, exposes one verified native action, and can be restored without modifying global Windows settings |
| 3. Library and playlists | Named playlists, folders, history, ordering, resilient local media identity, playlist conveniences and safe similar-video review | Qualified Lowbeam-owned queue | Create/save/reopen/reorder playlists; Play Now/Next/Add to End and undo removal are truthful; refresh never silently reorders curated lists; missing and moved files fail honestly; playlist-to-Up-Next handoff preserves current playback until explicitly started; any duplicate/similarity scan is cancellable where supported and never deletes automatically |
| 4. Video navigation | Evenly spaced thumbnails, detected shots, bookmarks and precise seeking | Library identity and cache ownership | Cancellable cache generation, correct timestamps on representative CFR/VFR media, click-to-seek verification and safe cache rebuild |
| 5. Subtitles and transcripts | Existing subtitle ingest, multilingual local generation, hard-to-hear range review, search, context and seek | Library identity and job system | Validated SRT/VTT output, English/Spanish/French/Auto selection, mixed-language tests, conservative original-versus-relaxed range retry with overlapping context, cancellation/reuse, editable alternatives, replay of original timing, silence/noise hallucination checks, search-to-timestamp verification and explicit distinction between requested and player-confirmed subtitle state |
| 6. Notes and exports | Notes, ranges, clip export, contact sheets, derivative comparison and conditional enhanced copies | Navigation and media identity | Durable annotations, previewed ranges, fast/precise export modes, synchronized audio and validated output without altering originals; comparison binds the exact source/result and is labeled external when it is; NVEncC is admitted only if one preview-first route qualifies |
| 7. Playback quality and hardware | Audio behavior, RTX Video Super Resolution, separate display-dependent RTX Video HDR, HDR/SDR safety, conditional interlaced-footage handoff, and reversible profiles | Stable playback and diagnostics | Available/configured/confirmed-active states remain distinct; device/format matrix, reset path, before/after evidence, benchmark results and reference/off fallback exist for every admitted enhancement; system-wide NVIDIA/HDR/driver changes still require owner approval |
| 8. Personal hardening and Windows integration | Backup, restore, repair, diagnostics, performance, regression coverage and reversible per-user file associations | All prior phases | Cold-machine-style setup rehearsal, backup/restore drill, corrupted-state recovery, long-session test, representative-media suite, clean owned-file removal, and double-click/Open with verification for every admitted extension |

## Bar definitions

| Bar | Current estimate | What makes it 100% |
| --- | ---: | --- |
| Playback control | 92% | Representative format/error regression, long-session stability and all admitted controls verified after restart |
| Session recovery | 90% | Crash/stale-state handling plus backup, restore and repair drills |
| Premium workbench | 93% | Literal screen-reader narration plus final active-display regression across normal/maximized windows |
| Up Next, playlists and Recent | 98% | Live relink/resume verification and handoff regression |
| Private native skin | 86% | Purpose-built Lowbeam viewer is installed, captured and controllable with rollback; 150%-density sprites, dark native menu, tactile thumbs and normal/fullscreen geometry pass; compact/maximized and all interaction states remain |
| Library and navigation | 69% | Phases 3 and 4 complete with cache and media-identity evidence |
| Transcripts and exports | 64% | Phases 5 and 6 complete with validated local outputs and difficult-audio evidence |
| Hardware and personal QA | 32% | Private D3D11/VSR configuration and fullscreen round-trip pass; obtain active-processing evidence, reference/off automation and the remaining phase 7/8 recovery matrix |

## Additive capability placement

The November 6 addendum extends this roadmap; it does not create a second architecture or restart completed work.

- RTX Video Super Resolution has passed availability and private-configuration gates. Lowbeam selected the installed built-in D3D11 renderer, enabled VSR only, retained a byte-identical rollback INI and verified the persisted keys after restart. Configured and confirmed active remain separate: Direct3D capture cannot see PotPlayer's video/OSD plane, so activity still needs renderer/NVIDIA evidence. RTX Video HDR remains off and separately display-dependent.
- Playlist conveniences remain inside the existing Library/Up Next design. Folder-backed playlists, drag order, persistence and missing-file relink already exist. Play Now/Play Next/Add to End, undo removal and explicit refresh are the remaining additions; they must not restart playback unnecessarily or let displayed order diverge from Lowbeam's owned queue.
- Video Duplicate Finder evaluation belongs after library identity is stable. The fixed v4.1.1 classic CLI runtime, bounded local job adapter, JSON identity parser, real three-item group and cancellation cleanup are now qualified. It remains a review workflow, never an automatic cleanup feature; optional audio-fingerprint and neural modes require separate admission, and the pending UI must describe only the selected mode's actual scope.
- pixop/video-compare belongs with derivative/export validation. Its immutable Windows release, complete runtime and safe argument-list adapter are now locally qualified, including a real synchronized external-window proof. The remaining in-app journey must bind exact original/result identity and surface timing/color assumptions; it will remain explicitly labeled as external.
- NVEncC remains a conditional export dependency, not a new processing foundation. The fixed 9.40 x64 package and one 1–60 second H.264 preview-first preset now qualify without dependency repair: exact runtime admission, new-output enforcement, cancellation, local ffprobe validation and a real RTX proof pass. The pending work is contextual export UI, not another processing stack.
- The contextual export UI is now wired from a saved range: exact range identity, visible progress/cancel/failure text, persisted validated result, and honest external comparison are implemented without adding a dashboard. Literal desktop click-through and broader fast/precise clip presets remain pending.
- Hybrid/QTGMC remains deferred until representative older footage proves an interlaced need. The preferred product route is a specialist Open in Hybrid handoff, not a custom QTGMC scripting subsystem.
- The November 7 hard-to-hear speech addendum stays inside the existing Transcript surface. Explicit English/Spanish/French/Auto routing, language-specific cache identity, saved-range original-first transcription, three-second overlapping context, range-scoped relaxed retry, separate alternative retention, honest unclear/inaudible fallback, side-by-side review and original replay are implemented. Mixed-language and difficult-audio fixture evidence, editing/export/loading and any separately qualified cleanup remain pending; original audio and timing remain authoritative.

All added journeys use the existing visual system and navigation. Contextual actions and progressive disclosure take precedence over new dashboards. Every exposed control requires a real implementation, accurate state, feedback, failure handling, keyboard access and accessible naming; no fake sliders, decorative status, dead controls or fragile window embedding are admissible.

## Windows daily-driver integration

The finished personal build must feel like a real Windows media application, not a launcher that only works when opened first.

- Register the app per user as an `Open with` choice for the media extensions admitted by the representative-format suite. Do not claim formats that have not passed playback verification.
- Accept an exact file path from Explorer or another Windows file activation and pass it through the same owned launch, identity, subtitle and recovery transaction used by `Open media`.
- Provide a clear in-app setup/repair surface that reports registration separately from the owner's current Windows default. Include a direct route to the relevant Windows Default apps page.
- Leave the final default-app choice to the owner. Never silently seize associations or work around Windows' user-choice protections.
- Keep the registration reversible. Repair and removal must touch only project-owned per-user entries and must not alter media files.
- Exit evidence: after a restart, double-click representative admitted formats, verify the exact owned path/PID/media metadata, verify resume and sidecar behavior, then restore a previous default and confirm this app remains available under `Open with`.
- Current implementation: Settings can inspect/register/repair/remove the per-user `.mp4` slice and open Windows Default apps. The exact command routes `%1` through `--open-media`; deterministic registry tests prove Lowbeam does not write the extension default. Live chooser/double-click verification and additional representative formats remain the exit gate.

## How unsupported PotPlayer behavior reaches 100%

PotPlayer does not currently provide qualified full-path or queue readback. Those bars do not wait indefinitely for unavailable APIs. Studio reaches 100% by owning the path, queue, playlist and launch transaction itself, verifying the resulting player PID/media metadata, and clearly labeling external changes as unknown.

## Contextual guidance standard

Tools and technical features must explain themselves without making the interface feel instructional or busy.

- Use a small, refined information button beside a tool or unfamiliar technical concept. Reserve the eye icon for preview or visibility, so the same symbol never has two meanings.
- Keep the control neutral and quiet at rest. Give it a clear hover, pressed and keyboard-focus state without competing with primary actions.
- Show a short tooltip after a brief hover or keyboard focus. Lead with the user benefit in plain language, then say what the tool changes or creates. Avoid acronyms unless the explanation immediately defines them.
- Allow an optional `Learn more` route to a lightweight anchored popover or details panel for limitations, privacy, performance cost, installation state and fallback behavior. Do not interrupt playback with a modal for ordinary help.
- Never place essential warnings or required instructions only inside a tooltip. Tooltips supplement visible labels and truthful status text.
- Every help control requires an accessible name, keyboard access, screen-reader text, collision-safe placement and verification at supported DPI and compact-window sizes.
- Example: `MediaInfo reads what is inside a video—such as picture quality, audio tracks, HDR and subtitles—without changing the file.`
- Example: `FFmpeg handles behind-the-scenes jobs such as thumbnails and clips. Your original video is kept unchanged.`
- Example: `Local transcription creates searchable subtitles on this computer. The first run may download a language model.`

## Immediate execution sequence

1. Finish the captured purpose-built Lowbeam playback surface: the density-correct sprites, tactile slider treatment, in-skin colored menu and normal/fullscreen inspection now pass; repeat compact/maximized inspection and exercise every visible hover/pressed/action state without losing product identity.
2. Named point/range annotations, private notes, schema migration and compact UI are implemented; retain live save/remove/seek as a direct desktop-evidence gate.
3. Live-run the wired local Generate/Cancel and implemented hard-to-hear review on quiet clean, muffled, music/noise, English, Spanish, French, language-change, silence and noise-only examples. Record both missed speech and invented text before qualifying the workflow; add editing/export only after that evidence exists.
4. Preserve the verified private D3D11/VSR configuration and rollback, add a tested reference/off transition, then confirm actual activity with a Direct3D-visible renderer or NVIDIA indicator before exposing any control. Keep RTX Video HDR separate and pending direct display qualification.
5. Keep the Lowbeam handoff, screenshots, tests, and personal project home current at each verified milestone.

