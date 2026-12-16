import test from 'node:test';
import assert from 'node:assert/strict';

import {
  buildCorridorGeometry,
  isWallSetAsset,
  matchWallSetForAsset,
  mat4LookAt,
  mat4Multiply,
  mat4Perspective,
  normalizeRegions,
  parseWallSetRoute,
  regionToUvRect,
} from '../../src/RustyTales.Cli/Workbench/plugin/wall-set-corridor-math.mjs';

const W6_CASTLE_REGIONS = {
  wall: [0, 0, 128, 128],
  door: [128, 0, 128, 128],
  floor: [256, 0, 128, 128],
  ceiling: [384, 0, 128, 128],
};

test('normalizeRegions accepts both [x,y,w,h] tuples and {x,y,w,h}/{x,y,width,height} objects', () => {
  const fromTuples = normalizeRegions(W6_CASTLE_REGIONS);
  assert.deepEqual(fromTuples.wall, { x: 0, y: 0, w: 128, h: 128 });
  assert.deepEqual(fromTuples.door, { x: 128, y: 0, w: 128, h: 128 });
  assert.deepEqual(fromTuples.floor, { x: 256, y: 0, w: 128, h: 128 });
  assert.deepEqual(fromTuples.ceiling, { x: 384, y: 0, w: 128, h: 128 });

  const fromObjects = normalizeRegions({
    wall: { x: 0, y: 0, w: 64, h: 64 },
    floor: { x: 64, y: 0, width: 64, height: 64 },
    bad: [0, 0, 0, 10],
  });
  assert.deepEqual(fromObjects, {
    wall: { x: 0, y: 0, w: 64, h: 64 },
    floor: { x: 64, y: 0, w: 64, h: 64 },
  });
});

test('isWallSetAsset recognizes wall_set image definitions and rejects plain sprites/portraits', () => {
  assert.equal(isWallSetAsset({ regions: W6_CASTLE_REGIONS }), true);
  assert.equal(isWallSetAsset({ regions: { wall: [0, 0, 64, 64], floor: [64, 0, 64, 64] } }), true);
  assert.equal(isWallSetAsset({ regions: { wall: [0, 0, 64, 64] } }), false);
  assert.equal(isWallSetAsset({ regions: { idle: [0, 0, 32, 32] } }), false);
  assert.equal(isWallSetAsset({}), false);
});

test('regionToUvRect computes exact unsmoothed pixel-edge UV coordinates for 512x128 wall strip', () => {
  const norm = normalizeRegions(W6_CASTLE_REGIONS);
  assert.deepEqual(regionToUvRect(norm.wall, 512, 128), [0, 0, 0.25, 1]);
  assert.deepEqual(regionToUvRect(norm.door, 512, 128), [0.25, 0, 0.5, 1]);
  assert.deepEqual(regionToUvRect(norm.floor, 512, 128), [0.5, 0, 0.75, 1]);
  assert.deepEqual(regionToUvRect(norm.ceiling, 512, 128), [0.75, 0, 1, 1]);
});

test('buildCorridorGeometry builds crisp 1x1 panels, door modes, and seam wireframe lines', () => {
  const geom = buildCorridorGeometry({
    regions: W6_CASTLE_REGIONS,
    texWidth: 512,
    texHeight: 128,
    length: 3,
    cellSize: 2.0,
    doorMode: 'end',
  });

  // 3 cells * 4 surfaces (left wall, right wall, floor, ceiling) + 1 far end wall = 13 panels.
  assert.equal(geom.panels.length, 13);
  assert.equal(geom.positions.length, 13 * 4 * 3);
  assert.equal(geom.uvs.length, 13 * 4 * 2);
  assert.equal(geom.indices.length, 13 * 6);
  // 4 border line segments (8 vertices * 3 floats) per panel for the tile seam grid.
  assert.equal(geom.seamLines.length, 13 * 8 * 3);
  // 1 diagonal line (2 vertices * 3 floats) per panel for wireframe mode.
  assert.equal(geom.diagLines.length, 13 * 2 * 3);

  const counts = geom.panels.reduce((acc, p) => {
    acc[p.surface] = (acc[p.surface] || 0) + 1;
    return acc;
  }, {});
  assert.deepEqual(counts, { wall: 6, floor: 3, ceiling: 3, door: 1 });

  // End-wall door quad is the last panel and must sample the door UV slice [0.25..0.5, 0..1].
  const endPanelBase = geom.panels[geom.panels.length - 1].baseVertex;
  assert.equal(geom.uvs[endPanelBase * 2 + 0], 0.25);
  assert.equal(geom.uvs[endPanelBase * 2 + 1], 1);
  assert.equal(geom.uvs[(endPanelBase + 2) * 2 + 0], 0.5);
  assert.equal(geom.uvs[(endPanelBase + 2) * 2 + 1], 0);

  // 'both' door mode puts one door on the middle right wall and one on the far end wall.
  const both = buildCorridorGeometry({
    regions: W6_CASTLE_REGIONS,
    texWidth: 512,
    texHeight: 128,
    length: 3,
    doorMode: 'both',
  });
  assert.equal(both.panels.filter((p) => p.surface === 'door').length, 2);

  // 'none' door mode renders pure walls on every wall face.
  const none = buildCorridorGeometry({
    regions: W6_CASTLE_REGIONS,
    texWidth: 512,
    texHeight: 128,
    length: 3,
    doorMode: 'none',
  });
  assert.equal(none.panels.filter((p) => p.surface === 'door').length, 0);
});

test('camera matrix helpers produce finite perspective * lookAt MVP transforms', () => {
  const proj = mat4Perspective((64 * Math.PI) / 180, 16 / 9, 0.05, 60);
  const view = mat4LookAt([0, 1, 0.3], [0, 1, -2.8], [0, 1, 0]);
  const mvp = mat4Multiply(proj, view);
  assert.equal(mvp.length, 16);
  for (const v of mvp) {
    assert.equal(Number.isFinite(v), true);
  }
});

test('parseWallSetRoute parses /wall-sets and encoded wallSet IDs', () => {
  assert.deepEqual(parseWallSetRoute(''), { isWallSets: false, wallSetId: '' });
  assert.deepEqual(parseWallSetRoute('/playtest'), { isWallSets: false, wallSetId: '' });
  assert.deepEqual(parseWallSetRoute('/wall-sets'), { isWallSets: true, wallSetId: '' });
  assert.deepEqual(parseWallSetRoute('/wall-sets/wiz6-art%3Aw6_castle'), {
    isWallSets: true,
    wallSetId: 'wiz6-art:w6_castle',
  });
});

test('matchWallSetForAsset resolves Dungeon Wall Sets catalog items by path or stem', () => {
  const catalog = [
    { id: 'w6_castle', qualifiedId: 'wiz6-art:w6_castle', moduleId: 'wiz6-art', file: 'walls/w6_castle.png' },
    { id: 'w6_dungeon', qualifiedId: 'wiz6-art:w6_dungeon', moduleId: 'wiz6-art', file: 'walls/w6_dungeon.png' },
  ];

  // Matches by relative runtime path from Asset Studio catalog ("modules/wiz6-art/walls/w6_castle.png").
  const byPath = matchWallSetForAsset(catalog, {
    id: 'walls/w6_castle.png',
    name: 'w6_castle.png',
    category: 'walls',
    path: 'modules/wiz6-art/walls/w6_castle.png',
  });
  assert.equal(byPath?.qualifiedId, 'wiz6-art:w6_castle');

  // Matches by stem if path differs.
  const byStem = matchWallSetForAsset(catalog, {
    id: 'w6_dungeon',
    name: 'w6_dungeon.png',
    category: 'walls',
    path: 'other/w6_dungeon.png',
  });
  assert.equal(byStem?.qualifiedId, 'wiz6-art:w6_dungeon');

  // Does not match portraits or sprites.
  assert.equal(
    matchWallSetForAsset(catalog, {
      id: 'portraits/knight.png',
      name: 'knight.png',
      category: 'portraits',
      path: 'modules/wiz6-art/portraits/knight.png',
    }),
    null,
  );
});
