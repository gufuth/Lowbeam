# Lowbeam Project

## Product

Lowbeam is the chosen product name for a premium, local-first Windows media experience built around PotPlayer as the playback foundation. It must become a dependable daily driver rather than a launcher, mockup, or loose plugin collection. Ordinary playback must not require a coding agent or cloud AI session.

## Non-negotiables

- PotPlayer performs actual playback.
- The product uses supported, inspectable integration mechanisms and does not patch, inject into, or reparent PotPlayer.
- Saved playlists and the visible Up Next queue have explicit ownership and recoverable synchronization.
- Optional modules cannot break ordinary playback or conceal unsupported states.
- User media remains local unless the user explicitly opts into a disclosed network feature.
- Every completed claim is backed by a recorded test result.

## Current architecture

The architecture is a C#/.NET 10 WPF workbench, a small fail-closed local controller, narrow atomic JSON stores for session recovery, Up Next, named playlists and Recent history, provisional SQLite durable storage for later library-scale data, and isolated optional workers. Playback remains in an ordinary PotPlayer process. The verified controller subset is admitted only against pinned PotPlayer 26.10.21.0 x64; unsupported state is surfaced instead of inferred.

## Current milestone

M0 - Inventory and continuity is complete for the admitted foundation scope. HDR/display and audio endpoint details remain explicit later-milestone verification items.

M1 - Foundation and the first daily-driver continuity layer are in progress. The pinned SDK, strict private runtime, controlled clean launch, process identity, bounded readback, basic transport controls, WPF workbench, atomic session/queue/playlist/history records, warm reconnect, cold recovery, safe replacement-session retirement, and Lowbeam visual system are implemented with recorded local evidence. A refreshed native-skin click-through, direct subtitle-active readback, full accessibility pass, and representative-format regression remain.

Visual navigation now includes centered scenes, confidence-scored shots, explicit no-cut fallback, durable named moments/ranges with private notes, separate hash-verified derivative caches, responsive mode controls, and verified-controller seek routing. Point/range identity, schema migration, compact layout and editor accessibility are locally verified; live bookmark/scene/shot interaction and the remaining Recent/Library/native-skin evidence stay explicitly pending where the desktop bridge is required.

The Library now includes durable local playlist folders, safe legacy migration to Unfiled, folder-scoped naming, identity-preserving moves, a compact three-rail browsing surface, contextual Play now/Play next/Add to end actions, stable-order removal undo and explicit non-reordering refresh.

The additive November 6 scope is reconciled into the same architecture and roadmap: remaining playlist conveniences stay in Library/Up Next; RTX Video Super Resolution leads the new hardware work after its prerequisites, with RTX Video HDR treated separately; original/derivative comparison, safe similar-video review, conditional NVEncC and conditional Hybrid/QTGMC handoff are scheduled at their existing library/export/hardware dependency points. None is allowed to create a parallel dashboard, silent deletion, source overwrite, fake embedded window or unverified active-state claim.

The November 7 hard-to-hear speech addendum remains inside Transcript. English, Spanish, French and Auto-detect must use the admitted multilingual model without translating unless separately requested. Selected-range review must preserve original audio/timing, transcribe the original first, retain a conservative relaxed/overlapping-context alternative when speech may have been skipped, and measure both missed real speech and invented text. No cleanup model stack is assumed or installed.

Windows daily-driver integration now has a first admitted slice in the existing Settings surface. `.mp4` can be registered per user as an Open with choice, repaired when it points at another build, or removed without touching Windows' default-selection value. Explorer activation uses the same exact-path `--open-media` launch transaction as Lowbeam's own picker. Registration is deterministic-tested; the live Windows chooser/double-click/private-player proof remains pending before the slice is called locally verified.

That workflow now has a real first implementation: language selection reaches exact whisper.cpp language codes and distinct verified caches; hard-to-hear review is available only for an explicit saved range; one original-audio extraction includes three seconds of context on each side; the ordinary pass runs first; a second pass raises only the range-scoped no-speech threshold and does not suppress non-speech tokens; both SRT alternatives are retained, timestamped back onto the source timeline and presented side by side as unconfirmed until compared with playback. Cancellation removes owned partial jobs. Mixed-language, quiet/noisy and hallucination fixtures, editing/export and optional cleanup remain qualification work, not implied success.

The first authorized synthetic acoustic matrix is now recorded. Quiet/muffled English and explicit English/Spanish/French pass literally; noisy English has one substitution; recording-wide Auto fails a three-language change; silence and relaxed noise reveal invented text. Invalid worker text is converted to an honest unclear/inaudible result. Editing, explicit unclear marking, segment-specific language handling and real-speaker evidence remain required rather than being hidden behind a fluent transcript.

Editable review, explicit unclear marking and safe SRT export are now implemented. A user's correction becomes a separate one-cue reviewed copy bound to the exact selected range; loading it into search or exporting it never overwrites the generated original, relaxed alternative, existing destination or media. Segment-specific mixed-language handling and live real-speaker/timing evidence remain pending.

Actual video playback is an acceptance surface, not an implementation detail. The first private skin proved isolation, activation and palette control, but its recolored stock PotPlayer structure did not satisfy Lowbeam product continuity. A purpose-built native viewer now replaces the stock video layout with original Lowbeam title chrome, wordmark, tactile transport, timeline, volume, captions/playlist/settings controls, skin-defined popup and empty/loading states while preserving the pinned engine, rollback and fail-closed control boundary. Normal/fullscreen geometry, 150% density and the popup are literally verified; compact/maximized states and every interaction state remain before final visual acceptance. Fragile reparenting or window-positioning tricks remain prohibited.

RTX Video qualification has passed availability and private-configuration gates: the admitted PotPlayer package exposes built-in D3D11 GPU Super Resolution and a separate RTX Video HDR route, the local RTX 4070 SUPER/driver probe passes, and exact private Preferences/INI readback verifies the built-in D3D11 renderer with VSR on after restart. Confirmed activity and HDR display eligibility remain explicitly unverified; RTX HDR remains off and no enhancement toggle is exposed yet.

The conditional NVEncC gate has also passed for one deliberately narrow journey: an exactly admitted private 9.40 x64 runtime creates a new 1–60 second H.264 enhanced preview, preserves qualified audio/chapters/user metadata and declared color signaling, validates the result locally, and cannot overwrite the source or an existing output. It is not a replacement playback stack and is exposed only as a contextual saved-range action with truthful identity and failure state.

That narrow journey is now wired contextually from a saved range: Details offers preview creation only for an available 1–60 second range, exposes cancel/progress/failure state, persists the validated derivative identity across restart, and enables external comparison only after the result exists. The comparison aligns the derivative to the saved start in the full original and is labeled as a separate window; literal desktop click-through remains pending.

Original/result comparison now has a qualified external runtime and launch boundary. The immutable pixop/video-compare Windows release, archive/SBOM digests, all 23 runtime files, exact two-path argument contract and a real synchronized external-window proof pass. No UI control is exposed until the later export/derivative journey can bind identities and surface timing/color assumptions cleanly.

Similar-video review now has a qualified classic-only backend. The fixed Video Duplicate Finder 4.1.1 CLI, exact runtime, bounded per-job scan, JSON identity parser, real original/restored/alternate-edit group and cancellation cleanup pass without changing media. No deletion/action/AI/audio-partial flags are admitted, and the in-app review surface remains pending.

The keyboard layer now exposes surface shortcuts, list actions, focus-visible selection, and keyboard-committed seek/volume controls. Accessibility metadata is verified from a constructed Release window, while literal screen-reader narration remains honestly pending because the Windows bridge still returns no WPF accessibility tree.

Existing timed text now has a bounded local SRT/WebVTT ingest and search surface with source-change honesty, contextual results, exact cue timestamps and verified-controller seek routing. Subtitle activation remains labeled as requested rather than player-confirmed. Generated transcription now has a reusable local worker/job/cache boundary, a complete hash-manifested whisper.cpp/CUDA runtime and multilingual model, wired Generate/Cancel progress, validated output, and no implicit cloud route. Live in-app generation and repair/removal UX remain pending.

## Approved changes

None. The consolidated baseline dated 2026-11-05 is the governing project baseline.

## References

- Requirements: `docs/requirements.md`
- Architecture: `docs/architecture.md`
- Evidence: `docs/evidence.md`
- Compatibility: `docs/compatibility.md`
- Recovery: `docs/recovery.md`
- Operational state: `STATUS.md`

## Change log

- 2026-11-05: Repository continuity and read-only environment inventory established.
- 2026-11-05: Installed .NET SDK 10.0.403 and PotPlayer 26.10.21.0 x64; established verified foundation control contracts and a clean-launch/open proof.
- 2026-11-05: Added the native WPF shell, controller-owned Open Media flow, atomic session state, exact-PID warm reconnect, and keyframe-tolerant cold recovery for paused and playing sessions.
- 2026-11-06: Applied the Lowbeam visual system, strict private-runtime admission/rollback, named playlists, safe one-session replacement, and a private Recent surface with verified resume state.
- 2026-11-06: Added the Scenes visual-navigation surface, complete local FFmpeg runtime admission, bounded centered thumbnail extraction, hash-verified cache/rebuild, and 17-check acceptance coverage.
- 2026-11-06: Qualified bounded shot-boundary detection, minimum-gap/cap policy, representative-segment timestamps, deterministic fixture generation, and centered fallback with 18-check coverage.
- 2026-11-06: Integrated Overview/Shots mode switching, representative shot thumbnails, separate cache identity, truthful no-cut fallback, compact visual evidence, and 19-check coverage.
- 2026-11-06: Added atomic durable bookmarks, exact media identity/relink, bookmark thumbnails, save/remove/keyboard actions, compact visual evidence, and 22-check coverage.
- 2026-11-06: Added durable playlist folders, legacy Unfiled migration, folder-scoped naming, identity-preserving reassignment, compact three-rail Library evidence, and 24-check coverage.
- 2026-11-06: Completed the bounded keyboard/accessibility engineering pass with surface shortcuts, Enter/Delete list actions, slider parity, explicit control names, polite status regions, live shortcut evidence, and 26-check coverage.
- 2026-11-06: Added bounded local SRT/WebVTT ingest, contextual transcript search, source-change detection, exact timestamp identity, a dedicated Transcript surface, compact evidence, and 29-check coverage.
- 2026-11-06: Added the generated-transcript worker/job/cache boundary, exact worker/model admission, bounded local audio preparation, cancellation, SRT validation, atomic cache reuse/repair, a whisper.cpp CLI adapter, and 32-check coverage.
- 2026-11-06: Built and installed the private whisper.cpp 1.9.5 CUDA runtime and multilingual small model, expanded admission to every runtime DLL, wired Generate/Cancel into Transcript Search, recorded a real RTX proof, and reached 33-check coverage.
- 2026-11-06: Reconciled the additive UX/evidence requirements and RTX VSR/HDR, video comparison, similar-video review, conditional NVEncC, playlist conveniences and conditional Hybrid/QTGMC work into the existing dependency-ordered roadmap without resetting completed milestones.
- 2026-11-06: Implemented contextual saved-item Play now/Play next/Add to end, stable-order Up Next removal undo, explicit Library refresh, dark native action-menu styling, accessibility metadata and 34-check coverage.
- 2026-11-06: Added the fail-honest RTX Video qualification boundary, locally admitted the PotPlayer D3D11 VSR/separate HDR routes and RTX 4070 SUPER, kept configuration/activity/display eligibility unverified, and reached 35-check coverage without changing system settings.
- 2026-11-06: Qualified pixop/video-compare 20261004-osaka as a private external comparison runtime, pinned its archive/SBOM/23 files, verified exact source/result/alignment arguments and a real external window, and reached 38-check coverage.
- 2026-11-06: Qualified the Video Duplicate Finder 4.1.1 classic CLI as a bounded review-only backend, corrected per-job database/log ownership, proved exact result identity plus cancellation cleanup with no media changes, and reached 42-check coverage.
- 2026-11-06: Qualified NVEncC 9.40 x64 as a private, bounded enhanced-preview backend, pinned its archive/license/27-file runtime, proved audio/timing/color/chapter/metadata validation without source overwrite, and reached 45-check coverage.
- 2026-11-07: Extended bookmarks into durable named moments/ranges with private notes, safe schema migration, explicit start/finish/cancel state, contextual edit/removal, compact visual proof and 48-check coverage.
- 2026-11-07: Wired saved ranges into the qualified NVEncC preview and external comparison adapters with persistent validated-result identity, progress/cancel/failure states, feature-length alignment support and 49-check coverage.
- 2026-11-07: Added the cohesive Settings surface, reversible/default-safe per-user `.mp4` Open with registration, exact-path activation command, read-only RTX state separation, normal/compact render evidence and 52-check coverage.
- 2026-11-07: Recovered exact owner-drawn viewer control without embedding, verified normal/fullscreen round-trip, configured the private built-in D3D11/VSR route with byte-identical rollback and restart readback, kept activity/HDR honest, and reached 55-check coverage.
- 2026-11-07: Added a reproducible nine-fixture multilingual/difficult-speech matrix, recorded missed and invented speech without inflating success, made invalid recognition output fail honest as unclear/inaudible, and reached 53-check coverage.
- 2026-11-07: Added editable hard-to-hear alternatives, explicit unclear marking, atomic reviewed copies, non-overwriting SRT export, deterministic visual proof and 54-check coverage.
- 2026-11-07: Rebuilt the native Lowbeam skin for the current 150% display density, restored supported skin-defined dark popup materials, replaced the bright bead slider treatment, corrected private-INI preservation across runtime repair, literally verified normal/fullscreen geometry and retained 55-check coverage.

