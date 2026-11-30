# Control Contracts

Pinned player package: PotPlayer 26.10.21.0 x64 from the verified WinGet manifest.

Evidence seed: the community `PotPlayerControl` repository and its `InternalSimpleCmd.h`. The repository exposes no visible license, so it is not a code dependency and no source implementation is copied. Message numbers are admitted only after local behavioral verification on the pinned player build.

| Action or state | Mechanism | Readback | Persistence | Failure behavior | Status |
| --- | --- | --- | --- | --- | --- |
| Identify process | Enumerate `PotPlayer64` and `PotPlayerMini64`; verify executable path, embedded signer, window handle, and class | Process path/hash, Kakao signer subject, class `PotPlayer64` | None | No candidate, ambiguous candidates, unverified path/window, and unresponsive window are separate results | Locally verified |
| Responsiveness | `SendMessageTimeout(WM_NULL)` with 50-5000 ms bound | API delivery result | None | Returns unresponsive without hanging the caller | Locally verified |
| Volume | `WM_USER`, getter `0x5000` | Integer 0-100 | Player-owned | Null on timeout | Locally verified at 100 |
| Duration | `WM_USER`, getter `0x5002` | Milliseconds | Media-owned | Zero with no media; null on timeout | Locally verified at 11,989 ms |
| Playback position | `WM_USER`, getter `0x5004` | Milliseconds | Player-owned | Null on timeout | Locally verified during play, pause, and 4,000 ms seek |
| Secondary progress-time getter | `WM_USER`, getter `0x5003` | Raw milliseconds | Unknown | Remained at 11,989 ms while the live position changed; do not expose as position | Implemented but unverified |
| Play status | `WM_USER`, getter `0x5006` | `-1` no media, `0` stopped after EOF, `1` paused, `2` running | Player-owned | Unknown numeric values remain `unknown` | Locally verified for no-media, stopped, paused, and running states |
| Mute | `WM_USER`, getter `0x5011` | `0` false, `1` true | Player-owned | Other values remain unknown | Locally verified at false |
| Speed | `WM_USER`, getter `0x5015` | Raw thousandths; 1000 = 1.0x | Player-owned | Null on timeout | Locally verified at 1.0x |
| Video dimensions | `WM_USER`, getters `0x6030` and `0x6031` | Width and height | Media-owned | Zero when unavailable | Locally verified at 1280 x 720 |
| Video FPS | `WM_USER`, getter `0x6032` | Raw thousandths | Media-owned | Zero when unavailable | Locally verified at 30 fps |
| Current media full path | Community header suggests `0x6020` plus `WM_COPYDATA` callback | No payload received with message-only or hidden top-level bounded receivers | Unknown | Do not infer full path from title; retain owned-open path and flag external changes unknown | Unsupported on current evidence |
| Clean-launch media | Start `PotPlayerMini64.exe` with one owned full path and retain the returned process ID | PID-targeted duration, position, play status, dimensions, and FPS; full-path callback unavailable | Controller owns requested path; player owns playback | Fail if the launched PID cannot be uniquely verified or technical metadata does not become available within a bound | Locally verified with a 60-second fixture |
| Launch-time position | Documented `/seek=seconds` on an owned `/new` launch | PID-targeted position getter `0x5004` | Workbench-owned recovery record | Report position restored only within a disclosed three-second keyframe tolerance; retain strict tolerance for ordinary interactive seek | Locally verified for paused and playing cold recovery |
| Workbench restart recovery | Atomically persist PID/start time, owned paths, position and transport state under LocalAppData | Exact PID/start time plus owned filename and numeric state | Workbench-owned JSON schema 1 | Warm reconnect only on exact process identity; cold resume starts a new verified process; missing media exposes no false action | Locally verified |
| Subtitle on clean launch | Installed command-line route `/sub=path` with an owned local subtitle path | No qualified subtitle-active readback | Workbench retains requested path only | Label as requested, not verified; never claim active subtitle without new evidence | Implemented but unverified |
| Retarget running instance | Installed command-line forms including `/current` | Full-path callback unavailable; title is insufficient | Unknown | Do not claim success or mutate owned identity without a qualified readback route | Unsupported on current evidence |
| Lowbeam-owned Up Next | Workbench retains ordered owned paths; Play Next uses the verified clean-launch contract | Queue file round trip plus launch PID/media verification | Workbench-owned atomic JSON schema 1 | Keep the entry unless the replacement media launch is verified; never delete source media | Locally verified |
| Add or insert queue item | Installed `CmdLine64.txt` documents `/add` and `/insert` | Queue readback unavailable | Player-owned | Do not display synchronized queue until a readback route is qualified | Planned |

## Instance-targeting finding

Launching `PotPlayerMini64.exe` with `/current` while `PotPlayer64.exe` was running created a second visible player instance on this installation. The probe correctly returned `ambiguous` and did not select either process. A clean launch of `PotPlayerMini64.exe` with one owned media path is admitted only when the returned process ID is retained and verified. Future control calls must bind to that verified process ID/window handle rather than a title search.

