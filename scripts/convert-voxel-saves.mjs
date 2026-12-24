// Converts saves written before voxel cuts were kept as runs: "voxel_edits" becomes "voxel_cuts".
// An unconverted save loads as well, without its cuts.
// Usage: node scripts/convert-voxel-saves.mjs SAVE...   Each file is replaced; the old one is kept beside it as SAVE.old.
import { copyFileSync, readFileSync, writeFileSync } from "node:fs";
import { pathToFileURL } from "node:url";

// The Engine's saved file: "RSP2", a revision and the body's length (both 64-bit), then the body.
const MAGIC = "RSP2";
const LENGTH_AT = 12;
const BODY_AT = 20;

/** { "x,y,z": surface or null } to { surface or "": [x, z, lowest y, how many upwards, ...] }. */
export function toRuns(voxels) {
  const bySurface = new Map();
  for (const [key, surface] of Object.entries(voxels)) {
    const [x, y, z] = key.split(",").map(Number);
    const name = surface ?? "";
    if (!bySurface.has(name)) bySurface.set(name, []);
    bySurface.get(name).push([x, z, y]);
  }
  const runs = {};
  for (const name of [...bySurface.keys()].sort()) {
    const numbers = [];
    for (const [x, z, y] of bySurface.get(name).sort((a, b) => a[0] - b[0] || a[1] - b[1] || a[2] - b[2])) {
      const last = numbers.length - 4;
      if (last >= 0 && numbers[last] === x && numbers[last + 1] === z && numbers[last + 2] + numbers[last + 3] === y) numbers[last + 3]++;
      else numbers.push(x, z, y, 1);
    }
    runs[name] = numbers;
  }
  return runs;
}

/** Converts a save's JSON in place; false when it has no cuts of the old form. */
export function convert(save) {
  const state = save.sections?.features?.state;
  if (!state?.voxel_edits) return false;
  state.voxel_cuts = Object.fromEntries(Object.entries(state.voxel_edits).map(([area, voxels]) => [area, toRuns(voxels)]));
  delete state.voxel_edits;
  return true;
}

export function convertFile(bytes) {
  const wrapped = bytes.subarray(0, MAGIC.length).toString("latin1") === MAGIC;
  const save = JSON.parse(bytes.subarray(wrapped ? BODY_AT : 0).toString("utf8"));
  if (!convert(save)) return null;
  const body = Buffer.from(JSON.stringify(save, null, 2));
  if (!wrapped) return body;
  const head = Buffer.from(bytes.subarray(0, BODY_AT));
  head.writeBigUInt64LE(BigInt(body.length), LENGTH_AT);
  return Buffer.concat([head, body]);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  for (const path of process.argv.slice(2)) {
    const converted = convertFile(readFileSync(path));
    if (converted) {
      copyFileSync(path, `${path}.old`);
      writeFileSync(path, converted);
    }
    console.log(`${path}: ${converted ? "converted" : "left as it is"}`);
  }
}
