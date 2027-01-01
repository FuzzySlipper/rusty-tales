import { element } from '../dom.js';

const SVG_NS = 'http://www.w3.org/2000/svg';

function svgEl(tag, attrs = {}, text = null) {
  const node = document.createElementNS(SVG_NS, tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (v !== undefined && v !== null) {
      node.setAttribute(k, String(v));
    }
  }
  if (text !== null) {
    node.textContent = text;
  }
  return node;
}

/**
 * Exact closed-form projection matching RustyTales.Game.Presentation.CombatScene's
 * orthographic (tactical) and perspective (first_person / side_view) camera math.
 * Returns normalized viewport coordinates { u, v } in [0..1], or null if behind camera.
 */
export function projectWorld(px, py, pz, fight, aspect) {
  const field = fight?.field;
  const width = field?.width ?? 6;
  const depth = field?.depth ?? 5;
  const presentation = fight?.presentation ?? 'tactical';
  const safeAspect = Math.max(0.25, aspect || 1.6);

  // Live in-place orthographic/isometric camera matching WorldCamera.BuildOrthographicFrame (#13375).
  if (fight?.camera?.inPlace && fight?.camera?.orthographic && Array.isArray(fight.camera.target) && fight.camera.target.length === 3) {
    const [tx, ty, tz] = fight.camera.target;
    const yawRad = ((fight.camera.yaw ?? 0) * Math.PI) / 180;
    const pitchRad = (Math.abs(fight.camera.pitch ?? 60) * Math.PI) / 180;
    const sinY = Math.sin(yawRad);
    const cosY = Math.cos(yawRad);
    const sinP = Math.sin(pitchRad);
    const cosP = Math.cos(pitchRad);

    const rx = px - tx;
    const ry = py - ty;
    const rz = pz - tz;
    // Matches WorldCamera.BuildOrthographicFrame: right = (cosY, 0, sinY), up = (sinY*sinP, cosP, -cosY*sinP)
    const vx = rx * cosY + rz * sinY;
    const vy = rx * (sinY * sinP) + ry * cosP + rz * (-cosY * sinP);
    const orthoH = Math.max(0.5, fight.camera.orthoHeight || 8);
    const orthoW = orthoH * safeAspect;

    return {
      u: 0.5 + vx / orthoW,
      v: 0.5 - vy / orthoH,
    };
  }

  if (presentation === 'tactical' && !fight?.camera?.inPlace) {
    const pitchDeg = fight?.camera?.pitch ?? 60;
    const fill = fight?.camera?.fill ?? 0.94;
    const pitch = (pitchDeg * Math.PI) / 180;
    const sinP = Math.sin(pitch);
    const cosP = Math.cos(pitch);

    const topY = (1.0 * cosP) + (0.35 * sinP);
    const botY = -depth * sinP;
    const midY = (topY + botY) / 2.0;

    // d = P - target, where target = (width/2, 0, 0) + up * midY and up = (0, cosP, -sinP)
    const dx = px - width / 2;
    const vy = (py * cosP - pz * sinP) - midY;

    const spanX = width + 0.7;
    const spanY = (depth * sinP) + (1.0 * cosP) + (0.35 * sinP);
    const orthoH = Math.max(spanY / fill, (spanX / safeAspect) / fill);
    const orthoW = orthoH * safeAspect;

    return {
      u: 0.5 + dx / orthoW,
      v: 0.5 - vy / orthoH,
    };
  }

  // Live area-backdrop first-person combat supplies exact world camera pose (#13300).
  if (Array.isArray(fight?.camera?.position) && fight.camera.position.length === 3) {
    const [camX, camY, camZ] = fight.camera.position;
    const yawRad = ((fight.camera.yaw ?? 0) * Math.PI) / 180;
    const pitchRad = ((fight.camera.pitch ?? 0) * Math.PI) / 180;
    const fovDeg = fight.camera.fov ?? 70;
    const cy = Math.cos(yawRad);
    const sy = Math.sin(yawRad);
    const cp = Math.cos(pitchRad);
    const sp = Math.sin(pitchRad);
    const tanY = Math.tan((fovDeg * Math.PI) / 360);
    const tanX = tanY * safeAspect;

    const rx = px - camX;
    const ry = py - camY;
    const rz = pz - camZ;
    const vx = rx * cy + rz * sy;
    const vy = rx * (-sp * sy) + ry * cp + rz * (sp * cy);
    const vz = rx * (cp * sy) + ry * sp + rz * (-cp * cy);
    if (vz <= 0.05) {
      return null;
    }

    const ndcX = vx / (vz * tanX);
    const ndcY = vy / (vz * tanY);
    return {
      u: 0.5 + 0.5 * ndcX,
      v: 0.5 - 0.5 * ndcY,
    };
  }

  // Perspective camera (first_person or side_view)
  const isFirst = presentation === 'first_person';
  const pitchDeg = isFirst ? 4 : 12;
  const fovDeg = isFirst ? 36 : 34;
  const pitch = (pitchDeg * Math.PI) / 180;
  const sinP = Math.sin(pitch);
  const cosP = Math.cos(pitch);
  const tanY = Math.tan((fovDeg * Math.PI) / 360);
  const tanX = tanY * Math.max(0.4, safeAspect);

  let camX = width / 2;
  let camY;
  let camZ;
  if (isFirst) {
    const halfWidth = 1.5;
    const distForWidth = halfWidth / (0.88 * tanX);
    const distForHeight = 0.54 / (0.86 * tanY);
    const distance = Math.max(1.65, Math.max(distForWidth, distForHeight));
    const targetZ = depth * 0.66;
    camY = 0.52 + distance * sinP;
    camZ = targetZ + distance;
  } else {
    const halfWidth = Math.max(1.85, width * 0.36);
    const distForWidth = halfWidth / (0.90 * tanX);
    const distForHeight = 0.72 / (0.88 * tanY);
    const distance = Math.max(2.2, Math.max(distForWidth, distForHeight));
    const targetZ = depth * 0.68;
    camZ = Math.max(depth + 0.6, targetZ + distance);
    const dz = camZ - depth * 0.5;
    camY = 0.42 + dz * sinP;
  }

  const rx = px - camX;
  const ry = py - camY;
  const rz = pz - camZ;
  // Camera looks along forward = (0, -sinP, -cosP), up = (0, cosP, -sinP), right = (1, 0, 0)
  const vx = rx;
  const vy = ry * cosP - rz * sinP;
  const vz = -ry * sinP - rz * cosP;
  if (vz <= 0.05) {
    return null;
  }

  const ndcX = vx / (vz * tanX);
  const ndcY = vy / (vz * tanY);
  return {
    u: 0.5 + 0.5 * ndcX,
    v: 0.5 - 0.5 * ndcY,
  };
}

/** Simple line-of-sight check mirroring grid terrain sight blocking for click-site error messages. */
function hasGridLineOfSight(from, to, terrainByKey) {
  if (!from || !to) return true;
  let x0 = from.x;
  let y0 = from.y;
  const x1 = to.x;
  const y1 = to.y;
  const dx = Math.abs(x1 - x0);
  const dy = Math.abs(y1 - y0);
  const sx = x0 < x1 ? 1 : -1;
  const sy = y0 < y1 ? 1 : -1;
  let err = dx - dy;
  while (x0 !== x1 || y0 !== y1) {
    if ((x0 !== from.x || y0 !== from.y) && terrainByKey.get(`${x0},${y0}`)?.blocksSight) {
      return false;
    }
    const e2 = 2 * err;
    if (e2 > -dy) { err -= dy; x0 += sx; }
    if (e2 < dx) { err += dx; y0 += sy; }
  }
  return true;
}

function gridDistance(a, b, metric = 'chebyshev') {
  if (!a || !b) return 0;
  const dx = Math.abs(a.x - b.x);
  const dy = Math.abs(a.y - b.y);
  return metric === 'manhattan' ? dx + dy : Math.max(dx, dy);
}

/**
 * Interactive combat viewport overlay mounted inside `.gb-view-surface`:
 * - Projects an interactive tactical grid over the 3D floor when moving (click once to preview path, click again to confirm)
 * - Projects clickable unit reticles in tactical, first_person, and side_view modes
 * - Spawns floating error messages at the exact click site when an invalid square or unit is clicked
 * - Hosts the floating combat text layer over sprites (filled by combat feedback events)
 */
export function createCombatOverlay(surface, controls, onPortraitFloat = null, onClearPortraitFloats = null) {
  const svg = svgEl('svg', { class: 'gb-combat-svg', preserveAspectRatio: 'none' });
  const banner = element('div', { class: 'gb-combat-banner', hidden: 'hidden' });
  const floatLayer = element('div', { class: 'gb-float-layer', 'aria-hidden': 'true' });
  const root = element('div', { class: 'gb-combat-overlay', hidden: 'hidden' }, svg, banner, floatLayer);
  surface.append(root);

  let lastView = null;
  let hoverCellKey = null;
  let lastFightKey = null;
  let lastEventIndex = -1;

  /** Spawns a floating message at pixel coordinates inside the combat viewport. */
  const spawnFloatAt = (xPx, yPx, text, kind = 'error', delayMs = 0, targetId = null) => {
    const tag = element('div', {
      class: `gb-float-text gb-float-${kind}`,
      ...(targetId ? { 'data-float-target': targetId } : {}),
      'data-float-kind': kind,
    }, text);
    tag.style.left = `${Math.round(xPx)}px`;
    tag.style.top = `${Math.round(yPx)}px`;
    if (delayMs > 0) {
      tag.style.animationDelay = `${delayMs}ms`;
    }
    floatLayer.append(tag);
    setTimeout(() => tag.remove(), 1450 + delayMs);
  };

  /** Spawns floating combat text anchored above a combatant's 3D sprite head. */
  const spawnOnMember = (memberId, text, kind, staggerIndex = 0) => {
    if (!lastView || lastView.screen !== 'combat') return false;
    const fight = lastView.fight;
    const member = (fight?.members ?? []).find((m) => m.id === memberId);
    if (!member?.worldPos) return false;
    const w = surface.clientWidth;
    const h = surface.clientHeight;
    if (w < 10 || h < 10) return false;

    const isLiveAreaCamera = !fight?.camera?.orthographic && Array.isArray(fight?.camera?.position) && fight.camera.position.length === 3;
    const isTacticalStyle = fight.presentation === 'tactical' || fight.presentation === 'in_place' || Boolean(fight.inPlace);
    const unitScale = isLiveAreaCamera ? (fight.camera.figureScale ?? 1) : 1;
    const headY = (isTacticalStyle ? 1.05 : 0.92) * unitScale;
    const pt = projectWorld(member.worldPos.x, member.worldPos.y + headY, member.worldPos.z, fight, w / h);
    if (!pt) return false;
    const x = Math.max(36, Math.min(w - 36, pt.u * w));
    const y = Math.max(26, Math.min(h - 26, pt.v * h - staggerIndex * 26));
    spawnFloatAt(x, y, text, kind, staggerIndex * 180, memberId);
    return true;
  };

  /**
   * Processes new chronological combat feedback events (`fight.events`) into animated floating text:
   * - Enemy targets float over their combat sprite in all 3 modes (first_person, side_view, tactical).
   * - Party targets always float over their portrait card, and also float over their combat sprite in
   *   tactical and side_view (JRPG) modes.
   */
  const emitCombatEvents = (view) => {
    if (!view || view.screen !== 'combat' || !view.fight) {
      if (lastFightKey !== null) {
        lastFightKey = null;
        lastEventIndex = -1;
        floatLayer.replaceChildren();
        onClearPortraitFloats?.();
      }
      return;
    }

    const fight = view.fight;
    const members = fight.members ?? [];
    const events = fight.events ?? [];
    const fightKey = `${fight.encounter ?? ''}|${fight.presentation ?? ''}|${members.map((m) => m.id).join(',')}`;
    const maxIndex = events.length > 0 ? events[events.length - 1].index : -1;

    if (fightKey !== lastFightKey || maxIndex < lastEventIndex) {
      if (lastFightKey !== null) {
        floatLayer.replaceChildren();
        onClearPortraitFloats?.();
      }
      lastFightKey = fightKey;
      // Avoid flooding historical numbers when loading a mid-fight save; still show opening round-1 hits.
      const isMidFightReload = (fight.round ?? 1) > 1 || maxIndex >= 20;
      lastEventIndex = isMidFightReload ? maxIndex : -1;
    }

    const fresh = events.filter((ev) => typeof ev.index === 'number' && ev.index > lastEventIndex);
    if (fresh.length === 0) {
      return;
    }

    lastEventIndex = Math.max(lastEventIndex, ...fresh.map((ev) => ev.index));
    const memberById = new Map(members.map((m) => [m.id, m]));
    const staggerByTarget = new Map();

    for (const ev of fresh) {
      const member = memberById.get(ev.targetId);
      if (!member || !ev.text) {
        continue;
      }

      const stagger = staggerByTarget.get(member.id) ?? 0;
      staggerByTarget.set(member.id, stagger + 1);
      const kind = ev.kind || 'damage';

      if (member.side !== 0) {
        spawnOnMember(member.id, ev.text, kind, stagger);
      } else {
        onPortraitFloat?.(member.id, ev.text, kind, stagger);
        if (fight.presentation === 'tactical' || fight.presentation === 'in_place' || fight.inPlace || fight.presentation === 'side_view') {
          spawnOnMember(member.id, ev.text, kind, stagger);
        }
      }
    }
  };

  const clientToLocal = (event) => {
    const rect = surface.getBoundingClientRect();
    return {
      x: Math.max(24, Math.min(rect.width - 24, event.clientX - rect.left)),
      y: Math.max(24, Math.min(rect.height - 24, event.clientY - rect.top)),
    };
  };

  const explainInvalidUnit = (fight, selection, actor, clickedMember) => {
    if (clickedMember.defeated || clickedMember.escaped) {
      return `${clickedMember.name} is already down`;
    }
    if (selection.unavailableAction) {
      const ua = selection.unavailableAction;
      if (ua.reason && !ua.reason.toLowerCase().includes('target')) {
        return ua.reason;
      }
      const kind = ua.targetKind;
      if ((kind === 'enemy' || kind === 'all_enemies') && clickedMember.side === actor?.side) {
        return 'Must target an enemy';
      }
      if ((kind === 'ally' || kind === 'hurt_ally' || kind === 'all_allies') && clickedMember.side !== actor?.side) {
        return 'Must target an ally';
      }
      if (kind === 'hurt_ally' && clickedMember.max !== null && clickedMember.value >= clickedMember.max) {
        return `${clickedMember.name} is at full health`;
      }
      if (ua.range !== null && ua.range !== undefined && actor?.position && clickedMember.position) {
        const dist = gridDistance(actor.position, clickedMember.position, fight.field?.metric);
        if (dist > ua.range) {
          return `Out of range (dist ${dist}, max ${ua.range})`;
        }
      }
      return ua.reason || `Cannot target ${clickedMember.name}`;
    }

    const action = selection.action;
    if (!action) {
      return 'Choose an action first';
    }
    const kind = action.targetKind;
    if ((kind === 'enemy' || kind === 'all_enemies') && clickedMember.side === actor?.side) {
      return 'Must target an enemy';
    }
    if ((kind === 'ally' || kind === 'hurt_ally' || kind === 'all_allies') && clickedMember.side !== actor?.side) {
      return 'Must target an ally';
    }
    if (kind === 'self' && clickedMember.id !== actor?.id) {
      return `${action.name} targets self only`;
    }
    if (kind === 'hurt_ally' && clickedMember.max !== null && clickedMember.value >= clickedMember.max) {
      return `${clickedMember.name} is at full health`;
    }
    if (action.range !== null && action.range !== undefined && actor?.position && clickedMember.position) {
      const dist = gridDistance(actor.position, clickedMember.position, fight.field?.metric);
      if (dist > action.range) {
        return `Out of range (dist ${dist}, max ${action.range})`;
      }
    }
    if (actor?.position && clickedMember.position && fight.field?.terrain?.length) {
      const terrainMap = new Map(fight.field.terrain.map((t) => [`${t.x},${t.y}`, t]));
      if (!hasGridLineOfSight(actor.position, clickedMember.position, terrainMap)) {
        return 'No line of sight';
      }
    }
    return `Invalid target for ${action.name}`;
  };

  const renderOverlay = () => {
    if (!lastView || lastView.screen !== 'combat') {
      root.hidden = true;
      root.removeAttribute('data-rusty-ui-interactive');
      svg.replaceChildren();
      banner.hidden = true;
      return;
    }

    const fight = lastView.fight;
    const w = surface.clientWidth;
    const h = surface.clientHeight;
    if (!fight || w < 10 || h < 10) {
      return;
    }

    root.hidden = false;
    root.setAttribute('data-rusty-ui-interactive', '');
    const aspect = w / h;
    svg.setAttribute('viewBox', `0 0 ${w} ${h}`);
    svg.replaceChildren();

    const members = fight.members ?? [];
    const decision = fight.decision ?? null;
    const actorId = decision?.actorId ?? fight.activeActorId ?? null;
    const actor = members.find((m) => m.id === actorId) ?? null;
    const selection = controls.getSelection();
    const activeAction = selection.action;
    const unavailableAction = selection.unavailableAction;
    const isTacticalStyle = fight.presentation === 'tactical' || fight.presentation === 'in_place' || Boolean(fight.inPlace);
    const isMoveMode = Boolean(activeAction?.isMove && isTacticalStyle && fight.field?.hasGrid);
    const isTargetingMode = Boolean(decision && !fight.done && ((activeAction && !activeAction.isMove) || unavailableAction));

    // Mode banner at top of viewport
    if (fight.done) {
      banner.hidden = true;
    } else if (isMoveMode) {
      banner.hidden = false;
      const preview = selection.previewMove;
      banner.textContent = preview
        ? `MOVE (${activeAction.name}) → (${preview.destination.x}, ${preview.destination.y}) · ${preview.cost} step${preview.cost === 1 ? '' : 's'} — click square again to confirm`
        : `MOVE (${activeAction.name}): Click a highlighted square to preview path, click again to move`;
      banner.dataset.mode = 'move';
    } else if (isTargetingMode) {
      banner.hidden = false;
      const label = activeAction?.name ?? unavailableAction?.name ?? 'Action';
      const rangeNote = (activeAction?.range ?? unavailableAction?.range) !== null && (activeAction?.range ?? unavailableAction?.range) !== undefined
        ? ` · range ${activeAction?.range ?? unavailableAction?.range}`
        : '';
      banner.textContent = unavailableAction
        ? `${label}${rangeNote} (${unavailableAction.reason}) — click a unit to inspect`
        : `TARGET ${label}${rangeNote}: Click a highlighted unit`;
      banner.dataset.mode = unavailableAction ? 'warn' : 'target';
    } else {
      banner.hidden = true;
    }

    const cellFloor = (cell) => (typeof cell?.floor === 'number' ? cell.floor : 0);
    const cellKey = (x, y, floor = 0) => `${x},${y},${floor}`;

    const field = fight.field;
    const terrainByKey = new Map((field?.terrain ?? []).map((t) => [cellKey(t.x, t.y, cellFloor(t)), t]));
    const effectsByKey = new Map();
    for (const eff of field?.effects ?? []) {
      for (const cell of eff.cells ?? []) {
        const key = cellKey(cell.x, cell.y, cellFloor(cell));
        if (!effectsByKey.has(key)) effectsByKey.set(key, []);
        effectsByKey.get(key).push(eff);
      }
    }
    const memberByCell = new Map();
    for (const m of members) {
      if (!m.defeated && !m.escaped && m.position) {
        memberByCell.set(cellKey(m.position.x, m.position.y, cellFloor(m.position)), m);
      }
    }

    // 1. Tactical overhead / live in-place grid layer (projected 3D floor quads!)
    if (isTacticalStyle && field?.hasGrid) {
      const freeMoveMap = new Map();
      if (isMoveMode) {
        for (const mv of activeAction.freeMoves ?? []) {
          freeMoveMap.set(cellKey(mv.destination.x, mv.destination.y, cellFloor(mv.destination)), mv);
        }
      }

      const floorHeightByKey = new Map();
      if (Array.isArray(field.floorLevels)) {
        for (const fl of field.floorLevels) {
          floorHeightByKey.set(cellKey(fl.x, fl.y, cellFloor(fl)), fl.height);
        }
      }

      const inPlaceOriginX = fight.inPlace ? (fight.worldOrigin?.x ?? 0) : 0;
      const inPlaceOriginY = fight.inPlace ? (fight.worldOrigin?.y ?? 0) : 0;
      const groundAtCell = (cx, cy, floor = 0) => {
        const exact = floorHeightByKey.get(cellKey(cx, cy, floor));
        if (typeof exact === 'number') return exact;
        if (!fight.inPlace || !Array.isArray(field.groundHeights)) return 0;
        const idx = cy * field.width + cx;
        return typeof field.groundHeights[idx] === 'number' ? field.groundHeights[idx] : 0;
      };

      const cellPolygonPoints = (cx, cy, floor = 0) => {
        const wx = inPlaceOriginX + cx;
        const wz = inPlaceOriginY + cy;
        const gy = groundAtCell(cx, cy, floor) + (fight.inPlace ? 0.03 : 0.01);
        const c0 = projectWorld(wx, gy, wz, fight, aspect);
        const c1 = projectWorld(wx + 1, gy, wz, fight, aspect);
        const c2 = projectWorld(wx + 1, gy, wz + 1, fight, aspect);
        const c3 = projectWorld(wx, gy, wz + 1, fight, aspect);
        if (!c0 || !c1 || !c2 || !c3) return null;
        return `${(c0.u * w).toFixed(1)},${(c0.v * h).toFixed(1)} ${(c1.u * w).toFixed(1)},${(c1.v * h).toFixed(1)} ${(c2.u * w).toFixed(1)},${(c2.v * h).toFixed(1)} ${(c3.u * w).toFixed(1)},${(c3.v * h).toFixed(1)}`;
      };

      const gridGroup = svgEl('g', { class: 'gb-grid-layer' });
      const hoverPathGroup = svgEl('g', { class: 'gb-hover-path-layer', 'pointer-events': 'none' });
      const drawPathInto = (container, move, isLocked) => {
        container.replaceChildren();
        if (!move || !actor?.position || !move.path?.length) return;
        const steps = [actor.position, ...move.path];
        const coords = steps
          .map((cell) => projectWorld(
            inPlaceOriginX + cell.x + 0.5,
            groundAtCell(cell.x, cell.y, cellFloor(cell)) + (fight.inPlace ? 0.06 : 0.04),
            inPlaceOriginY + cell.y + 0.5,
            fight,
            aspect,
          ))
          .filter(Boolean)
          .map((p) => [p.u * w, p.v * h]);
        if (coords.length < 2) return;

        container.append(svgEl('polyline', {
          points: coords.map(([px, py]) => `${px.toFixed(1)},${py.toFixed(1)}`).join(' '),
          class: isLocked ? 'gb-move-path gb-move-path-locked' : 'gb-move-path',
        }));
        for (let i = 1; i < coords.length; i++) {
          const [px, py] = coords[i];
          const isLast = i === coords.length - 1;
          container.append(svgEl('circle', {
            cx: px.toFixed(1),
            cy: py.toFixed(1),
            r: isLast ? 7 : 3.5,
            class: isLast ? 'gb-move-end' : 'gb-move-dot',
          }));
        }
        const [ex, ey] = coords[coords.length - 1];
        container.append(svgEl('rect', {
          x: (ex - 36).toFixed(1),
          y: (ey - 30).toFixed(1),
          width: 72,
          height: 18,
          rx: 4,
          class: 'gb-move-pill-bg',
        }));
        container.append(svgEl('text', {
          x: ex.toFixed(1),
          y: (ey - 17).toFixed(1),
          'text-anchor': 'middle',
          class: 'gb-move-pill-text',
        }, isLocked ? `✓ ${move.cost} step${move.cost === 1 ? '' : 's'}` : `${move.cost} step${move.cost === 1 ? '' : 's'}`));
      };

      const actorFloor = cellFloor(actor?.position);
      const cellsToRender = [];
      const renderedKeys = new Set();
      const addCellToRender = (x, y, floor) => {
        const k = cellKey(x, y, floor);
        if (!renderedKeys.has(k)) {
          renderedKeys.add(k);
          cellsToRender.push({ x, y, floor, key: k });
        }
      };

      if (floorHeightByKey.size > 0) {
        // Render reachable cross-story destinations (e.g. ladder/stair landings on other floors) first,
        // then render the active actor's own story on top so upper-story quads are clickable over lower ground.
        if (isMoveMode) {
          for (const mv of activeAction.freeMoves ?? []) {
            const f = cellFloor(mv.destination);
            if (f !== actorFloor) addCellToRender(mv.destination.x, mv.destination.y, f);
          }
        }
        for (const fl of field.floorLevels) {
          const f = cellFloor(fl);
          if (f === actorFloor) addCellToRender(fl.x, fl.y, f);
        }
      } else {
        for (let y = 0; y < field.depth; y++) {
          for (let x = 0; x < field.width; x++) {
            addCellToRender(x, y, 0);
          }
        }
      }

      for (const { x, y, floor, key } of cellsToRender) {
        {
          const pts = cellPolygonPoints(x, y, floor);
          if (!pts) continue;
          const terrain = terrainByKey.get(key) ?? null;
          const cellEffects = effectsByKey.get(key) ?? [];
          const occupant = memberByCell.get(key) ?? null;
          const isActorCell = actor?.position
            && actor.position.x === x
            && actor.position.y === y
            && cellFloor(actor.position) === floor;
          const moveOption = isMoveMode ? freeMoveMap.get(key) ?? null : null;
          const isPreviewDest = Boolean(
            isMoveMode
            && selection.previewMove
            && selection.previewMove.destination.x === x
            && selection.previewMove.destination.y === y
            && cellFloor(selection.previewMove.destination) === floor,
          );

          let cls = 'gb-grid-cell';
          if (isActorCell) cls += ' gb-grid-actor';
          if (isMoveMode) {
            if (isPreviewDest) cls += ' gb-grid-dest';
            else if (moveOption) cls += ' gb-grid-reach';
            else if (terrain && !terrain.passable) cls += ' gb-grid-blocked';
            else cls += ' gb-grid-dim';
          }

          const polyAttrs = {
            points: pts,
            class: cls,
            'data-grid-x': x,
            'data-grid-y': y,
            ...(floor !== 0 ? { 'data-grid-floor': floor } : {}),
          };
          if (cellEffects.length > 0) {
            const topEffect = cellEffects[cellEffects.length - 1];
            polyAttrs['data-field-kind'] = topEffect.kind;
            if (topEffect.color) {
              polyAttrs.style = `fill: ${topEffect.color}; fill-opacity: 0.28; stroke: ${topEffect.color};`;
            }
          }
          const poly = svgEl('polygon', polyAttrs);
          const titleParts = [];
          if (terrain) {
            const notes = [];
            if (!terrain.passable) notes.push('impassable');
            else if (terrain.cost > 1) notes.push(`rough ground (cost ${terrain.cost})`);
            if (terrain.blocksSight) notes.push('blocks sight');
            titleParts.push(notes.length ? `${terrain.name} — ${notes.join(', ')}` : terrain.name);
          }
          for (const eff of cellEffects) {
            const flags = [];
            if (eff.blocksMovement) flags.push('impassable');
            if (eff.blocksSight) flags.push('blocks sight');
            const detail = `${eff.remainingRounds} round${eff.remainingRounds === 1 ? '' : 's'}${flags.length ? `, ${flags.join(', ')}` : ''}`;
            titleParts.push(`${eff.name} (${detail})`);
          }
          if (titleParts.length > 0) {
            poly.append(svgEl('title', {}, titleParts.join(' · ')));
          }

          if (isMoveMode) {
            poly.addEventListener('mouseenter', () => {
              hoverCellKey = key;
              if (moveOption && !isPreviewDest) {
                poly.classList.add('gb-grid-hover');
                if (!selection.previewMove) {
                  drawPathInto(hoverPathGroup, moveOption, false);
                }
              }
            });
            poly.addEventListener('mouseleave', () => {
              poly.classList.remove('gb-grid-hover');
              if (hoverCellKey === key) {
                hoverCellKey = null;
                if (!selection.previewMove) {
                  hoverPathGroup.replaceChildren();
                }
              }
            });
            poly.addEventListener('click', (event) => {
              event.stopPropagation();
              const pt = clientToLocal(event);
              if (moveOption) {
                if (isPreviewDest) {
                  controls.confirmMove(moveOption);
                } else {
                  controls.setPreviewMove(moveOption);
                }
                return;
              }
              if (isActorCell) {
                spawnFloatAt(pt.x, pt.y, 'Already on this square', 'error');
              } else if (terrain && !terrain.passable) {
                spawnFloatAt(pt.x, pt.y, `Blocked by ${terrain.name}`, 'error');
              } else if (occupant) {
                spawnFloatAt(pt.x, pt.y, `Occupied by ${occupant.name}`, 'error');
              } else {
                const dist = actor?.position ? gridDistance(actor.position, { x, y }, field.metric) : null;
                spawnFloatAt(pt.x, pt.y, dist ? `Out of movement range (${dist} away)` : 'Out of movement range', 'error');
              }
            });
          }

          gridGroup.append(poly);
        }
      }
      svg.append(gridGroup);

      if (isMoveMode && selection.previewMove) {
        drawPathInto(hoverPathGroup, selection.previewMove, true);
      } else if (isMoveMode && hoverCellKey && freeMoveMap.has(hoverCellKey)) {
        drawPathInto(hoverPathGroup, freeMoveMap.get(hoverCellKey), false);
      }
      svg.append(hoverPathGroup);
    }

    // 2. Unit hitboxes & target reticles (all 3 combat modes: tactical, first_person, side_view)
    const legalTargetIds = new Set((activeAction?.targets ?? []).map((t) => t.id));
    const selectedTargetIds = new Set(selection.selectedTargets ?? []);
    const unitGroup = svgEl('g', { class: 'gb-unit-layer' });
    const isLiveAreaCamera = !fight?.camera?.orthographic && Array.isArray(fight?.camera?.position) && fight.camera.position.length === 3;
    const unitScale = isLiveAreaCamera ? (fight.camera.figureScale ?? 1) : 1;
    const camPos = isLiveAreaCamera ? fight.camera.position : null;
    const camYawRad = isLiveAreaCamera ? ((fight.camera.yaw ?? 0) * Math.PI) / 180 : 0;
    const camSinY = Math.sin(camYawRad);
    const camCosY = Math.cos(camYawRad);
    const projectedUnits = [];

    for (const member of members) {
      if (member.defeated || member.escaped || !member.worldPos) continue;
      // In first-person stage/backdrop mode (non-in-place), only enemies stand in the 3D view.
      if (!fight.inPlace && fight.presentation === 'first_person' && member.side === 0) continue;

      const basePt = projectWorld(member.worldPos.x, member.worldPos.y + 0.04 * unitScale, member.worldPos.z, fight, aspect);
      const midPt = projectWorld(member.worldPos.x, member.worldPos.y + 0.52 * unitScale, member.worldPos.z, fight, aspect);
      const headPt = projectWorld(member.worldPos.x, member.worldPos.y + 1.02 * unitScale, member.worldPos.z, fight, aspect);
      if (!basePt || !midPt || !headPt) continue;

      const cx = midPt.u * w;
      const cy = midPt.v * h;
      const bx = basePt.u * w;
      const by = basePt.v * h;
      const hitH = Math.max(36, Math.abs(by - headPt.v * h) * 1.15);
      const hitW = isTacticalStyle ? Math.max(30, hitH * 0.72) : Math.max(54, hitH * 0.65);
      const depthXZ = camPos
        ? (member.worldPos.x - camPos[0]) * camSinY - (member.worldPos.z - camPos[2]) * camCosY
        : 0;
      projectedUnits.push({ member, cx, cy, bx, by, hitH, hitW, depthXZ });
    }

    if (isLiveAreaCamera && fight.presentation === 'first_person' && projectedUnits.length > 1) {
      // Draw rear-row hitboxes before front-row hitboxes and only clamp same-row neighbors (#13300).
      projectedUnits.sort((a, b) => b.depthXZ - a.depthXZ);
      for (const unit of projectedUnits) {
        let minDx = Infinity;
        for (const other of projectedUnits) {
          if (other === unit) continue;
          if (Math.abs(other.depthXZ - unit.depthXZ) <= 0.04
            && Math.abs(other.cy - unit.cy) < Math.max(unit.hitH, other.hitH) * 0.6) {
            minDx = Math.min(minDx, Math.abs(other.cx - unit.cx));
          }
        }
        if (Number.isFinite(minDx) && minDx > 1) {
          unit.hitW = Math.min(unit.hitW, Math.max(24, minDx * 0.92));
        }
      }
    }

    for (const { member, cx, cy, bx, by, hitH, hitW } of projectedUnits) {
      const isActing = member.id === actorId;
      const isLegal = isTargetingMode && !unavailableAction && legalTargetIds.has(member.id);
      const isSelected = selectedTargetIds.has(member.id);

      const g = svgEl('g', {
        class: `gb-unit-hit${isLegal ? ' gb-unit-legal' : ''}${isSelected ? ' gb-unit-selected' : ''}${isActing ? ' gb-unit-acting' : ''}`,
        'data-unit-id': member.id,
        // During tactical Move mode, let grid cells handle clicks cleanly so players can see "Occupied by X" on click.
        'pointer-events': isMoveMode ? 'none' : 'all',
      });

      // Subtle ground ring for active unit or legal target, plus optional skin reticle graphic
      if (isActing || isLegal || isSelected) {
        const ringR = isTacticalStyle ? Math.max(14, hitW * 0.44) : Math.max(22, hitW * 0.42);
        g.append(svgEl('ellipse', {
          cx: bx.toFixed(1),
          cy: by.toFixed(1),
          rx: ringR.toFixed(1),
          ry: (ringR * 0.48).toFixed(1),
          class: isSelected
            ? 'gb-ring-selected'
            : isLegal
              ? (member.side === 0 ? 'gb-ring-ally' : 'gb-ring-enemy')
              : 'gb-ring-active',
        }));
      }

      const reticleUrl = lastView?.skin?.reticle?.url;
      if (reticleUrl && (isLegal || isSelected)) {
        const retSize = Math.max(28, Math.min(54, hitW * 0.56));
        g.append(svgEl('image', {
          href: reticleUrl,
          x: (cx - retSize / 2).toFixed(1),
          y: (cy - retSize / 2).toFixed(1),
          width: retSize.toFixed(1),
          height: retSize.toFixed(1),
          opacity: isSelected ? '0.96' : '0.78',
          'pointer-events': 'none',
          style: `image-rendering:${lastView.skin.reticle.sampling === 'linear' ? 'auto' : 'pixelated'}`,
        }));
      }

      // Clickable transparent hitbox over the sprite
      const rect = svgEl('rect', {
        x: (cx - hitW / 2).toFixed(1),
        y: (cy - hitH / 2).toFixed(1),
        width: hitW.toFixed(1),
        height: hitH.toFixed(1),
        rx: 6,
        fill: 'transparent',
        class: 'gb-unit-box',
      });
      rect.append(svgEl('title', {}, `${member.name}${member.value !== null && member.value !== undefined ? ` (${member.value}${member.max !== null && member.max !== undefined ? `/${member.max}` : ''})` : ''}`));
      g.append(rect);

      if (!isMoveMode) {
        g.addEventListener('click', (event) => {
          event.stopPropagation();
          const pt = clientToLocal(event);
          if (fight.done || !decision) {
            return;
          }
          if (isLegal) {
            controls.pickTarget(member.id);
          } else {
            const msg = explainInvalidUnit(fight, selection, actor, member);
            spawnFloatAt(pt.x, pt.y, msg, 'error');
          }
        });
      }

      unitGroup.append(g);
    }
    svg.append(unitGroup);
  };

  const resized = new ResizeObserver(() => renderOverlay());
  resized.observe(surface);

  const render = (view) => {
    lastView = view;
    renderOverlay();
    emitCombatEvents(view);
  };

  return {
    render,
    refresh: renderOverlay,
    spawnFloatAt,
    spawnOnMember,
    dispose: () => {
      resized.disconnect();
      root.remove();
    },
  };
}
