# Hard-to-hear acoustic evaluation

Updated: 2026-11-07

## Scope

This is a bounded synthetic fixture run of the admitted local whisper.cpp 1.9.5 CUDA worker with the multilingual small model. The fixtures are generated locally from installed English, Spanish and French Windows voices; no private recording or external media is used.

This run does not qualify all difficult speech. Synthetic voices do not cover varied speakers, accents, rooms, microphones, compression damage, overlapping speakers or natural code-switching.

## Reproduction

```powershell
./scripts/generate-speech-fixtures.ps1
dotnet run --project tests/PotPlayerStudio.AcceptanceTests -c Release --no-build -- --verify-hard-to-hear-matrix ./artifacts/speech-fixtures/manifest.json ./artifacts/speech-fixtures/evaluation.json
```

Each selected range is transcribed first with the ordinary settings and then with the existing range-scoped relaxed no-speech threshold. Both alternatives use the original extracted audio and are compared against the known spoken text. The report records substitutions, deletions and insertions rather than presenting an accuracy percentage in the product.

## Results

| Fixture | Ordinary pass | Relaxed alternative | Assessment |
| --- | --- | --- | --- |
| Quiet clean English, 3.5% amplitude | Exact, 8/8 words | Exact, 8/8 words | Passed this synthetic example |
| Muffled English | Exact, 8/8 words | Exact, 8/8 words | Passed this synthetic example |
| English under pink noise | `glowing` became `blowing` | Same substitution | Real speech retained; literal words not fully correct |
| Explicit English | Exact, 8/8 words | Exact, 8/8 words | Passed this synthetic example |
| Explicit Spanish | Exact, 9/9 words | Exact, 9/9 words | Passed this synthetic example |
| Explicit French | Exact, 9/9 words | Exact, 9/9 words | Passed this synthetic example |
| English → Spanish → French, Auto | 15 deletions and 4 substitutions; only a distorted French segment remained | Same failure | Failed; recording-wide Auto cannot be assumed to handle language changes |
| Digital silence | Invented `you` | Invented `you` | Failed negative control |
| Pink noise only | Invalid text is now converted to unclear/inaudible | Invented non-lexical text | Ordinary failure handling passed; relaxed negative control failed |

## Product consequences

- Keep original and relaxed alternatives explicitly unconfirmed. More words never win automatically.
- Never auto-load a hard-to-hear result into the working transcript. Replay and deliberate selection remain required.
- Invalid or unreadable worker output becomes `[unclear or inaudible]` instead of crashing or forcing text. This boundary is covered by the 53rd deterministic acceptance check.
- Do not claim whole-record Auto handles language changes. The next implementation must use range-specific language review or a separately tested segment-level strategy.
- Editing, explicit unclear/inaudible marking and non-overwriting SRT export are now implemented. Silence/noise hallucinations make those required safety controls, not optional polish.
- Retain real-speaker acoustic qualification as pending. This synthetic matrix is useful regression evidence, not a universal recognition claim.
