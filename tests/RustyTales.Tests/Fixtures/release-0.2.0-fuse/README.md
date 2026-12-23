# Replay and save fixture from `tales-v0.2.0`

Packed modules, scenario scripts, recorded transcripts and saves produced by the
published **`tales-v0.2.0`** release (`rusty-tales-0.2.0-linux-x64.tar.gz`,
built from `c493e07a`) — the first release after the unified character model
(`docs/characters.md`) — in a clean workspace (#12155).

- `modules/`: seven `.rpak` packs built and validated by `tales-v0.2.0`
  (`powder-rules`, `powder-art`, `powder-fuse`, `powder-alarm`, `powder`,
  `mines`, `mines-drill`), carrying compiled `scripts/out/*.js` and
  `scripts/out/compiled.json` (`"tales": "0.2.0"`) with no `.ts` sources.
- `scripts/`: the eleven command scenarios (`powder`, `mines`, `mines-drill`).
- `transcripts/`: exact transcripts recorded by `tales-v0.2.0 play` against
  `modules/`, plus `mines-drill/inspect-exports.txt`.
- `saves/`: seven save files recorded by `tales-v0.2.0 play --save` at the
  midpoint of every split scenario (`1-fuse-save`, `2-cancel-one`,
  `5-area-carry`, `6-action-export`).

`tests/RustyTales.Tests/ReleaseReplayTests.cs` replays these `tales-v0.2.0`
packs, loads the pinned `tales-v0.2.0` saves directly to continue play, and
inspects the TypeScript-free packs. Any later change that breaks either replay
or loading a `tales-v0.2.0` save fails that test.
