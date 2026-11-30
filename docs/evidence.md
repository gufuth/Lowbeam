# Evidence

## Evidence levels

- Developer documented: official upstream documentation or published interface.
- Community reproduced: bounded third-party evidence with version/context.
- Locally verified: reproduced on this machine with recorded versions and results.

## Local inventory 2026-11-05

- Windows 11 Pro x64, build 26200.
- Alienware Aurora R16, approximately 64 GB physical RAM.
- NVIDIA GeForce RTX 4070 SUPER; `nvidia-smi` reported driver 616.92 and 12,282 MiB total memory.
- GPU inventory also exposes virtual display adapters. Active physical/HDR topology needs a dedicated check.
- Audio inventory found Realtek Audio, NVIDIA High Definition Audio, USB Audio Device, and streaming/virtual endpoints.
- .NET host/runtime 10.0.14 and SDK 10.0.403 are installed. The repository pins SDK 10.0.403.
- Git 2.55.0.windows.3.
- FFmpeg development build N-119209-gb02985b12c-20250411 with ffprobe in `C:\ffmpeg\bin`; ten effective executable/shared-library files are admitted by exact length and SHA-256 for the local-only Scenes worker.
- SQLite CLI is present through the user's Miniconda installation.
- System drive free space: 180,450,361,344 bytes at inventory time.

## PotPlayer inventory

- PotPlayer 26.10.21.0 x64 is installed under `C:\Program Files\DAUM\PotPlayer` from the recorded WinGet package.
- `PotPlayer64.exe`, `PotPlayerMini64.exe`, and `PotPlayer64.dll` hashes are recorded; the inspected binaries have valid Kakao Corp. signatures.
- The installed English license permits freeware non-commercial use and requires permission for commercial use.
- The installed command-line reference and community message constants are admitted only where current-build behavior has been locally reproduced.

## RTX Video route qualification 2026-11-06

- The admitted 26.10.21.0 private runtime's own `History/English.txt` records GPU Super Resolution in the built-in D3D11 renderer and NVIDIA RTX Video HDR as a separate function.
- The same pinned runtime's `Language/English.ini` exposes separate `D3D11 GPU Super Resolution` and `D3D11 GPU RTX Video HDR` resources. This establishes feature-route availability, not current configuration or processing activity.
- A bounded local `nvidia-smi` probe returned `NVIDIA GeForce RTX 4070 SUPER` and driver `616.92`.
- `RtxVideoQualificationService` admits the exact private runtime first, then reports availability, configuration, activity, HDR route and HDR display eligibility as separate verdicts. After the November 7 live proof, the current result is VSR available / configuration `VerifiedOn` / activity not verified; HDR route available / display eligibility not verified.
- The exact private Preferences controls exposed `Built-in Direct3D 11 Video Renderer`, `D3D11 GPU Super Resolution`, a separate `D3D11 GPU RTX Video HDR`, and a separate fullscreen-exclusive setting. Only D3D11 plus VSR were applied. Restart persisted `VideoRen2=15` and `UseD3D11VSR=1`; HDR and fullscreen-exclusive remained off.
- The pre-change private INI is retained byte-for-byte at `outputs/PotPlayerMini64.before-private-vsr-20261107-1004.ini`. No Program Files, NVIDIA global, Windows HDR or driver setting was changed.
- Title/GDI capture sees Lowbeam's owned chrome but not PotPlayer's Direct3D video/OSD plane. Activity therefore remains unverified pending a renderer-visible or NVIDIA-indicator signal; GPU load is not accepted as proof.
- NVIDIA's official RTX Video FAQ is retained as the upstream behavior boundary for activation/indicator semantics and the separate HDR display requirement: https://nvidia.custhelp.com/app/answers/detail/a_id/5448/kw/displays

## Native Lowbeam skin density and popup repair 2026-11-07

- The current desktop scale is 150%. The first literal viewer capture showed PotPlayer rendering the 524×360 logical window at 786×540 physical pixels while the Lowbeam sheet had been rasterized at 96 DPI. PotPlayer community reports independently describe blurry custom skins at 150–200% and recommend scale-appropriate skin assets: https://www.reddit.com/r/potplayer/comments/xirk6z
- `build-local-skin.ps1` now rasterizes the versioned SVG assets at 144 DPI/1.5× and remaps only bitmap-source, color-sample and custom-popup coordinates. Logical widths/heights remain unchanged. The resulting chrome and brand images are 1800×840 and 294×51.
- The source Lowbeam logo override had omitted PotPlayer's supported `CustomPopupMenuDef`/`CustomPopupMenuAlt` declarations. The white menu was therefore a fallback, not an unavoidable PotPlayer limitation. New independent Lowbeam popup materials produce an owner-drawn Afx menu with graphite frame, copper selection and mint check/radio state.
- The exact Preferences page read back `Simple popup menu - SimpleMenu.xml`, `Style #1 (defined in skin)` and `System dark mode`. Apply and OK both completed, the dialog closed, and the settings survived normal exit.
- A full private-runtime rebuild retained `SkinDarkMenu=1`, `SkinPopupMenuStyle=2`, `VideoRen2=15` and `UseD3D11VSR=1`. This also verifies the runtime-repair correction that copies the selected private INI seed before enforcing required safety keys.
- Literal evidence is retained at `outputs/lowbeam-native-skinned-menu.png` and `outputs/lowbeam-hidpi-after.png`. The menu is a real external/native PotPlayer surface; no overlay, reparenting, injection or coordinate trick is used.

## Original/result comparison qualification 2026-11-06

- Selected upstream: pixop/video-compare immutable release `20261004 "osaka"`, whose upstream README documents precompiled Windows 10 x86-64 packaging, synchronized two-file invocation, display-fit mode, time-shift alignment, split/stack/difference views and filter options: https://github.com/pixop/video-compare/releases/tag/20261004
- The 110,735,693-byte Windows archive matches GitHub's published SHA-256 `3D757F9DB6D367F92A330F325D476F0284BDEA709A8A700BBC2487861CE65C50`; the release SBOM matches `D59BB040B3909103E9E19D1ECD6B46860FCA574ACC577043F255EB473CDEFAF5`.
- Extraction rejected rooted/parent-traversal entries before unpacking. The retained Lowbeam manifest pins all 23 runtime files; the executable hash is `AB71BD04D83F9E9903195C0C5C797F86B4E26E0A9A5EDC1E22A2AB5AB5DF26A2`.
- The executable reports `video-compare 20261004-osaka`. A bounded local proof opened an external window titled `foundation-12s.mp4  |  foundation-12s-downscaled.mp4`, synchronized a 12.000-second 1280×720 original with a 12.010-second 640×360 derivative, and exited cleanly.
- Both proof inputs lacked explicit color-space/range metadata. video-compare warned that it assumed limited-range Rec.709; Lowbeam must surface such warnings and any chosen time shift rather than imply color/timing certainty.
- The adapter uses argument-list process launch, disables automatic option-file loading, fits to the usable display, enables looped review, preserves exact source/result paths and supports a bounded explicit time shift. It opens a real external comparison window and will be labeled that way in the later in-app journey.

## Similar-video review qualification 2026-11-06

- Selected upstream: fixed Video Duplicate Finder CLI release `v4.1.1`, version output `4.1.1+21ec967e2e108bb9a2f09f937be000fb1e2c3615`: https://github.com/0x90d/videoduplicatefinder/releases/tag/v4.1.1
- The 15,747,686-byte Windows x64 CLI archive matches GitHub's published SHA-256 `8ACF6FDE3B357F69B379B7A92398BD1A2655260DFFB5DB116A776EBBD0DCF022`. The tagged AGPL-3.0 license and all five extracted runtime files are retained and hash-pinned in the local component manifest.
- Current upstream documentation confirms classic visual matching, optional audio-fingerprint partial-clip detection, optional local neural image matching, a headless CLI and explicit delete modes. Lowbeam's admitted first route uses classic matching only and deliberately exposes none of the action/delete, audio-partial or AI flags: https://github.com/0x90d/videoduplicatefinder/blob/v4.1.1/README.md
- The adapter selects one to sixteen explicit local folders, caps both media-read and matching workers at one, uses the admitted FFmpeg path without changing global PATH, writes JSON and the scan database into a unique Lowbeam job, enforces an eight-hour safety bound, and kills the owned process tree on cancellation.
- A four-file proof found one review group containing the 1280×720 original, an intentional restored copy and a 640×360 alternate edit at 99.80087% reported similarity. An unrelated 8-second file was not grouped. All input paths, lengths and SHA-256 hashes remained unchanged.
- The first real adapter run exposed that a nonexistent `--db` directory caused VDF to fall back beside its executable. Lowbeam now creates the job database directory before launch; rerun evidence places `ScannedFiles.db` in the job, captures the mutable path-bearing log into the job, and leaves the component runtime clean.
- Cancellation proof passes: a cancelled scan terminates its process tree and removes the exact owned partial job. Successful jobs are retained for review. Lowbeam never chooses a file to delete, move or consolidate.

## NVEncC enhanced-preview qualification 2026-11-06

- Selected upstream: official NVEncC `9.40` x64 release, published 2026-10-31. GitHub's release asset metadata supplies SHA-256 `CE116F1145E336F66BC3196D0121D0684A28972CA0461BECFD9EBE1873A74F41` for the 244,221,309-byte Windows archive: https://github.com/rigaya/NVEnc/releases/tag/9.40
- Archive entry paths were checked for rooted/parent traversal before extraction. The tagged `NVEnc_license.txt`, archive and generated Lowbeam manifest are retained with all 27 effective runtime files. `NVEncC64.exe` hashes to `A3758A01B3B323A1026B61141C7B6B1ABD928E47F12F0A94A20B170481ECE41A` and reports `NVEncC (x64) 9.40 (r4221)`.
- Bounded read-only diagnostics identify the RTX 4070 SUPER, driver 616.92 and available H.264/HEVC/AV1 encode routes. The admitted preset uses only the self-contained standard package; no optional model archive, installer, global PATH change or dependency repair was needed.
- Actual help output confirms the selected quality/QVBR controls, unsharp filter parameters, audio/chapter/metadata copy, VFR timing and automatic color signaling. Upstream's current option reference is retained as the command boundary: https://github.com/rigaya/NVEnc/blob/9.40/NVEncC_Options.en.md
- The first real attempt proved that generic `--data-copy` plus `--chapter-copy` is not safe for an MP4 whose chapter representation appears as `bin_data`; the muxer rejected the header. Lowbeam preserves that failed artifact as evidence and deliberately admits chapter copy without opaque data passthrough.
- The corrected 12-second H.264/AAC proof encoded successfully on the RTX 4070 SUPER to a new MP4. Source and result both report 0.000-second start and 12.000-second video/audio duration, limited-range BT.709 primaries/transfer/matrix, chapters `Opening` at 0–6 seconds and `Second half` at 6–12 seconds, plus matching user title/comment metadata. A full video/audio decode check exits successfully.
- AAC remuxing normalized away the source's negative encoder-priming packet. Compressed packet hashes therefore differ even though visible start, duration, sample rate/channels and decode validation pass; Lowbeam records this instead of claiming byte-identical audio.
- `NvencEnhancedCopyService` creates a unique owned job, limits the first preset to 1–60 seconds, refuses source overwrite and existing outputs, uses argument-list launch, kills the owned process tree on cancellation, validates duration/audio/color/user metadata with the admitted local ffprobe runtime and exposes no UI control yet.

## Research provenance

The four user-supplied DOCX files are preserved without modification in `docs/research/`. Their acquisition date, byte length, and SHA-256 hash are recorded in `manifests/components.lock.json`. Two same-title reports are byte-identical and are retained as separate supplied artifacts for provenance.

Research recommendations are not approved dependencies. Consequential claims must be rechecked against current upstream documentation and the selected local build before implementation.

