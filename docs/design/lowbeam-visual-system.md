# Lowbeam Visual System

Updated: 2026-11-06

## Intent

Lowbeam should feel like a focused Windows instrument: calm, tactile, substantial, and legible in a dark room. Illumination indicates meaning; it is not decoration. The existing information architecture remains intact.

## Color jobs

| Role | Token | Job |
| --- | --- | --- |
| Canvas | `#0C1012` | Deepest application background and visual weight |
| Chrome | `#0A0E10` | Title bar, rail, and fixed application structure |
| Surface | `#151A1C` | Primary cards and verified information regions |
| Raised surface | `#1B2123` | Controls and layers that sit above a surface |
| Primary amber | `#C9976B` | The action the user is most likely to take next |
| Continuity amber | `#D9A36F` | Elapsed time, resume, owned-session continuity, and selected playback intent |
| Cool support | `#738997` | Technical verification, private-runtime identity, and local-build context |
| Warm off-white | `#F0EEE8` | Primary content and high-value labels |
| Muted text | `#A6ABAA` | Supporting information |
| Dim text | `#737B7C` | Inactive and low-priority information |

Amber never means a warning by itself. Cool support never means a primary action. Disabled controls remain neutral so they cannot masquerade as available actions.

## Tactility

- Cards use a restrained lower edge and an inner highlight to establish physical layering.
- Primary and secondary buttons have distinct hover, pressed, disabled, and keyboard-focus states.
- A press moves the content down by one logical pixel; it does not bounce or glow.
- Corner radii stay compact. Lowbeam avoids web-style pills except when a value is genuinely a small status chip.
- Motion should confirm state changes in roughly 120–180 ms and must not delay playback.

## Controlled illumination

- The timeline is the strongest illuminated signature because it represents progress through the media.
- The session rail brightens only when Lowbeam owns or restores the session.
- The large playback surface may carry one low-angle, low-opacity warm falloff. Broad atmospheric gradients are not used.
- Selected items receive a contained warm edge; the full screen does not wash into the accent color.

## Language and identity

- Product-facing identity is **Lowbeam**.
- The empty hero says **Ready for media** and explains the private, verified Lowbeam session.
- `PotPlayer` appears only where the actual playback engine or an integration limitation must be explained honestly.
- Internal executable names, storage folders, namespaces, and historical evidence can retain `PotPlayerStudio` until a deliberate migration is designed and tested.

## Compact and accessibility contract

- Minimum supported window size is 900 × 620 logical pixels.
- Primary actions, transport controls, title controls, and the active card must remain fully visible at that size.
- Every icon-only control has a plain-language tooltip and an automation name.
- Keyboard focus is always visible. Essential warnings are never tooltip-only.
- Lowbeam must remain understandable without color; text and control state carry the primary meaning.

## Current evidence

- `../../outputs/Lowbeam-before.png` preserves the pre-brief workbench.
- `../../outputs/Lowbeam-after.png` is a deterministic WPF render of the current implementation at the 900 × 620 logical-pixel minimum on the current 150% scale.
- The solution builds with zero warnings and errors.
- Compact rendering, playlist persistence rules, and private-runtime admission have automated coverage.
- A live visual click-through of the refreshed native player skin remains pending because visible desktop control is intentionally paused.
