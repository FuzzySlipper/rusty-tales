import assert from "node:assert/strict";
import { test } from "node:test";
import { convertFile } from "../../scripts/convert-voxel-saves.mjs";

const save = () => ({
  format: 2,
  sections: { features: { version: 2, state: { voxel_edits: { "m:vault": { "7,3,9": null, "7,5,9": null, "7,4,9": null, "8,4,9": "scorch", "7,7,9": null } } } } },
});

test("cuts become runs up each column, and the file keeps its frame", () => {
  const body = Buffer.from(JSON.stringify(save()));
  const head = Buffer.alloc(20);
  head.write("RSP2", "latin1");
  head.writeBigUInt64LE(5n, 4);
  head.writeBigUInt64LE(BigInt(body.length), 12);
  const now = convertFile(Buffer.concat([head, body]));
  assert.equal(now.readBigUInt64LE(4), 5n);
  assert.equal(Number(now.readBigUInt64LE(12)), now.length - 20);
  const features = JSON.parse(now.subarray(20).toString()).sections.features;
  assert.equal(features.version, 2);
  assert.equal(features.state.voxel_edits, undefined);
  assert.deepEqual(features.state.voxel_cuts["m:vault"], { "": [7, 9, 3, 3, 7, 9, 7, 1], scorch: [8, 9, 4, 1] });
});

test("a converted save is left as it is", () => {
  const once = convertFile(Buffer.from(JSON.stringify(save())));
  assert.equal(convertFile(once), null);
});
