// Pure math & geometry helpers for the Rusty Tales 3D Wall-Set Corridor Preview.
// Zero DOM/WebGL dependencies so all region, UV, camera, and corridor seam math
// can be verified directly under Node's test runner.

export const REQUIRED_WALL_SET_SURFACES = ['wall', 'door', 'floor', 'ceiling'];

/**
 * Normalize a wall_set `regions` map accepting either `[x, y, w, h]` tuples or
 * `{ x, y, w, h }` / `{ x, y, width, height }` objects.
 */
export function normalizeRegions(rawRegions) {
  const normalized = {};
  if (!rawRegions || typeof rawRegions !== 'object') {
    return normalized;
  }

  for (const [key, val] of Object.entries(rawRegions)) {
    if (Array.isArray(val) && val.length >= 4) {
      const [x, y, w, h] = val.map((n) => Number(n));
      if (Number.isFinite(x) && Number.isFinite(y) && Number.isFinite(w) && Number.isFinite(h) && w > 0 && h > 0) {
        normalized[key] = { x, y, w, h };
      }
    } else if (val && typeof val === 'object') {
      const x = Number(val.x);
      const y = Number(val.y);
      const w = Number(val.w ?? val.width);
      const h = Number(val.h ?? val.height);
      if (Number.isFinite(x) && Number.isFinite(y) && Number.isFinite(w) && Number.isFinite(h) && w > 0 && h > 0) {
        normalized[key] = { x, y, w, h };
      }
    }
  }

  return normalized;
}

/**
 * Convert a pixel region `{ x, y, w, h }` in an image of size `(texWidth, texHeight)`
 * to `[u0, v0, u1, v1]` in top-left image UV space (v=0 at top, v=1 at bottom).
 * `insetPx` defaults to 0 so NEAREST sampling exposes real edge/bleed/seam defects.
 */
export function regionToUvRect(region, texWidth, texHeight, insetPx = 0) {
  const tw = Math.max(1, Number(texWidth) || 1);
  const th = Math.max(1, Number(texHeight) || 1);
  if (!region) {
    return [0, 0, 1, 1];
  }

  const inset = Math.max(0, Number(insetPx) || 0);
  const u0 = (region.x + inset) / tw;
  const v0 = (region.y + inset) / th;
  const u1 = (region.x + region.w - inset) / tw;
  const v1 = (region.y + region.h - inset) / th;
  return [u0, v0, u1, v1];
}

/**
 * Check whether an asset / catalog entry looks like a wall_set definition.
 */
export function isWallSetAsset(entry) {
  if (!entry || typeof entry !== 'object') return false;
  const regions = normalizeRegions(entry.regions);
  return Boolean(regions.wall && (regions.door || regions.floor || regions.ceiling));
}

/**
 * Parse a plugin sub-route such as `"/wall-sets"` or `"/wall-sets/wiz6-art%3Aw6_castle"`.
 * Returns `{ isWallSets: boolean, wallSetId: string }`.
 */
export function parseWallSetRoute(route) {
  const raw = String(route ?? '').trim();
  if (!raw) return { isWallSets: false, wallSetId: '' };
  const cleaned = raw.replace(/^#+/, '').replace(/^\/+/, '');
  if (cleaned === 'wall-sets' || cleaned === 'wall-set') {
    return { isWallSets: true, wallSetId: '' };
  }
  const match = cleaned.match(/^wall-sets?\/(.+)$/);
  if (!match) return { isWallSets: false, wallSetId: '' };
  try {
    return { isWallSets: true, wallSetId: decodeURIComponent(match[1]) };
  } catch {
    return { isWallSets: true, wallSetId: match[1] };
  }
}

/**
 * Match an Asset Studio catalog asset (`{ id, name, category, path }`) to a wall_set
 * returned by `/api/wall-sets`.
 */
export function matchWallSetForAsset(wallSets, asset) {
  if (!Array.isArray(wallSets) || wallSets.length === 0 || !asset || typeof asset !== 'object') {
    return null;
  }

  const normPath = String(asset.path || '').replaceAll('\\', '/').toLowerCase();
  const baseName = normPath.split('/').pop() || String(asset.name || '').toLowerCase();
  const stem = baseName.replace(/\.[^.]+$/, '');
  const assetId = String(asset.id || '').toLowerCase();
  const assetName = String(asset.name || '').toLowerCase();

  // 1. Exact relative-path suffix match (e.g. "modules/wiz6-art/walls/w6_castle.png" ends with "walls/w6_castle.png").
  if (normPath) {
    const byPath = wallSets.find((w) => {
      const wf = String(w.file || '').replaceAll('\\', '/').toLowerCase();
      if (!wf) return false;
      const modPrefix = w.moduleId ? `${String(w.moduleId).toLowerCase()}/${wf}` : '';
      return normPath === wf || (modPrefix && normPath.endsWith(`/${modPrefix}`)) || normPath.endsWith(`/${wf}`);
    });
    if (byPath) return byPath;
  }

  // 2. Qualified ID or local ID match against asset id, filename stem, or name.
  return (
    wallSets.find((w) => {
      const qid = String(w.qualifiedId || '').toLowerCase();
      const wid = String(w.id || '').toLowerCase();
      return (
        (qid && (assetId === qid || assetName === qid)) ||
        (wid && (stem === wid || assetId === wid || assetId.endsWith(`:${wid}`) || assetId.endsWith(`/${wid}`)))
      );
    }) || null
  );
}

/**
 * Build a 3D corridor mesh + tile-seam wireframe lines for inspecting wall_set textures.
 *
 * Coordinate system (right-handed, Y up):
 * - Corridor runs along -Z from z = 0 (near entrance) to z = -length * cellSize (far end).
 * - X spans [-cellSize/2, +cellSize/2] (left wall at -half, right wall at +half).
 * - Y spans [0, cellSize] (floor at 0, ceiling at cellSize).
 *
 * Each panel is a single 1x1 cell quad mapped directly to its atlas region so every
 * repeating edge, floor/wall junction, and wall/door seam is visible at 1:1 texel scale.
 */
export function buildCorridorGeometry({
  regions,
  texWidth,
  texHeight,
  length = 3,
  cellSize = 2.0,
  doorMode = 'end', // 'end' | 'side' | 'both' | 'none'
  insetPx = 0,
}) {
  const norm = normalizeRegions(regions);
  const wallUv = regionToUvRect(norm.wall, texWidth, texHeight, insetPx);
  const doorUv = regionToUvRect(norm.door ?? norm.wall, texWidth, texHeight, insetPx);
  const floorUv = regionToUvRect(norm.floor ?? norm.wall, texWidth, texHeight, insetPx);
  const ceilingUv = regionToUvRect(norm.ceiling ?? norm.floor ?? norm.wall, texWidth, texHeight, insetPx);

  const cells = Math.max(1, Math.min(8, Math.round(Number(length) || 3)));
  const half = cellSize * 0.5;
  const h = cellSize;

  const positions = [];
  const normals = [];
  const uvs = [];
  const indices = [];
  const seamLines = [];
  const diagLines = [];
  const panels = [];

  const pushQuad = (surface, p0, p1, p2, p3, n, uvRect) => {
    const base = positions.length / 3;
    const [u0, v0, u1, v1] = uvRect;
    // p0=bottom-left, p1=bottom-right, p2=top-right, p3=top-left (in panel's visible orientation)
    positions.push(...p0, ...p1, ...p2, ...p3);
    normals.push(...n, ...n, ...n, ...n);
    // Top-left image coordinates: v0 is top edge, v1 is bottom edge.
    uvs.push(u0, v1, u1, v1, u1, v0, u0, v0);
    indices.push(base, base + 1, base + 2, base, base + 2, base + 3);
    panels.push({ surface, baseVertex: base });

    // Slightly inset wireframe along normal to eliminate Z-fighting against textured quads.
    const eps = 0.004;
    const off = (p) => [p[0] + n[0] * eps, p[1] + n[1] * eps, p[2] + n[2] * eps];
    const q0 = off(p0);
    const q1 = off(p1);
    const q2 = off(p2);
    const q3 = off(p3);
    seamLines.push(...q0, ...q1, ...q1, ...q2, ...q2, ...q3, ...q3, ...q0);
    diagLines.push(...q0, ...q2);
  };

  const sideDoorCell = Math.floor(cells / 2);

  for (let i = 0; i < cells; i++) {
    const zNear = -i * cellSize;
    const zFar = -(i + 1) * cellSize;

    // Left wall (x = -half, facing +X). Left-to-right when looking at left wall is zNear -> zFar.
    pushQuad(
      'wall',
      [-half, 0, zNear],
      [-half, 0, zFar],
      [-half, h, zFar],
      [-half, h, zNear],
      [1, 0, 0],
      wallUv,
    );

    // Right wall (x = +half, facing -X). Optional side door on middle cell.
    const isSideDoor = (doorMode === 'side' || doorMode === 'both') && i === sideDoorCell;
    pushQuad(
      isSideDoor ? 'door' : 'wall',
      [half, 0, zFar],
      [half, 0, zNear],
      [half, h, zNear],
      [half, h, zFar],
      [-1, 0, 0],
      isSideDoor ? doorUv : wallUv,
    );

    // Floor (y = 0, facing +Y).
    pushQuad(
      'floor',
      [-half, 0, zNear],
      [half, 0, zNear],
      [half, 0, zFar],
      [-half, 0, zFar],
      [0, 1, 0],
      floorUv,
    );

    // Ceiling (y = h, facing -Y).
    pushQuad(
      'ceiling',
      [-half, h, zFar],
      [half, h, zFar],
      [half, h, zNear],
      [-half, h, zNear],
      [0, -1, 0],
      ceilingUv,
    );
  }

  // Far end wall (z = -cells * cellSize, facing +Z).
  const zEnd = -cells * cellSize;
  const endIsDoor = doorMode === 'end' || doorMode === 'both';
  pushQuad(
    endIsDoor ? 'door' : 'wall',
    [-half, 0, zEnd],
    [half, 0, zEnd],
    [half, h, zEnd],
    [-half, h, zEnd],
    [0, 0, 1],
    endIsDoor ? doorUv : wallUv,
  );

  return {
    positions: new Float32Array(positions),
    normals: new Float32Array(normals),
    uvs: new Float32Array(uvs),
    indices: new Uint16Array(indices),
    seamLines: new Float32Array(seamLines),
    diagLines: new Float32Array(diagLines),
    panels,
    cells,
    cellSize,
    zEnd,
  };
}

export function mat4Perspective(fovRad, aspect, near, far) {
  const f = 1.0 / Math.tan(fovRad * 0.5);
  const nf = 1.0 / (near - far);
  return new Float32Array([
    f / aspect, 0, 0, 0,
    0, f, 0, 0,
    0, 0, (far + near) * nf, -1,
    0, 0, 2 * far * near * nf, 0,
  ]);
}

export function mat4LookAt(eye, target, up) {
  let zx = eye[0] - target[0];
  let zy = eye[1] - target[1];
  let zz = eye[2] - target[2];
  let len = Math.hypot(zx, zy, zz) || 1;
  zx /= len; zy /= len; zz /= len;

  let xx = up[1] * zz - up[2] * zy;
  let xy = up[2] * zx - up[0] * zz;
  let xz = up[0] * zy - up[1] * zx;
  len = Math.hypot(xx, xy, xz) || 1;
  xx /= len; xy /= len; xz /= len;

  const yx = zy * xz - zz * xy;
  const yy = zz * xx - zx * xz;
  const yz = zx * xy - zy * xx;

  return new Float32Array([
    xx, yx, zx, 0,
    xy, yy, zy, 0,
    xz, yz, zz, 0,
    -(xx * eye[0] + xy * eye[1] + xz * eye[2]),
    -(yx * eye[0] + yy * eye[1] + yz * eye[2]),
    -(zx * eye[0] + zy * eye[1] + zz * eye[2]),
    1,
  ]);
}

export function mat4Multiply(a, b) {
  const out = new Float32Array(16);
  for (let col = 0; col < 4; col++) {
    const b0 = b[col * 4 + 0];
    const b1 = b[col * 4 + 1];
    const b2 = b[col * 4 + 2];
    const b3 = b[col * 4 + 3];
    out[col * 4 + 0] = a[0] * b0 + a[4] * b1 + a[8] * b2 + a[12] * b3;
    out[col * 4 + 1] = a[1] * b0 + a[5] * b1 + a[9] * b2 + a[13] * b3;
    out[col * 4 + 2] = a[2] * b0 + a[6] * b1 + a[10] * b2 + a[14] * b3;
    out[col * 4 + 3] = a[3] * b0 + a[7] * b1 + a[11] * b2 + a[15] * b3;
  }
  return out;
}
