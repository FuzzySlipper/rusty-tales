# Packed modules of an outside author

Small modules that tales-v0.1.0 packed in a clean workspace, for the tests that
need packed dependencies nobody has the loose source of. #12109 unpacked them,
ran `scripts/convert-characters.mjs` and packed them again:

- `modules/`: the `.rpak` files. `powder-rules` and `powder-art` (a
  `tactical-dungeon` ruleset and art), `powder-fuse` (a timed-explosive behavior)
  and `powder-alarm` (an exported action), both packed without their TypeScript,
  and three campaigns that use them: `powder`, `mines` and `mines-drill`.
- `source/`: what they were packed from. The workspace tests build `mines` and
  `mines-drill` from here against the packs.
- `powder-alarm-exports.txt`: what `tales module inspect` prints for its exports.

The tests open, inspect, copy and pack these. They don't play them: `powder-fuse`
reads the party with `slice("party")`, which #12107 removed. Until then this folder
also held v0.1.0's transcripts, replayed as a compatibility check. #12104 pins a new
one when the character model is finished.
