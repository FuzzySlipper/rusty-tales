import { element, picture } from '../dom.js';
import { bar } from './members.js';

const SVG_NS = 'http://www.w3.org/2000/svg';

function svgElement(tag, attrs = {}, ...children) {
  const node = document.createElementNS(SVG_NS, tag);
  for (const [name, value] of Object.entries(attrs)) {
    if (value !== undefined && value !== null) {
      node.setAttribute(name, String(value));
    }
  }
  node.append(...children);
  return node;
}

/**
 * Resolves the FoW state ('u' unseen, 'e' explored, 'v' visible) of a map cell.
 * When fog is disabled, every in-bounds cell is treated as visible ('v').
 */
export function fogStateAt(mapFog, x, y, cols, rows) {
  if (x < 0 || y < 0 || x >= cols || y >= rows) {
    return 'u';
  }
  const fogEnabled = Boolean(mapFog?.enabled && Array.isArray(mapFog.rows) && mapFog.rows.length === rows);
  if (!fogEnabled) {
    return 'v';
  }
  const row = mapFog.rows[y];
  return typeof row === 'string' && x < row.length ? row[x] : 'u';
}

/**
 * Filters actors strictly to currently visible ('v') cells and groups them by "x,y",
 * in authored order.
 */
export function groupVisibleActorsByCell(actors, mapFog, cols, rows) {
  const groups = new Map();
  if (!Array.isArray(actors) || actors.length === 0) {
    return groups;
  }

  const originX = typeof mapFog?.originX === 'number' ? mapFog.originX : 0;
  const originY = typeof mapFog?.originY === 'number' ? mapFog.originY : 0;
  for (const actor of actors) {
    if (!actor || typeof actor.x !== 'number' || typeof actor.y !== 'number') {
      continue;
    }
    const lx = actor.x - originX;
    const ly = actor.y - originY;
    const fogState = fogStateAt(mapFog, lx, ly, cols, rows);
    if (fogState !== 'v' && !(actor.radar && fogState === 'e')) {
      continue;
    }
    const key = `${actor.x},${actor.y}`;
    let list = groups.get(key);
    if (!list) {
      list = [];
      groups.set(key, list);
    }
    list.push(actor);
  }

  return groups;
}

/**
 * Computes deterministic sub-cell icon boxes inside a minimap cell with a readability floor:
 * - 1 occupant: centered (~67% of cell)
 * - 2 occupants: side-by-side (~44% of cell)
 * - 3-4 occupants: 2x2 quadrants (~38% of cell — stops shrinking here)
 * - 5+ occupants: 3 quadrant icons + a "+N" overflow badge in the 4th quadrant
 */
export function layoutCellOccupants(occupants, cellX, cellY, cellSize = 24) {
  const count = Array.isArray(occupants) ? occupants.length : 0;
  if (count === 0) {
    return { slots: [], overflow: 0, overflowBox: null };
  }

  if (count === 1) {
    const size = cellSize * 0.67;
    const inset = (cellSize - size) / 2;
    return {
      slots: [{ occupant: occupants[0], x: cellX + inset, y: cellY + inset, size }],
      overflow: 0,
      overflowBox: null,
    };
  }

  if (count === 2) {
    const size = cellSize * 0.44;
    const padX = cellSize * 0.048;
    const midY = cellY + (cellSize - size) / 2;
    return {
      slots: [
        { occupant: occupants[0], x: cellX + padX, y: midY, size },
        { occupant: occupants[1], x: cellX + cellSize - padX - size, y: midY, size },
      ],
      overflow: 0,
      overflowBox: null,
    };
  }

  const size = cellSize * 0.38;
  const pad = cellSize * 0.075;
  const left = cellX + pad;
  const right = cellX + cellSize - pad - size;
  const top = cellY + pad;
  const bottom = cellY + cellSize - pad - size;

  if (count === 3) {
    const center = cellX + (cellSize - size) / 2;
    return {
      slots: [
        { occupant: occupants[0], x: left, y: top, size },
        { occupant: occupants[1], x: right, y: top, size },
        { occupant: occupants[2], x: center, y: bottom, size },
      ],
      overflow: 0,
      overflowBox: null,
    };
  }

  if (count === 4) {
    return {
      slots: [
        { occupant: occupants[0], x: left, y: top, size },
        { occupant: occupants[1], x: right, y: top, size },
        { occupant: occupants[2], x: left, y: bottom, size },
        { occupant: occupants[3], x: right, y: bottom, size },
      ],
      overflow: 0,
      overflowBox: null,
    };
  }

  return {
    slots: [
      { occupant: occupants[0], x: left, y: top, size },
      { occupant: occupants[1], x: right, y: top, size },
      { occupant: occupants[2], x: left, y: bottom, size },
    ],
    overflow: count - 3,
    overflowBox: { x: right, y: bottom, size },
  };
}

function dispositionOf(actor) {
  if (actor.disposition) {
    return actor.disposition;
  }
  return actor.talkable ? 'friendly' : 'neutral';
}

function renderOccupantIcon(slot, singleOccupant) {
  const { occupant, x, y, size } = slot;
  const disp = dispositionOf(occupant);
  const group = svgElement('g', {
    class: `gb-map-actor gb-map-actor-${disp}`,
    'data-actor-id': occupant.id ?? '',
  });

  group.append(svgElement('rect', {
    x,
    y,
    width: size,
    height: size,
    rx: Math.max(1.4, size * 0.16),
    class: `gb-map-actor-bg gb-map-actor-${disp}`,
  }));

  const pic = occupant.iconPicture;
  const inset = Math.max(0.75, size * 0.08);
  const inner = Math.max(2, size - inset * 2);
  if (pic?.url && pic.width > 0 && pic.height > 0) {
    const fw = Array.isArray(pic.frame) ? pic.frame[0] : pic.width;
    const fh = Array.isArray(pic.frame) ? pic.frame[1] : pic.height;
    const crop = svgElement('svg', {
      x: x + inset,
      y: y + inset,
      width: inner,
      height: inner,
      viewBox: `0 0 ${fw} ${fh}`,
      overflow: 'hidden',
    }, svgElement('image', {
      href: pic.url,
      x: 0,
      y: 0,
      width: pic.width,
      height: pic.height,
      preserveAspectRatio: 'xMidYMid meet',
      class: 'gb-map-actor-img',
    }));
    group.append(crop);
  } else {
    const cx = x + size / 2;
    const cy = y + size / 2;
    const r = inner * 0.34;
    group.append(svgElement('circle', {
      cx,
      cy,
      r,
      class: `gb-map-actor-glyph gb-map-actor-${disp}`,
    }));
  }

  if (singleOccupant && typeof occupant.count === 'number' && occupant.count > 1) {
    const badgeW = 9.4;
    const badgeH = 6.2;
    const bx = x + size - badgeW + 2.2;
    const by = y + size - badgeH + 2.2;
    group.append(
      svgElement('rect', {
        x: bx,
        y: by,
        width: badgeW,
        height: badgeH,
        rx: 2,
        class: 'gb-map-pack-bg',
      }),
      svgElement('text', {
        x: bx + badgeW / 2,
        y: by + badgeH * 0.78,
        'text-anchor': 'middle',
        class: 'gb-map-pack-text',
      }, `×${occupant.count}`),
    );
  }

  return group;
}

function renderOverflowBadge(box, overflow) {
  return svgElement('g', { class: 'gb-map-overflow', 'data-overflow': overflow },
    svgElement('rect', {
      x: box.x,
      y: box.y,
      width: box.size,
      height: box.size,
      rx: Math.max(1.4, box.size * 0.16),
      class: 'gb-map-overflow-bg',
    }),
    svgElement('text', {
      x: box.x + box.size / 2,
      y: box.y + box.size * 0.72,
      'text-anchor': 'middle',
      class: 'gb-map-overflow-text',
    }, `+${overflow}`),
  );
}

/**
 * Parses the AreaMap.Render ASCII grid, optional 3-state mapFog payload
 * ('u' unseen, 'e' explored, 'v' visible), and FoW-filtered visible actors
 * into a vector SVG minimap with dynamically scaled character icons and
 * interactive hit targets for visible occupied squares.
 */
function renderMinimapSvg(svg, ascii, mapFog, actors, pits, plates, floorItems, onHoverCell, onLeaveCell) {
  const lines = (ascii ?? '').split('\n').filter((line) => line.length > 0);
  if (lines.length < 3 || lines.length % 2 === 0 || (lines[0].length - 1) % 3 !== 0) {
    svg.replaceChildren();
    return new Map();
  }

  const cols = (lines[0].length - 1) / 3;
  const rows = (lines.length - 1) / 2;
  const cell = 24;
  const pad = 8;
  const width = cols * cell + pad * 2;
  const height = rows * cell + pad * 2;
  svg.setAttribute('viewBox', `0 0 ${width} ${height}`);

  const originX = typeof mapFog?.originX === 'number' ? mapFog.originX : 0;
  const originY = typeof mapFog?.originY === 'number' ? mapFog.originY : 0;
  const cellState = (x, y) => fogStateAt(mapFog, x, y, cols, rows);
  const edgeState = (s1, s2) => (s1 === 'v' || s2 === 'v' ? 'v' : s1 === 'e' || s2 === 'e' ? 'e' : 'u');
  const actorsByCell = groupVisibleActorsByCell(actors, mapFog, cols, rows);

  const exploredFloors = [];
  const visibleFloors = [];
  const floorFeatures = [];
  const exploredWalls = [];
  const exploredDoors = [];
  const visibleWalls = [];
  const visibleDoors = [];
  const actorIcons = [];
  const markers = [];
  const hitTargets = [];

  for (let y = 0; y < rows; y++) {
    const cellLine = lines[y * 2 + 1];
    for (let x = 0; x < cols; x++) {
      const state = cellState(x, y);
      if (state === 'u') {
        continue;
      }

      const cx = pad + x * cell;
      const cy = pad + y * cell;
      const interior = cellLine.slice(x * 3 + 1, x * 3 + 3);
      const isPlayer = interior === '^^' || interior === '>>' || interior === 'vv' || interior === '<<';
      const worldX = originX + x;
      const worldY = originY + y;
      const key = `${worldX},${worldY}`;
      const occupants = state === 'v' ? (actorsByCell.get(key) ?? null) : null;

      const rect = svgElement('rect', {
        x: cx + 1,
        y: cy + 1,
        width: cell - 2,
        height: cell - 2,
        rx: 2,
        class: isPlayer
          ? 'gb-map-cell gb-map-here'
          : state === 'e'
            ? 'gb-map-cell gb-map-explored'
            : occupants
              ? 'gb-map-cell gb-map-occupied'
              : 'gb-map-cell',
      });
      if (state === 'e') {
        exploredFloors.push(rect);
      } else {
        visibleFloors.push(rect);
      }

      if (occupants && occupants.length > 0) {
        const layout = layoutCellOccupants(occupants, cx, cy, cell);
        const single = occupants.length === 1;
        for (const slot of layout.slots) {
          actorIcons.push(renderOccupantIcon(slot, single));
        }
        if (layout.overflow > 0 && layout.overflowBox) {
          actorIcons.push(renderOverflowBadge(layout.overflowBox, layout.overflow));
        }

        const names = occupants.map((o) => o.name).join(', ');
        const hit = svgElement('rect', {
          x: cx + 0.5,
          y: cy + 0.5,
          width: cell - 1,
          height: cell - 1,
          rx: 2,
          class: 'gb-map-cell-hit',
          'data-cell-x': worldX,
          'data-cell-y': worldY,
          'data-occupant-count': occupants.length,
          tabindex: 0,
          role: 'button',
          'aria-label': `Square ${worldX}, ${worldY}: ${names}`,
        });
        hit.addEventListener('pointerenter', () => onHoverCell(worldX, worldY, occupants, hit));
        hit.addEventListener('focus', () => onHoverCell(worldX, worldY, occupants, hit));
        hit.addEventListener('pointerleave', () => onLeaveCell(worldX, worldY));
        hit.addEventListener('blur', () => onLeaveCell(worldX, worldY));
        hitTargets.push(hit);
      }

      if (isPlayer) {
        const angle = interior === '^^' ? 0 : interior === '>>' ? 90 : interior === 'vv' ? 180 : 270;
        const mx = cx + cell / 2;
        const my = cy + cell / 2;
        markers.push(svgElement('polygon', {
          points: `${mx},${my - 6.5} ${mx + 5.5},${my + 5.5} ${mx},${my + 2.5} ${mx - 5.5},${my + 5.5}`,
          transform: angle === 0 ? undefined : `rotate(${angle} ${mx} ${my})`,
          class: 'gb-map-player',
        }));
      }
    }
  }

  const addEdge = (kind, state, x1, y1, x2, y2) => {
    if (state === 'u') {
      return;
    }
    const wallClass = state === 'e' ? 'gb-map-wall gb-map-explored' : 'gb-map-wall';
    const doorClass = state === 'e' ? 'gb-map-door gb-map-explored' : 'gb-map-door';
    const wallBucket = state === 'e' ? exploredWalls : visibleWalls;
    const doorBucket = state === 'e' ? exploredDoors : visibleDoors;
    if (kind === 'wall') {
      wallBucket.push(svgElement('line', { x1, y1, x2, y2, class: wallClass }));
    } else if (kind === 'door') {
      // Wall stubs framing an accent-colored door bar in the center.
      const mx1 = x1 + (x2 - x1) * 0.22;
      const my1 = y1 + (y2 - y1) * 0.22;
      const mx2 = x1 + (x2 - x1) * 0.78;
      const my2 = y1 + (y2 - y1) * 0.78;
      wallBucket.push(svgElement('line', { x1, y1, x2: mx1, y2: my1, class: wallClass }));
      wallBucket.push(svgElement('line', { x1: mx2, y1: my2, x2, y2, class: wallClass }));
      doorBucket.push(svgElement('line', { x1: mx1, y1: my1, x2: mx2, y2: my2, class: doorClass }));
    }
  };

  // Horizontal edges
  for (let y = 0; y <= rows; y++) {
    const edgeLine = lines[y * 2];
    const py = pad + y * cell;
    for (let x = 0; x < cols; x++) {
      const token = edgeLine.slice(x * 3 + 1, x * 3 + 3);
      if (token === '--' || token === 'SS' || token === 'II') {
        addEdge('wall', edgeState(cellState(x, y - 1), cellState(x, y)), pad + x * cell, py, pad + (x + 1) * cell, py);
      } else if (token === 'DD') {
        addEdge('door', edgeState(cellState(x, y - 1), cellState(x, y)), pad + x * cell, py, pad + (x + 1) * cell, py);
      }
    }
  }

  // Vertical edges
  for (let y = 0; y < rows; y++) {
    const cellLine = lines[y * 2 + 1];
    const py = pad + y * cell;
    for (let x = 0; x <= cols; x++) {
      const ch = cellLine[x * 3];
      const px = pad + x * cell;
      if (ch === '|' || ch === 'S' || ch === 'I') {
        addEdge('wall', edgeState(cellState(x - 1, y), cellState(x, y)), px, py, px, py + cell);
      } else if (ch === 'D') {
        addEdge('door', edgeState(cellState(x - 1, y), cellState(x, y)), px, py, px, py + cell);
      }
    }
  }

  if (Array.isArray(plates)) {
    for (const plate of plates) {
      if (!plate || typeof plate.x !== 'number' || typeof plate.y !== 'number') {
        continue;
      }
      const lx = plate.x - originX;
      const ly = plate.y - originY;
      const st = cellState(lx, ly);
      if (st === 'u') {
        continue;
      }
      const px = pad + lx * cell + 5;
      const py = pad + ly * cell + 5;
      floorFeatures.push(svgElement('rect', {
        x: px,
        y: py,
        width: cell - 10,
        height: cell - 10,
        rx: 2,
        class: plate.pressed ? 'gb-map-plate gb-map-plate-pressed' : 'gb-map-plate',
        'data-plate-cell': `${plate.x},${plate.y}`,
      }));
    }
  }

  if (Array.isArray(pits)) {
    for (const pit of pits) {
      if (!pit || typeof pit.x !== 'number' || typeof pit.y !== 'number') {
        continue;
      }
      const lx = pit.x - originX;
      const ly = pit.y - originY;
      const st = cellState(lx, ly);
      if (st === 'u') {
        continue;
      }
      const px = pad + lx * cell + 4;
      const py = pad + ly * cell + 4;
      const s = cell - 8;
      floorFeatures.push(
        svgElement('rect', {
          x: px,
          y: py,
          width: s,
          height: s,
          rx: 1.5,
          class: 'gb-map-pit',
          'data-pit-cell': `${pit.x},${pit.y}`,
        }),
        svgElement('line', { x1: px + 2, y1: py + 2, x2: px + s - 2, y2: py + s - 2, class: 'gb-map-pit-x' }),
        svgElement('line', { x1: px + s - 2, y1: py + 2, x2: px + 2, y2: py + s - 2, class: 'gb-map-pit-x' }),
      );
    }
  }

  if (Array.isArray(floorItems)) {
    const seenItemCells = new Set();
    for (const item of floorItems) {
      if (!item || typeof item.x !== 'number' || typeof item.y !== 'number') {
        continue;
      }
      const lx = item.x - originX;
      const ly = item.y - originY;
      if (cellState(lx, ly) !== 'v') {
        continue;
      }
      const cellKey = `${item.x},${item.y}`;
      if (seenItemCells.has(cellKey)) {
        continue;
      }
      seenItemCells.add(cellKey);
      const ix = pad + lx * cell + cell - 6.5;
      const iy = pad + ly * cell + 6.5;
      floorFeatures.push(svgElement('polygon', {
        points: `${ix},${iy - 3.2} ${ix + 3.2},${iy} ${ix},${iy + 3.2} ${ix - 3.2},${iy}`,
        class: 'gb-map-floor-item',
        'data-floor-item-cell': cellKey,
      }));
    }
  }

  svg.replaceChildren(
    ...exploredFloors,
    ...visibleFloors,
    ...floorFeatures,
    ...exploredWalls,
    ...exploredDoors,
    ...visibleWalls,
    ...visibleDoors,
    ...actorIcons,
    ...markers,
    ...hitTargets,
  );

  return actorsByCell;
}

/**
 * Renders a continuous-3D automap / radar SVG showing the party heading arrow,
 * optional heightfield terrain contour / ground-map crop, nearby landmarks/doors/portals,
 * and color-coded nearby actors (friendly/neutral/hostile).
 * Supports `options.mode = 'radar'` (centered on party within `radius`) and
 * `options.mode = 'overview'` (full-area bounds for the expanded Map drawer).
 */
export function renderContinuousRadarSvg(svg, continuousMap, automap, onHoverPoint = null, onLeavePoint = null, options = {}) {
  const party = continuousMap?.party;
  if (!party || typeof party.x !== 'number' || typeof party.y !== 'number') {
    svg.replaceChildren();
    return new Map();
  }

  const mode = options.mode === 'overview' ? 'overview' : 'radar';
  const size = mode === 'overview' ? 320 : 200;
  const cx = size / 2;
  const cy = size / 2;
  const pad = mode === 'overview' ? 18 : 12;
  const spanPx = size - pad * 2;
  const halfPx = spanPx / 2;
  svg.setAttribute('viewBox', `0 0 ${size} ${size}`);

  const radius = Math.max(5, Number(continuousMap.radius ?? 45));
  const bounds = continuousMap.bounds ?? { minX: party.x - radius, minY: party.y - radius, maxX: party.x + radius, maxY: party.y + radius };
  const worldSpanX = Math.max(1, Number(bounds.maxX) - Number(bounds.minX));
  const worldSpanY = Math.max(1, Number(bounds.maxY) - Number(bounds.minY));
  const worldSpan = Math.max(worldSpanX, worldSpanY);

  const project = (wx, wy) => {
    if (mode === 'overview') {
      const ox = Number(bounds.minX) + (worldSpanX - worldSpan) / 2;
      const oy = Number(bounds.minY) + (worldSpanY - worldSpan) / 2;
      return {
        x: pad + ((wx - ox) / worldSpan) * spanPx,
        y: pad + ((wy - oy) / worldSpan) * spanPx,
      };
    }
    return {
      x: cx + ((wx - party.x) / radius) * halfPx,
      y: cy + ((wy - party.y) / radius) * halfPx,
    };
  };

  const clipId = `gb-radar-clip-${mode}-${Math.random().toString(36).slice(2, 8)}`;
  const defs = svgElement('defs', {},
    svgElement('clipPath', { id: clipId },
      mode === 'radar'
        ? svgElement('circle', { cx, cy, r: halfPx })
        : svgElement('rect', { x: pad, y: pad, width: spanPx, height: spanPx, rx: 6 })));

  const bgNodes = [];
  bgNodes.push(mode === 'radar'
    ? svgElement('circle', { cx, cy, r: halfPx, class: 'gb-radar-bg' })
    : svgElement('rect', { x: pad, y: pad, width: spanPx, height: spanPx, rx: 6, class: 'gb-radar-bg' }));

  const terrain = continuousMap.terrain;
  const terrainRows = mode === 'overview' ? terrain?.overviewRows : terrain?.rows;
  const terrainPalette = terrain?.palette ?? {};
  const terrainLayer = [];
  if (Array.isArray(terrainRows) && terrainRows.length > 0) {
    const gridN = terrainRows.length;
    const cellW = spanPx / gridN;
    const cellH = spanPx / gridN;
    for (let gy = 0; gy < gridN; gy++) {
      const row = terrainRows[gy];
      if (typeof row !== 'string') continue;
      for (let gx = 0; gx < row.length; gx++) {
        const ch = row[gx];
        if (ch === ' ') continue;
        const fill = terrainPalette[ch] ?? (ch === '~' ? '#1c4a70' : '#3a4a3a');
        terrainLayer.push(svgElement('rect', {
          x: (pad + gx * cellW).toFixed(2),
          y: (pad + gy * cellH).toFixed(2),
          width: (cellW + 0.6).toFixed(2),
          height: (cellH + 0.6).toFixed(2),
          fill,
          opacity: ch === '~' ? 0.62 : 0.42,
          class: ch === '~' ? 'gb-radar-water' : 'gb-radar-terrain',
        }));
      }
    }
  } else if (automap && Array.isArray(automap.cells) && automap.cells.length > 0 && typeof automap.cell_size === 'number') {
    const ox = Array.isArray(automap.origin) ? Number(automap.origin[0]) : 0;
    const oy = Array.isArray(automap.origin) ? Number(automap.origin[1]) : 0;
    const cs = automap.cell_size;
    for (let ay = 0; ay < automap.cells.length; ay++) {
      const row = automap.cells[ay];
      if (typeof row !== 'string') continue;
      for (let ax = 0; ax < row.length; ax++) {
        if (row[ax] === ' ') continue;
        const pt = project(ox + (ax + 0.5) * cs, oy + (ay + 0.5) * cs);
        if (pt.x < pad - 6 || pt.x > size - pad + 6 || pt.y < pad - 6 || pt.y > size - pad + 6) continue;
        const pxSize = Math.max(2.5, (cs / (mode === 'overview' ? worldSpan : radius * 2)) * spanPx);
        terrainLayer.push(svgElement('rect', {
          x: (pt.x - pxSize / 2).toFixed(1),
          y: (pt.y - pxSize / 2).toFixed(1),
          width: pxSize.toFixed(1),
          height: pxSize.toFixed(1),
          class: 'gb-radar-explored',
        }));
      }
    }
  }

  const gridNodes = [];
  if (mode === 'radar') {
    for (const frac of [0.33, 0.66, 1.0]) {
      gridNodes.push(svgElement('circle', { cx, cy, r: (halfPx * frac).toFixed(1), class: 'gb-radar-ring' }));
    }
    gridNodes.push(
      svgElement('line', { x1: cx, y1: pad, x2: cx, y2: size - pad, class: 'gb-radar-axis' }),
      svgElement('line', { x1: pad, y1: cy, x2: size - pad, y2: cy, class: 'gb-radar-axis' }),
    );
  } else {
    gridNodes.push(svgElement('rect', { x: pad, y: pad, width: spanPx, height: spanPx, rx: 6, class: 'gb-radar-ring' }));
  }

  const clippedGroup = svgElement('g', { 'clip-path': `url(#${clipId})` }, ...terrainLayer);
  const landmarkNodes = [];
  const actorNodes = [];
  const hitNodes = [];
  const pointMeta = new Map();

  const landmarks = Array.isArray(continuousMap.landmarks) ? continuousMap.landmarks : [];
  const labelPriority = (kind) => (kind === 'portal' || kind === 'exit' ? 0 : kind === 'door' ? 2 : 1);
  const placedLabelRects = [];
  const orderedLandmarks = mode === 'overview'
    ? [...landmarks].sort((a, b) => labelPriority(a?.kind) - labelPriority(b?.kind))
    : landmarks;
  const tryPlaceLabel = (ptX, ptY, r, text) => {
    const estWidth = Math.max(24, Math.min(140, text.length * 5.6 + 6));
    const estHeight = 11;
    let x = ptX + r + 3;
    let anchor = 'start';
    if (x + estWidth > size - pad) {
      x = ptX - r - 3;
      anchor = 'end';
    }
    const left = anchor === 'start' ? x : x - estWidth;
    const right = left + estWidth;
    const top = ptY - 7;
    const bottom = top + estHeight;
    if (left < pad - 2 || right > size - pad + 2 || top < pad - 2 || bottom > size - pad + 2) {
      return null;
    }
    for (const prev of placedLabelRects) {
      if (left < prev.right + 2 && right > prev.left - 2 && top < prev.bottom + 1 && bottom > prev.top - 1) {
        return null;
      }
    }
    placedLabelRects.push({ left, right, top, bottom });
    return { x, y: ptY + 3, anchor };
  };

  for (const lm of orderedLandmarks) {
    if (!lm || typeof lm.x !== 'number' || typeof lm.y !== 'number') continue;
    const dx = lm.x - party.x;
    const dy = lm.y - party.y;
    const dist = Math.hypot(dx, dy);
    if (mode === 'radar' && dist > radius * 1.02) continue;
    const pt = project(lm.x, lm.y);
    const kind = lm.kind ?? 'landmark';
    const r = mode === 'overview' ? 4.5 : 3.8;
    const cls = `gb-radar-landmark gb-radar-landmark-${kind}`;
    const shape = (kind === 'portal' || kind === 'exit')
      ? svgElement('polygon', {
        points: `${pt.x},${pt.y - r - 1} ${pt.x + r + 1},${pt.y} ${pt.x},${pt.y + r + 1} ${pt.x - r - 1},${pt.y}`,
        class: cls,
        'data-landmark-id': lm.id ?? '',
      })
      : kind === 'door'
        ? svgElement('rect', {
          x: pt.x - r,
          y: pt.y - r,
          width: r * 2,
          height: r * 2,
          rx: 1,
          class: cls,
          'data-landmark-id': lm.id ?? '',
        })
        : svgElement('polygon', {
          points: `${pt.x},${pt.y - r - 0.5} ${pt.x + r},${pt.y + r} ${pt.x - r},${pt.y + r}`,
          class: cls,
          'data-landmark-id': lm.id ?? '',
        });
    landmarkNodes.push(shape);
    if (mode === 'overview' && lm.name) {
      const placed = tryPlaceLabel(pt.x, pt.y, r, lm.name);
      if (placed) {
        landmarkNodes.push(svgElement('text', {
          x: placed.x,
          y: placed.y,
          'text-anchor': placed.anchor,
          class: 'gb-radar-label',
        }, lm.name));
      }
    }

    if (onHoverPoint) {
      const key = `lm:${lm.id ?? `${lm.x},${lm.y}`}`;
      const occ = [{ id: lm.id, name: lm.name ?? lm.id ?? 'Landmark', disposition: 'friendly', distance: Math.round(dist), kind }];
      pointMeta.set(key, occ);
      const hit = svgElement('circle', {
        cx: pt.x,
        cy: pt.y,
        r: Math.max(7, r + 3),
        class: 'gb-map-cell-hit',
        'data-radar-key': key,
        tabindex: 0,
        role: 'button',
        'aria-label': `${lm.name ?? lm.id} (${kind}, ${Math.round(dist)}m)`,
      });
      hit.addEventListener('pointerenter', () => onHoverPoint(Math.round(lm.x), Math.round(lm.y), occ, hit));
      hit.addEventListener('focus', () => onHoverPoint(Math.round(lm.x), Math.round(lm.y), occ, hit));
      hit.addEventListener('pointerleave', () => onLeavePoint?.(Math.round(lm.x), Math.round(lm.y)));
      hit.addEventListener('blur', () => onLeavePoint?.(Math.round(lm.x), Math.round(lm.y)));
      hitNodes.push(hit);
    }
  }

  const actors = Array.isArray(continuousMap.actors) ? continuousMap.actors : [];
  for (const actor of actors) {
    if (!actor || typeof actor.x !== 'number' || typeof actor.y !== 'number') continue;
    const dx = actor.x - party.x;
    const dy = actor.y - party.y;
    const dist = Math.hypot(dx, dy);
    if (mode === 'radar' && dist > radius * 1.02) continue;
    const pt = project(actor.x, actor.y);
    const disp = dispositionOf(actor);
    const r = mode === 'overview' ? 4.2 : 3.6;
    actorNodes.push(svgElement('circle', {
      cx: pt.x,
      cy: pt.y,
      r,
      class: `gb-radar-actor gb-radar-actor-${disp}`,
      'data-actor-id': actor.id ?? '',
      'data-disposition': disp,
    }));
    if (onHoverPoint) {
      const key = `act:${actor.id ?? `${actor.x},${actor.y}`}`;
      const occ = [{ ...actor, distance: Math.round(dist) }];
      pointMeta.set(key, occ);
      const hit = svgElement('circle', {
        cx: pt.x,
        cy: pt.y,
        r: Math.max(7, r + 3),
        class: 'gb-map-cell-hit',
        'data-radar-key': key,
        tabindex: 0,
        role: 'button',
        'aria-label': `${actor.name ?? actor.id} (${disp}, ${Math.round(dist)}m)`,
      });
      hit.addEventListener('pointerenter', () => onHoverPoint(Math.round(actor.x), Math.round(actor.y), occ, hit));
      hit.addEventListener('focus', () => onHoverPoint(Math.round(actor.x), Math.round(actor.y), occ, hit));
      hit.addEventListener('pointerleave', () => onLeavePoint?.(Math.round(actor.x), Math.round(actor.y)));
      hit.addEventListener('blur', () => onLeavePoint?.(Math.round(actor.x), Math.round(actor.y)));
      hitNodes.push(hit);
    }
  }

  const partyPt = project(party.x, party.y);
  const yaw = Number(party.yaw ?? 0);
  const arrowScale = mode === 'overview' ? 1.15 : 1.0;
  const partyArrow = svgElement('polygon', {
    points: `${partyPt.x},${partyPt.y - 7.5 * arrowScale} ${partyPt.x + 5.5 * arrowScale},${partyPt.y + 5.5 * arrowScale} ${partyPt.x},${partyPt.y + 2.5 * arrowScale} ${partyPt.x - 5.5 * arrowScale},${partyPt.y + 5.5 * arrowScale}`,
    transform: yaw === 0 ? undefined : `rotate(${yaw.toFixed(1)} ${partyPt.x.toFixed(1)} ${partyPt.y.toFixed(1)})`,
    class: 'gb-map-player gb-radar-party',
  });

  const compassNodes = [
    svgElement('text', { x: cx, y: pad - 2, 'text-anchor': 'middle', class: 'gb-radar-cardinal gb-radar-north' }, 'N'),
    svgElement('text', { x: size - pad + 4, y: cy + 3, 'text-anchor': 'start', class: 'gb-radar-cardinal' }, 'E'),
    svgElement('text', { x: cx, y: size - pad + 10, 'text-anchor': 'middle', class: 'gb-radar-cardinal' }, 'S'),
    svgElement('text', { x: pad - 4, y: cy + 3, 'text-anchor': 'end', class: 'gb-radar-cardinal' }, 'W'),
  ];

  svg.replaceChildren(
    defs,
    ...bgNodes,
    clippedGroup,
    ...gridNodes,
    ...landmarkNodes,
    ...actorNodes,
    partyArrow,
    ...compassNodes,
    ...hitNodes,
  );
  return pointMeta;
}

function buildTooltipContents(tooltip, x, y, occupants) {
  const lead = occupants[0];
  const dist = typeof lead?.distance === 'number' ? lead.distance : null;
  const bearing = lead?.bearing ?? lead?.direction ?? null;
  const locMeta = dist !== null && dist > 0
    ? `${dist} ${dist === 1 ? 'tile' : 'tiles'}${bearing ? ` ${bearing}` : ''}`
    : 'here';
  const countText = occupants.length === 1 ? '1 occupant' : `${occupants.length} occupants`;

  const head = element('div', { class: 'gb-map-tip-head' },
    element('span', { class: 'gb-map-tip-title' }, `Square [${x}, ${y}]`),
    element('span', { class: 'gb-map-tip-meta' }, `${countText} · ${locMeta}`),
  );

  const list = element('ul', { class: 'gb-map-tip-list' }, ...occupants.map((occ) => {
    const disp = dispositionOf(occ);
    const dispLabel = occ.kind ? occ.kind : (disp === 'hostile' ? 'Hostile' : disp === 'friendly' ? 'Friendly' : 'Neutral');
    const thumb = occ.iconPicture
      ? element('span', { class: `gb-map-tip-thumb gb-map-actor-${disp}` }, ...picture(occ.iconPicture, '', 20))
      : element('span', { class: `gb-map-tip-dot gb-map-actor-${disp}` });

    const nameNodes = [element('span', { class: 'gb-map-tip-name' }, occ.name ?? occ.id ?? 'Unknown')];

    const metaNodes = [element('span', { class: `gb-map-tip-disp gb-map-tip-disp-${disp}` }, dispLabel)];
    if (occ.talkable) {
      metaNodes.push(element('span', { class: 'gb-map-tip-hint' }, occ.adjacent ? 'Adjacent · talk' : 'Talkable'));
    }

    const bodyChildren = [
      element('div', { class: 'gb-map-tip-row1' }, ...nameNodes),
      element('div', { class: 'gb-map-tip-row2' }, ...metaNodes),
    ];

    return element('li', { class: 'gb-map-tip-item' },
      thumb,
      element('div', { class: 'gb-map-tip-body' }, ...bodyChildren),
    );
  }));

  tooltip.replaceChildren(head, list);
}

/** The side column's free space: a rendered vector minimap in play, the other sides of the fight in combat. */
export function createMap(onPickTarget = null, onExpandMap = null) {
  const titleText = element('span', {});
  const expandBtn = element('button', {
    type: 'button',
    class: 'gb-map-expand-btn',
    title: 'Expand Map (M)',
    'aria-label': 'Expand Map',
    hidden: true,
    onClick: () => onExpandMap?.(),
  }, '⤢');
  const title = element('h2', { class: 'gb-map-heading' }, titleText, expandBtn);
  const map = svgElement('svg', {
    id: 'rusty-tales-map',
    class: 'gb-map-svg',
    role: 'img',
    'aria-label': 'Map',
    preserveAspectRatio: 'xMidYMid meet',
  });
  const tooltip = element('div', {
    id: 'rusty-tales-map-tooltip',
    class: 'gb-map-tooltip',
    role: 'tooltip',
    hidden: 'hidden',
  });
  const mapWrap = element('div', { class: 'gb-map-wrap' }, map);
  const bezel = element('div', { class: 'gb-map-bezel', 'aria-hidden': 'true' });
  const foes = element('ul', { class: 'gb-foes' });
  const node = element('section', { class: 'gb-panel gb-map', 'data-rusty-ui-interactive': '' }, title, mapWrap, bezel, foes, tooltip);
  let lastRenderKey = null;
  let hoveredCellKey = null;
  let lastActorsByCell = new Map();

  const hideTooltip = () => {
    hoveredCellKey = null;
    tooltip.hidden = true;
  };

  const positionTooltip = (anchorEl) => {
    const anchor = anchorEl.getBoundingClientRect();
    const panel = (node.closest('[data-tales-panel]') ?? document.documentElement).getBoundingClientRect();
    const tipRect = tooltip.getBoundingClientRect();
    const gap = 8;

    // Prefer opening to the left of the sidebar minimap so the tooltip never clips on the right edge.
    let left = anchor.left - tipRect.width - gap;
    if (left < panel.left + 6) {
      left = anchor.right + gap;
    }
    if (left + tipRect.width > panel.right - 6) {
      left = Math.max(panel.left + 6, panel.right - tipRect.width - 6);
    }

    let top = anchor.top + anchor.height / 2 - tipRect.height / 2;
    top = Math.max(panel.top + 6, Math.min(top, panel.bottom - tipRect.height - 6));

    tooltip.style.left = `${Math.round(left - panel.left)}px`;
    tooltip.style.top = `${Math.round(top - panel.top)}px`;
  };

  const showTooltip = (x, y, occupants, anchorEl) => {
    if (!occupants || occupants.length === 0) {
      hideTooltip();
      return;
    }
    hoveredCellKey = `${x},${y}`;
    buildTooltipContents(tooltip, x, y, occupants);
    tooltip.hidden = false;
    positionTooltip(anchorEl);
  };

  const leaveCell = (x, y) => {
    if (hoveredCellKey === `${x},${y}`) {
      hideTooltip();
    }
  };

  mapWrap.addEventListener('pointerleave', hideTooltip);

  const render = (view) => {
    const combat = view.screen === 'combat';
    mapWrap.hidden = combat;
    foes.hidden = !combat;
    if (!combat) {
      titleText.textContent = view.position?.name ?? 'Map';
      const ascii = view.map ?? '';
      const continuousMap = view.continuousMap ?? null;
      expandBtn.hidden = !(onExpandMap && continuousMap);
      if (continuousMap) {
        const automap = view.slices?.automap ?? null;
        const cKey = JSON.stringify([
          continuousMap.area,
          continuousMap.party?.x,
          continuousMap.party?.y,
          continuousMap.party?.yaw,
          continuousMap.landmarks?.length ?? 0,
          (continuousMap.actors ?? []).map((a) => `${a.id}@${a.x},${a.y}:${a.disposition}`).join('|'),
          continuousMap.terrain?.rows?.join('') ?? '',
          automap?.explored_count ?? 0,
        ]);
        if (cKey !== lastRenderKey) {
          lastRenderKey = cKey;
          lastActorsByCell = renderContinuousRadarSvg(map, continuousMap, automap, showTooltip, leaveCell, { mode: 'radar' });
        }
        return;
      }

      const fog = view.mapFog ?? null;
      const actors = Array.isArray(view.actors) ? view.actors : [];
      const pits = Array.isArray(view.pits) ? view.pits : [];
      const plates = Array.isArray(view.plates) ? view.plates : [];
      const floorItems = Array.isArray(view.floorItems) ? view.floorItems : [];
      const fogKey = fog?.enabled && Array.isArray(fog.rows) ? fog.rows.join('\n') : '';
      const actorsKey = actors
        .map((a) => `${a.id}@${a.x},${a.y}:${a.iconPicture?.url ?? ''}`)
        .join('|');
      const puzzleKey = [
        pits.map((p) => `${p.x},${p.y}`).join(';'),
        plates.map((p) => `${p.x},${p.y}:${p.pressed ? 1 : 0}`).join(';'),
        floorItems.map((i) => `${i.x},${i.y}:${i.itemId}:${i.count}`).join(';'),
      ].join('#');
      const renderKey = `${ascii}\0${fogKey}\0${actorsKey}\0${puzzleKey}`;
      if (renderKey !== lastRenderKey) {
        lastRenderKey = renderKey;
        lastActorsByCell = renderMinimapSvg(map, ascii, fog, actors, pits, plates, floorItems, showTooltip, leaveCell);
        if (hoveredCellKey) {
          const nextOccupants = lastActorsByCell.get(hoveredCellKey);
          const nextHit = map.querySelector(`.gb-map-cell-hit[data-cell-x="${hoveredCellKey.split(',')[0]}"][data-cell-y="${hoveredCellKey.split(',')[1]}"]`);
          if (nextOccupants && nextOccupants.length > 0 && nextHit) {
            showTooltip(Number(hoveredCellKey.split(',')[0]), Number(hoveredCellKey.split(',')[1]), nextOccupants, nextHit);
          } else {
            hideTooltip();
          }
        }
      }
      return;
    }

    hideTooltip();

    const others = (view.fight?.members ?? []).filter((member) => member.side !== 0);
    const standing = others.filter((member) => !member.defeated).length;
    const legalTargets = new Set(
      (view.fight?.decision?.actions ?? []).flatMap((action) => (action.targets ?? []).map((target) => target.id)),
    );
    titleText.replaceChildren(
      view.fight?.encounter ?? 'Foes',
      element('small', {}, `${standing} standing${view.fight?.track ? ` · ${view.fight.track}` : ''}`),
    );
    expandBtn.hidden = true;
    foes.replaceChildren(...others.map((member) => {
      const clickable = Boolean(onPickTarget && !member.defeated && member.id && legalTargets.has(member.id));
      const row = element(clickable ? 'button' : 'div', {
        ...(clickable ? { type: 'button', title: `Target ${member.name}` } : {}),
        class: `gb-foe-row${clickable ? ' gb-foe-targetable' : ''}`,
      },
        element('span', {}, ...picture(member.iconPicture, '', 18)),
        element('span', { class: 'gb-who' }, member.name),
        element('span', { class: 'gb-muted gb-num' }, `${member.value}${member.max === null ? '' : `/${member.max}`}`),
        bar(member.value, member.max));
      if (clickable) {
        row.addEventListener('click', () => onPickTarget(member.id));
      }
      return element('li', {
        class: `${member.defeated ? 'gb-down' : ''}${member.acting ? ' gb-acting' : ''}`,
      }, row);
    }));
  };

  return { node, render, dispose: () => { hideTooltip(); } };
}
