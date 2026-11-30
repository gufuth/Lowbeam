# Compatibility

## Current matrix

| Area | Selected candidate | Evidence state | Result |
| --- | --- | --- | --- |
| Operating system | Windows 11 Pro x64 build 26200 | Locally inventoried | Available |
| Workbench runtime | .NET 10 LTS WPF, SDK 10.0.403 | Installed, pinned, built locally | Available and locally verified |
| Playback engine | PotPlayer 26.10.21.0 x64 | Installed, signed, hashed, locally exercised | Available; pinned pending regression qualification |
| Video renderer | PotPlayer built-in Direct3D 11 | Pinned package evidence plus exact live combo/INI readback after restart | Selected and locally verified |
| Media inspection | Hash-pinned local ffprobe | Complete FFmpeg runtime manifest plus scene/transcript/NVEncC output proofs | Available and locally verified |
| Persistent storage | SQLite | CLI found; library choice pending | Planned |
| GPU | RTX 4070 SUPER, driver 616.92 | Locally re-probed through bounded `nvidia-smi` diagnostic | RTX route available; private VSR configuration verified; active processing not confirmed |
| RTX Video Super Resolution | PotPlayer built-in D3D11 GPU Super Resolution | Exact package markers, live control inventory, private INI readback and restart proof | Available and configured; active processing not confirmed |
| RTX Video HDR | PotPlayer built-in D3D11 RTX Video HDR | Exact pinned-package markers plus local RTX GPU probe | Route available; display eligibility/configuration/activity not verified |
| Original/result comparison | pixop/video-compare 20261004-osaka Windows x86-64 | Immutable GitHub release, published archive/SBOM digests, exact-file manifest, local executable/window proof | Runtime and adapter qualified; Lowbeam UI journey pending |
| Similar-video review | Video Duplicate Finder CLI 4.1.1 Windows x64 | Fixed tagged release, published archive digest, exact-file manifest, local scan/cancel/result proof | Classic review-only backend qualified; audio/AI modes and in-app review UI pending |
| Enhanced preview | NVEncC 9.40 Windows x64 | Fixed official release, published archive digest, tagged license notices, exact 27-file manifest, local RTX encode and ffprobe validation | Bounded H.264 preview backend qualified; in-app export journey pending |
| Displays and HDR | Samsung plus virtual display | Partial inventory | HDR not verified |
| Audio | Realtek, NVIDIA, USB, virtual endpoints | Partial inventory | Formats/channels not verified |

