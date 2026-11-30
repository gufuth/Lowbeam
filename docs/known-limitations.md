# Known Limitations

- PotPlayer is proprietary and its community control boundary is not a supported versioned API.
- Full current-media path readback is not available through the attempted callback route on the pinned build. Window titles are insufficient as a full-path identity source.
- The installed license permits non-commercial playback use. Commercial use requires permission from the copyright owner; commercial distribution is therefore outside the current admitted scope.
- The two launcher executables do not behave interchangeably. `PotPlayerMini64.exe /current` created a second instance in local testing.
- Clean launch with an owned media path is verified, but retargeting an already-running instance is not admitted without full-path readback.
- HDR capability, physical display topology, audio endpoint formats, and channel capabilities remain unverified.
- The private `.dsf` is derived from the owner's proprietary installed skin and is never redistributable. Its personal LocalAppData deployment/repair route is now repeatable; a from-scratch commercial asset set is intentionally outside scope.
- Up Next is intentionally Lowbeam-owned. PotPlayer does not expose qualified queue readback on current evidence, so external edits to PotPlayer's own playlist are not mirrored and the UI never labels them synchronized.
- The WPF workbench is a separate honest control surface. It does not embed, capture, reparent, or fake PotPlayer's video window.
- Windows app-control verified native skin selection once, then a later workbench bind hit an approval-dialog timeout. The WPF layout and populated queue are therefore covered by deterministic render previews plus persistence round trips.
- The newly installed purpose-built Lowbeam viewer is structurally admitted and launches through the exact private runtime, but the current desktop bridge enumerates PotPlayer's custom window and then refuses to bind it with an internal owner-mismatch error. Literal rendering, screenshots and native-control clicks remain pending; structural admission is not treated as visual proof.
- Hard-to-hear speech now has a bounded original-versus-relaxed selected-range workflow, but deterministic tests establish ownership, arguments, timing and retention—not acoustic truth. Quiet/noisy multilingual and silence fixtures still need human comparison for both missed and invented speech; mixed-language Auto-detect must not be treated as proven segment-level recognition.

