# Architecture and Foundation Gate

> **Historical (v1, PotPlayer era).** This describes the original design, superseded by `DECISIONS.md` D-008: Lowbeam v2 plays everything through native `libmpv`. Kept as a record only.

## Components

1. PotPlayer owns actual playback and the live transport.
2. A purpose-built native PotPlayer skin owns the visible everyday Lowbeam viewer—title chrome, transport, timeline, volume, window controls and empty/loading states—while the separate Lowbeam workbench holds specialist workflows. The viewer must not fall back to recognizable stock PotPlayer chrome; no reparenting or window-positioning trick is used.
3. A WPF workbench owns saved collections, visual navigation, transcripts, jobs, exports, settings, diagnostics, and durable user data.
4. A small local controller targets one verified player instance and uses only published or inspected mechanisms.
5. Optional workers use explicit executable paths, bounded concurrency, cancellation, per-job temporary directories, and output validation.

Optional specialist tools remain adapters around this architecture, never a second workbench. Library-owned similarity review attaches results to durable media identity and never deletes automatically. Export-owned comparison/NVEncC routes bind exact source and derivative identities and may open a clearly labeled external window. Hardware profiles qualify the existing PotPlayer renderer/decoder path first and record available, configured and confirmed-active as different states. Hybrid/QTGMC, if ever justified by verified interlaced footage, remains an external specialist handoff rather than an embedded scripting platform.

SQLite is the provisional library-scale durable store. The current foundation uses separate atomic JSON files for last-session recovery, Lowbeam-owned Up Next, named playlists, a bounded 50-item Recent history, and durable bookmarks. These narrow, human-inspectable continuity records do not replace the later relational library/cache model. Caches remain separable from playlists, history, notes, bookmarks, and source/derivative relationships.

The first optional worker is the local scene-thumbnail service. It admits a complete FFmpeg runtime only after checking exact lengths and SHA-256 hashes for the two executables and every loaded shared library. It probes and extracts with argument-list process launches, local-only protocol allowlists, redirected output, cancellation, per-process timeouts, and process-tree termination on timeout. Twelve centered timestamps avoid relying on the exact opening/closing frame. Derivatives are written atomically under `%LOCALAPPDATA%\PotPlayerStudio\Cache\Scenes`, and each cache manifest binds the source path/length/write-time plus each output length and hash. Cache files never become library identity.

The shot-boundary layer uses FFmpeg's per-frame scene score through the same admitted runtime. Candidates are confidence-ranked, de-duplicated by a minimum temporal gap, capped before UI use, then ordered chronologically. Representative positions are the midpoint of each detected segment. No confident boundary is a normal result, not an error; Lowbeam falls back to centered scenes and must label that choice.

The first timed-text layer admits only explicitly chosen local SRT and WebVTT files up to 16 MB. UTF-8/Unicode decoding, strict cue timing, plain-text normalization, source length/write-time identity, a 100-result search cap and exact cue timestamps are enforced before UI use. Search is in memory and local. Choosing a file does not rewrite it, restart playback, or claim PotPlayer loaded it; selected timestamps route through the same verified seek controller.

Generated transcription uses a separate worker/job/cache boundary. An exact executable, every same-directory runtime DLL and the model are admitted by path, byte length and SHA-256 before media is read. The admitted FFmpeg runtime extracts one local 16-bit/16 kHz mono WAV inside a per-job directory, then an isolated worker creates SRT. Both processes are timeout/cancellation bounded and killed as process trees. TimedTextService validates the result before an atomic cache manifest binds it to source path/length/write-time, engine/version, model hash and output hash. Partial jobs are removed; a changed runtime, model or cache file fails closed. The production adapter targets whisper.cpp 1.9.5's documented CLI and a locally built CUDA backend; Transcript Search exposes Generate/Cancel and loads only validated output.

## Foundation contract

Every supported control must document:

`action -> mechanism -> readback -> persistence -> failure behavior`

The controller must use bounded calls and ownership/identity checks. It must never identify an instance solely from a title string, freeze the workbench on a hung player, bind a control service to the LAN, or fabricate state when readback is unavailable.

## M1 gate

The minimum verified journey is:

`open media -> identify file and time -> seek from workbench -> continue playback -> restart -> recover state`

The following must be proven before substantial UI work: baseline playback, identity, position/state query, play/pause, seek, volume/mute, speed, opening media, subtitle load or equivalent, queue synchronization, correct instance targeting, one real skin action, workbench navigation, and restart persistence.

## Current result

- The controller is a shared .NET 10 Windows library used by both the console probe and the WPF workbench.
- Clean media launch, bounded identity checks, numeric readback, play/pause, seek, volume, mute, and speed are locally verified against pinned PotPlayer 26.10.21.0 x64.
- The WPF shell is implemented, builds without warnings, opens as a responsive native window, and renders live verified player state. Planned navigation is disabled rather than simulated.
- The workbench starts owned media in a forced new player process, retains PID/start time, auto-detects a same-name local sidecar subtitle, persists an atomic recovery record, reconnects warmly, and restores paused/running cold sessions within a disclosed keyframe tolerance.
- A private local `.dsf` is generated from the owner's installed skin, remains ignored and non-redistributable, and is installed as the default only inside a project-owned LocalAppData runtime. The signed runtime, manifest, one-generation rollback and private INI are repeatably built and verified without changing Program Files.
- Up Next is workbench-owned and atomically persistent. It hands one owned path to the verified clean-launch flow only when the user chooses Play Next, then removes the entry only after launch verification. It does not claim player-owned queue readback.
- Named playlists and Recent history are Lowbeam-owned and atomically persistent. Missing and changed files remain visible and non-actionable; no list operation deletes media. Recent progress updates only after exact owned-session readback.
- Opening replacement media verifies the new private process first, then normally closes the exact prior PID/start-time/media identity. Uncertain processes are never force-terminated.
- Scene overview is a Lowbeam-owned derivative layer. It never sends media to a service, never changes the source, and routes click-to-seek through the same exact-player controller/readback contract as the main timeline.
- Bookmark records bind a stable ID and verified timestamp to the same path/length/write-time media identity used by playlists and Recent. Bookmark thumbnails are disposable cache derivatives; removing a bookmark deletes only the record and never the media.
- Existing SRT/WebVTT search is bounded and local. Search hits retain exact cue timestamps and refuse seek when the text source changed or is not bound to the current verified media identity.
- Generated transcript cache entries are admitted only after exact worker/model verification and existing timed-text validation. Cache reuse rechecks source, engine, model and output identity; a mismatch reruns the job instead of trusting stale text.
- Full external-path readback, running-instance retargeting, PotPlayer-owned queue synchronization, direct subtitle-active readback, and a qualified native skin action remain open gates. A redistributable skin is outside the personal completion target.

