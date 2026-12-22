# Release 0.1.0 replay fixture (rusty-goldbox #11939)

Everything under `modules/` and `transcripts/` was made by the
**unchanged tales-v0.1.0 release** (commit f02a508e, Engine pair
0.1.0-dev.9e661c4d5a47), installed with `scripts/install-tales.sh` into a
clean sandbox with no .NET SDK, Node.js, rusty or Tales source.
`ReleaseReplayTests` plays these packed modules on the current build and
requires the same transcripts. That is the N → N+1 check: a module made by a
released Tales keeps working, without recompiling its scripts. Saves aren't
part of it: until Tales has players they may be cut, so the test continues
from a save the current build makes.

Don't regenerate these files with a newer build. Doing so would turn the
check into a self-comparison. If an intended behaviour change makes the
replay differ, the change breaks what v0.1.0 authors shipped: say so in the
change, and keep the old answer or migrate it.

One difference is intended. Since #12117, scheduled work rolls dice keyed by what
it is and when it was due, so that steps, jumps and reloads agree. A fuse's
damage is therefore a different roll, and the test ignores those numbers. The
order, times, text and results still have to match.

One break is intended. Since #12106 scripts name characters by ID, and
`powder-fuse` names the party members it wounds. The pack is unchanged, and a
test checks that the current build refuses that line and says what to do. The
replays use `powder-fuse` built from `source/` with the one-word change that
[characters-by-id.md](../../../../docs/migrations/characters-by-id.md) asks
for (`member.name` to `member.id`), beside the original packs of the rest.

## What is here

- `modules/`: the packed `.rpak` files, as `tales workspace export` wrote them on v0.1.0.
  - `powder-rules`, `powder-art` (a `tactical-dungeon` kit ruleset and art).
  - `powder-fuse`, a reusable timed-explosive behavior extension. It packs
    `module.json`, `scripts/out/compiled.json` and `scripts/out/fuse.js`, and
    **no TypeScript**: its `.rusty-exclude` leaves out `scripts/*.ts`.
  - Two campaigns that attach it with different configs:
    - `powder` (powder kegs: `light`/`douse`, 3 s and 6 s fuses).
    - `mines`, written in a separate empty workspace from only the three
      packed dependencies above (mines and charges: `trip`/`disarm`,
      `prime`/`cut`, 1.5 s and 4 s fuses).
    - `mines` was made with v0.1.0's `tales module new`, which wrote no
      `.rusty-exclude`. Its pack therefore also carries its `.ts` and
      compiler metadata (`tales.d.ts`, `tsconfig.json`, `checked`). Later
      builds write the standard `.rusty-exclude`.
  - `powder-alarm`, a second extension packed without its TypeScript. It
    declares one exported **action**, `powder-alarm:sound`
    (`{ message: string, blasts: number }`, refused below one blast), and the
    query `soundings`. It was added after the review of #11939 asked for an
    exported action, made on the same unchanged v0.1.0 release. The other
    packs came out byte-identical.
  - `mines-drill`, a small campaign in the `mines` workspace. It found the
    action only with `tales module inspect deps/powder-alarm-0.1.0.rpak exports`
    (`transcripts/mines-drill/inspect-exports.txt` is what v0.1.0 printed).
    Its first draft passed `blast: 2`, and v0.1.0's typecheck refused it:
    "'blast' does not exist in type '{ readonly message: string; readonly
    blasts: number; }'. Did you mean to write 'blasts'?". It calls the
    action once successfully and once refused, then reads the count across
    a save.
- `scripts/<campaign>/`: the `tales play` scenario scripts. A `.a`/`.b` pair
  saves at the end of `.a`, and `.b` continues from that save.
  - `1-fuse-save`: save with a fuse half burnt; after loading it goes off exactly once.
  - `2-cancel-one`: two owners each hold a `"fuse"` tag; dousing one leaves
    the other burning across save and load.
  - `3-same-tick`: two fuses due on the same step; the first blast destroys
    the second owner, whose fuse never fires.
  - `4-clock-jump`: the campaign's own timers bracket a fuse, and a discrete
    `advance_time` jump fires all three in time order.
  - `5-area-carry`: a lit object carried into another area keeps its fuse
    across the move and a save, and goes off there.
  - `6-action-export` (`mines-drill`, seed 11): the exported action runs,
    refuses with its reason, and its module's state survives a save.
- `transcripts/<campaign>/`: what v0.1.0 printed for each script. On
  v0.1.0 the Linux and Windows releases printed the same.
- `source/`: the module sources the packs were made from, for reading.
  Only `powder-fuse` is loaded, for the change above.

Run headless on v0.1.0 (seed 7 for `powder`, 11 for `mines` and `mines-drill`):

```bash
tales play --campaign modules/powder-0.1.0.rpak --modules modules --seed 7 --script scripts/powder/3-same-tick.txt
```
