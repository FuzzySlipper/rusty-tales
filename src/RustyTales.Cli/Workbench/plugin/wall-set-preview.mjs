// Rusty Tales 3D Wall-Set Corridor Preview Plugin for Asset Studio Hub.
// Pure WebGL2 + crisp NEAREST texture filtering by default so tiling/seam issues
// across wall/door/floor/ceiling regions are ruthlessly exposed without smoothing.

import {
  buildCorridorGeometry,
  matchWallSetForAsset,
  mat4LookAt,
  mat4Multiply,
  mat4Perspective,
  normalizeRegions,
  parseWallSetRoute,
} from './wall-set-corridor-math.mjs';

function esc(str) {
  return String(str ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;');
}

const VERT_SRC = `#version 300 es
precision highp float;
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec2 aUv;

uniform mat4 uMvp;
out vec3 vPos;
out vec3 vNormal;
out vec2 vUv;

void main() {
  vPos = aPos;
  vNormal = aNormal;
  vUv = aUv;
  gl_Position = uMvp * vec4(aPos, 1.0);
}
`;

const FRAG_SRC = `#version 300 es
precision highp float;
in vec3 vPos;
in vec3 vNormal;
in vec2 vUv;

uniform sampler2D uAtlas;
uniform int uLightingMode; // 0 = flat unlit, 1 = subtle corridor depth & directional shade
uniform float uExposure;

out vec4 outColor;

void main() {
  vec4 tex = texture(uAtlas, vUv);
  if (uLightingMode == 0) {
    outColor = vec4(tex.rgb * uExposure, 1.0);
    return;
  }
  // Gentle corridor torch-like depth falloff + subtle face normal contrast so geometry reads
  // clearly without crushing dark pixels or hiding texture seam mismatches.
  float dist = max(0.0, -vPos.z);
  float depthAtten = clamp(1.0 - dist * 0.045, 0.58, 1.0);
  vec3 lightDir = normalize(vec3(0.25, 0.45, 0.85));
  float ndl = abs(dot(normalize(vNormal), lightDir));
  float shade = mix(0.84, 1.06, ndl) * depthAtten * uExposure;
  outColor = vec4(tex.rgb * shade, 1.0);
}
`;

const LINE_VERT_SRC = `#version 300 es
precision highp float;
layout(location = 0) in vec3 aPos;
uniform mat4 uMvp;
void main() {
  gl_Position = uMvp * vec4(aPos, 1.0);
}
`;

const LINE_FRAG_SRC = `#version 300 es
precision highp float;
uniform vec4 uColor;
out vec4 outColor;
void main() {
  outColor = uColor;
}
`;

function compileShader(gl, type, source) {
  const sh = gl.createShader(type);
  gl.shaderSource(sh, source);
  gl.compileShader(sh);
  if (!gl.getShaderParameter(sh, gl.COMPILE_STATUS)) {
    const log = gl.getShaderInfoLog(sh) || 'shader compile error';
    gl.deleteShader(sh);
    throw new Error(log);
  }
  return sh;
}

function linkProgram(gl, vsSrc, fsSrc) {
  const vs = compileShader(gl, gl.VERTEX_SHADER, vsSrc);
  const fs = compileShader(gl, gl.FRAGMENT_SHADER, fsSrc);
  const prog = gl.createProgram();
  gl.attachShader(prog, vs);
  gl.attachShader(prog, fs);
  gl.linkProgram(prog);
  gl.deleteShader(vs);
  gl.deleteShader(fs);
  if (!gl.getProgramParameter(prog, gl.LINK_STATUS)) {
    const log = gl.getProgramInfoLog(prog) || 'program link error';
    gl.deleteProgram(prog);
    throw new Error(log);
  }
  return prog;
}

const DEFAULT_CAMERA = {
  targetZ: -2.8,
  targetY: 1.0,
  targetX: 0.0,
  yaw: 0.0,       // radians around Y; 0 looks straight down -Z
  pitch: -0.05,   // radians
  distance: 3.1,  // orbit distance behind target
  fovDeg: 64,
};

export function mountWallSetPreview(container, ctx = {}) {
  const extBase = String(ctx.extBase ?? '').replace(/\/+$/, '');
  const toast = typeof ctx.toast === 'function' ? ctx.toast : () => {};
  const compact = Boolean(ctx.compact);
  const preloadedSets = Array.isArray(ctx.wallSets) ? ctx.wallSets : null;
  const onSelectWallSet = typeof ctx.onSelectWallSet === 'function' ? ctx.onSelectWallSet : null;
  const onOpenFull = typeof ctx.onOpenFull === 'function' ? ctx.onOpenFull : null;

  let disposed = false;
  let wallSets = preloadedSets ? [...preloadedSets] : [];
  let filteredSets = [];
  let selectedId = ctx.wallSet || ctx.asset?.qualifiedId || ctx.asset?.id || '';
  let currentEntry = null;
  let currentImage = null;
  let filterMode = 'nearest'; // 'nearest' (default crisp) | 'linear'
  let seamGrid = true;
  let showDiagonals = false;
  let corridorLength = 3;
  let doorMode = 'end';
  let lightingMode = 1; // 1 = depth shade, 0 = flat unlit
  let exposure = 1.0;
  let cam = { ...DEFAULT_CAMERA };

  if (compact) {
    container.innerHTML = `
      <div data-role="ws-root" style="display:flex;flex-direction:column;width:100%;border:1px solid var(--border,rgba(255,255,255,0.14));border-radius:8px;overflow:hidden;background:#0a0c10;color:#e5e0d5">
        <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;padding:6px 8px;background:#121721;border-bottom:1px solid rgba(255,255,255,0.08);flex-wrap:wrap">
          <strong style="font-size:11.5px">🧱 3D Corridor Preview</strong>
          <div style="display:flex;align-items:center;gap:4px">
            <button type="button" class="as-btn as-btn-sm active" data-act="ws-filter-mode" title="Nearest vs Linear">Nearest</button>
            <button type="button" class="as-btn as-btn-sm active" data-act="ws-seams" title="Toggle 1x1 seam grid (G)">Seams</button>
            <button type="button" class="as-btn as-btn-sm" data-act="ws-reset" title="Reset orbit & zoom (R)">Reset</button>
            ${onOpenFull ? '<button type="button" class="as-btn as-btn-sm as-btn-primary" data-act="ws-open-full" title="Open full-screen Corridor Preview tab">↗ Full</button>' : ''}
          </div>
        </div>
        <div data-role="ws-stage" style="position:relative;width:100%;height:240px;overflow:hidden;background:#080a0e">
          <canvas
            data-role="ws-canvas"
            tabindex="0"
            style="display:block;width:100%;height:100%;cursor:grab;outline:none;image-rendering:pixelated"
          ></canvas>
          <div
            data-role="ws-status"
            style="position:absolute;top:6px;left:6px;pointer-events:none;background:rgba(10,12,16,0.8);border:1px solid rgba(255,255,255,0.1);border-radius:4px;padding:3px 6px;font-size:10px;line-height:1.35"
          >Loading…</div>
          <div
            style="position:absolute;bottom:5px;right:6px;pointer-events:none;background:rgba(10,12,16,0.7);border-radius:4px;padding:2px 5px;font-size:9.5px;color:#a9a295"
          >Drag: orbit · Wheel: zoom</div>
        </div>
        <div data-role="ws-inspector" style="display:flex;align-items:center;gap:8px;padding:6px 8px;border-top:1px solid rgba(255,255,255,0.08);background:#10141c;overflow-x:auto">
          <div data-role="ws-swatches" style="display:flex;align-items:center;gap:6px;flex-shrink:0"></div>
          <div data-role="ws-meta" style="display:none"></div>
        </div>
      </div>
    `;
  } else {
    container.innerHTML = `
    <div data-role="ws-root" style="display:flex;flex-direction:column;width:100%;height:100%;min-height:0;overflow:hidden;background:#0a0c10;color:#e5e0d5">
      <div class="as-toolbar" style="flex-wrap:wrap;gap:6px 8px;padding:6px 12px;flex-shrink:0;border-bottom:1px solid rgba(255,255,255,0.08)">
        <div class="as-toolbar-group" style="gap:6px;flex-wrap:wrap">
          <input
            class="as-select"
            data-role="ws-filter"
            placeholder="Filter wall sets…"
            style="width:140px;font-size:11.5px"
          />
          <select class="as-select" data-role="ws-select" title="Select a wall_set asset" style="min-width:220px;max-width:340px"></select>
          <button type="button" class="as-btn as-btn-sm" data-act="ws-reload" title="Reload wall-set list and bust atlas cache">↻ Reload</button>
        </div>
        <div class="as-toolbar-group" style="gap:6px;flex-wrap:wrap">
          <label class="as-muted" style="font-size:11px;display:flex;align-items:center;gap:4px">
            Cells
            <select class="as-select" data-role="ws-length" style="width:54px">
              <option value="1">1</option>
              <option value="3" selected>3</option>
              <option value="5">5</option>
            </select>
          </label>
          <label class="as-muted" style="font-size:11px;display:flex;align-items:center;gap:4px">
            Door
            <select class="as-select" data-role="ws-door" style="width:88px">
              <option value="end" selected>End Wall</option>
              <option value="side">Side Wall</option>
              <option value="both">Both</option>
              <option value="none">Walls Only</option>
            </select>
          </label>
          <button type="button" class="as-btn as-btn-sm active" data-act="ws-filter-mode" title="Toggle texture filtering (Nearest exposes exact pixels and seam alignment)">Nearest</button>
          <button type="button" class="as-btn as-btn-sm active" data-act="ws-seams" title="Toggle 1x1 tile seam grid overlay (G)">Seam Grid</button>
          <button type="button" class="as-btn as-btn-sm" data-act="ws-wire" title="Toggle quad diagonal wireframe">Wireframe</button>
          <button type="button" class="as-btn as-btn-sm" data-act="ws-light" title="Toggle flat unlit vs subtle corridor shading">Shaded</button>
          <button type="button" class="as-btn as-btn-sm" data-act="ws-zoom-in" title="Zoom in">+</button>
          <button type="button" class="as-btn as-btn-sm" data-act="ws-zoom-out" title="Zoom out">−</button>
          <button type="button" class="as-btn as-btn-sm" data-act="ws-reset" title="Reset orbit & zoom (R)">Reset</button>
        </div>
      </div>

      <div data-role="ws-stage" style="position:relative;flex:1;min-height:240px;width:100%;overflow:hidden;background:#080a0e">
        <canvas
          data-role="ws-canvas"
          tabindex="0"
          style="display:block;width:100%;height:100%;cursor:grab;outline:none;image-rendering:pixelated"
        ></canvas>
        <div
          data-role="ws-status"
          style="position:absolute;top:10px;left:12px;pointer-events:none;background:rgba(10,12,16,0.82);border:1px solid rgba(255,255,255,0.12);border-radius:6px;padding:6px 10px;font-size:11.5px;line-height:1.45;max-width:460px"
        >Loading wall sets…</div>
        <div
          style="position:absolute;bottom:10px;right:12px;pointer-events:none;background:rgba(10,12,16,0.72);border:1px solid rgba(255,255,255,0.08);border-radius:6px;padding:4px 8px;font-size:10.5px;color:#a9a295"
        >Drag: orbit · Wheel: zoom · WASD/Arrows: walk · G: seams · R: reset</div>
      </div>

      <div
        data-role="ws-inspector"
        style="flex-shrink:0;display:flex;align-items:center;gap:14px;padding:8px 12px;border-top:1px solid rgba(255,255,255,0.08);background:#10141c;overflow-x:auto;font-size:11.5px"
      >
        <div data-role="ws-swatches" style="display:flex;align-items:center;gap:10px;flex-shrink:0"></div>
        <div data-role="ws-meta" style="display:flex;flex-direction:column;gap:2px;min-width:200px"></div>
      </div>
    </div>
  `;
  }

  const filterInput = container.querySelector('[data-role="ws-filter"]');
  const selectEl = container.querySelector('[data-role="ws-select"]');
  const lengthEl = container.querySelector('[data-role="ws-length"]');
  const doorEl = container.querySelector('[data-role="ws-door"]');
  const filterModeBtn = container.querySelector('[data-act="ws-filter-mode"]');
  const seamsBtn = container.querySelector('[data-act="ws-seams"]');
  const wireBtn = container.querySelector('[data-act="ws-wire"]');
  const lightBtn = container.querySelector('[data-act="ws-light"]');
  const canvas = container.querySelector('[data-role="ws-canvas"]');
  const statusEl = container.querySelector('[data-role="ws-status"]');
  const swatchesEl = container.querySelector('[data-role="ws-swatches"]');
  const metaEl = container.querySelector('[data-role="ws-meta"]');

  // --- WebGL2 setup ---
  const gl = canvas.getContext('webgl2', { antialias: false, alpha: false, preserveDrawingBuffer: true });
  let meshProg = null;
  let lineProg = null;
  let meshVao = null;
  let posBuf = null;
  let normBuf = null;
  let uvBuf = null;
  let idxBuf = null;
  let indexCount = 0;
  let seamVao = null;
  let seamBuf = null;
  let seamVertexCount = 0;
  let diagVao = null;
  let diagBuf = null;
  let diagVertexCount = 0;
  let texture = null;
  let needsRender = true;
  let rafId = null;

  if (!gl) {
    statusEl.innerHTML = '<strong style="color:#e56b6b">WebGL2 unavailable.</strong> Cannot render 3D corridor preview in this browser context.';
  } else {
    try {
      meshProg = linkProgram(gl, VERT_SRC, FRAG_SRC);
      lineProg = linkProgram(gl, LINE_VERT_SRC, LINE_FRAG_SRC);

      meshVao = gl.createVertexArray();
      posBuf = gl.createBuffer();
      normBuf = gl.createBuffer();
      uvBuf = gl.createBuffer();
      idxBuf = gl.createBuffer();

      seamVao = gl.createVertexArray();
      seamBuf = gl.createBuffer();
      diagVao = gl.createVertexArray();
      diagBuf = gl.createBuffer();

      texture = gl.createTexture();
      gl.bindTexture(gl.TEXTURE_2D, texture);
      // 2x2 magenta/black placeholder checker until an atlas finishes loading.
      gl.texImage2D(
        gl.TEXTURE_2D,
        0,
        gl.RGBA,
        2,
        2,
        0,
        gl.RGBA,
        gl.UNSIGNED_BYTE,
        new Uint8Array([220, 40, 220, 255, 30, 30, 35, 255, 30, 30, 35, 255, 220, 40, 220, 255]),
      );
      applyTextureFilter();
      gl.enable(gl.DEPTH_TEST);
    } catch (e) {
      statusEl.innerHTML = `<strong style="color:#e56b6b">WebGL2 init error:</strong> ${esc(e.message)}`;
    }
  }

  function applyTextureFilter() {
    if (!gl || !texture) return;
    gl.bindTexture(gl.TEXTURE_2D, texture);
    const mode = filterMode === 'nearest' ? gl.NEAREST : gl.LINEAR;
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, mode);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, mode);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    needsRender = true;
  }

  function rebuildMesh() {
    if (!gl || !meshVao || !currentEntry) return;
    const tw = currentImage?.naturalWidth || currentEntry.width || 512;
    const th = currentImage?.naturalHeight || currentEntry.height || 128;
    const geom = buildCorridorGeometry({
      regions: currentEntry.regions,
      texWidth: tw,
      texHeight: th,
      length: corridorLength,
      cellSize: 2.0,
      doorMode,
      insetPx: 0,
    });

    gl.bindVertexArray(meshVao);
    gl.bindBuffer(gl.ARRAY_BUFFER, posBuf);
    gl.bufferData(gl.ARRAY_BUFFER, geom.positions, gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 3, gl.FLOAT, false, 0, 0);

    gl.bindBuffer(gl.ARRAY_BUFFER, normBuf);
    gl.bufferData(gl.ARRAY_BUFFER, geom.normals, gl.STATIC_DRAW);
    gl.enableVertexAttribArray(1);
    gl.vertexAttribPointer(1, 3, gl.FLOAT, false, 0, 0);

    gl.bindBuffer(gl.ARRAY_BUFFER, uvBuf);
    gl.bufferData(gl.ARRAY_BUFFER, geom.uvs, gl.STATIC_DRAW);
    gl.enableVertexAttribArray(2);
    gl.vertexAttribPointer(2, 2, gl.FLOAT, false, 0, 0);

    gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, idxBuf);
    gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, geom.indices, gl.STATIC_DRAW);
    indexCount = geom.indices.length;

    gl.bindVertexArray(seamVao);
    gl.bindBuffer(gl.ARRAY_BUFFER, seamBuf);
    gl.bufferData(gl.ARRAY_BUFFER, geom.seamLines, gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 3, gl.FLOAT, false, 0, 0);
    seamVertexCount = geom.seamLines.length / 3;

    gl.bindVertexArray(diagVao);
    gl.bindBuffer(gl.ARRAY_BUFFER, diagBuf);
    gl.bufferData(gl.ARRAY_BUFFER, geom.diagLines, gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 3, gl.FLOAT, false, 0, 0);
    diagVertexCount = geom.diagLines.length / 3;

    gl.bindVertexArray(null);
    needsRender = true;
  }

  function renderSwatches(entry, img) {
    if (!swatchesEl || !metaEl) return;
    if (!entry) {
      swatchesEl.innerHTML = '';
      metaEl.innerHTML = '<span class="as-muted">No wall_set asset selected.</span>';
      return;
    }

    const regions = normalizeRegions(entry.regions);
    const keys = ['wall', 'door', 'floor', 'ceiling'];
    swatchesEl.innerHTML = keys
      .map((k) => {
        const r = regions[k];
        return `
          <div style="display:flex;flex-direction:column;align-items:center;gap:3px">
            <canvas
              data-swatch="${esc(k)}"
              width="52"
              height="52"
              style="width:52px;height:52px;border:1px solid ${r ? 'rgba(255,255,255,0.2)' : 'rgba(229,107,107,0.6)'};border-radius:4px;background:#080a0e;image-rendering:pixelated"
            ></canvas>
            <span style="font-size:10px;color:#d6d0c4"><strong>${esc(k)}</strong></span>
            <span class="as-mono" style="font-size:9.5px;color:#938c7e">${r ? `${r.x},${r.y} ${r.w}×${r.h}` : 'missing'}</span>
          </div>`;
      })
      .join('');

    if (img) {
      for (const k of keys) {
        const r = regions[k];
        const c = swatchesEl.querySelector(`[data-swatch="${k}"]`);
        if (!c || !r) continue;
        const c2d = c.getContext('2d');
        if (!c2d) continue;
        c2d.imageSmoothingEnabled = false;
        c2d.clearRect(0, 0, c.width, c.height);
        c2d.drawImage(img, r.x, r.y, r.w, r.h, 0, 0, c.width, c.height);
      }
    }

    const dims = img ? `${img.naturalWidth}×${img.naturalHeight}px` : entry.width && entry.height ? `${entry.width}×${entry.height}px` : '—';
    const badge = entry.status
      ? `<span class="as-pill ${entry.status === 'generated' ? 'as-pill-ok' : 'as-pill-muted'}" style="margin-left:6px;font-size:10px">${esc(entry.status)}</span>`
      : '';
    const envs = Array.isArray(entry.envs) && entry.envs.length ? ` · envs: ${entry.envs.join(', ')}` : '';
    metaEl.innerHTML = `
      <div><strong>${esc(entry.qualifiedId)}</strong> <span class="as-muted">— ${esc(entry.label)}</span>${badge}</div>
      <div class="as-mono" style="font-size:10.5px;color:#938c7e">${esc(entry.file)} · ${esc(dims)}${esc(envs)}</div>
      ${entry.notes ? `<div style="font-size:11px;color:#bdb6a7;margin-top:2px">${esc(entry.notes)}</div>` : ''}
    `;
  }

  function updateStatusBanner() {
    if (!statusEl) return;
    if (!currentEntry) {
      statusEl.innerHTML = wallSets.length === 0
        ? 'No <code>wall_set</code> image assets found in this workspace.'
        : 'Select a wall set to preview.';
      return;
    }
    const filterLabel = filterMode === 'nearest' ? 'NEAREST (crisp, unsmoothed)' : 'LINEAR';
    const seamLabel = seamGrid ? (showDiagonals ? 'Seam Grid + Wireframe' : 'Seam Grid ON') : showDiagonals ? 'Wireframe ON' : 'Seams OFF';
    const lightLabel = lightingMode === 0 ? 'Flat Unlit' : 'Corridor Shade';
    statusEl.innerHTML = `
      <div><strong>${esc(currentEntry.qualifiedId)}</strong> · ${esc(currentEntry.label)}</div>
      <div class="as-mono" style="font-size:10.5px;color:#a9a295">${esc(filterLabel)} · ${esc(seamLabel)} · ${esc(lightLabel)}</div>
    `;
  }

  function loadSelectedWallSet(bustCache = false) {
    const entry = wallSets.find((w) => w.qualifiedId === selectedId || w.id === selectedId) || filteredSets[0] || wallSets[0] || null;
    currentEntry = entry;
    if (!entry) {
      currentImage = null;
      renderSwatches(null, null);
      updateStatusBanner();
      return;
    }
    selectedId = entry.qualifiedId;
    if (selectEl && selectEl.value !== selectedId) {
      selectEl.value = selectedId;
    }

    const rawUrl = entry.imageUrl.startsWith('http://') || entry.imageUrl.startsWith('https://')
      ? entry.imageUrl
      : `${extBase}${entry.imageUrl}`;
    const url = bustCache ? `${rawUrl}${rawUrl.includes('?') ? '&' : '?'}t=${Date.now()}` : rawUrl;

    statusEl.innerHTML = `Loading atlas <code>${esc(entry.file)}</code>…`;
    const img = new Image();
    img.crossOrigin = 'anonymous';
    img.onload = () => {
      if (disposed || currentEntry?.qualifiedId !== entry.qualifiedId) return;
      currentImage = img;
      if (gl && texture) {
        gl.bindTexture(gl.TEXTURE_2D, texture);
        gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, false);
        gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, img);
        applyTextureFilter();
      }
      rebuildMesh();
      renderSwatches(entry, img);
      updateStatusBanner();
    };
    img.onerror = () => {
      if (disposed) return;
      currentImage = null;
      renderSwatches(entry, null);
      statusEl.innerHTML = `<strong style="color:#e56b6b">Failed to load atlas:</strong> <code>${esc(entry.file)}</code>`;
    };
    img.src = url;
  }

  function renderSelectOptions() {
    const q = (filterInput?.value || '').trim().toLowerCase();
    filteredSets = !q
      ? wallSets
      : wallSets.filter(
          (w) =>
            w.qualifiedId.toLowerCase().includes(q) ||
            (w.label || '').toLowerCase().includes(q) ||
            (w.file || '').toLowerCase().includes(q) ||
            (Array.isArray(w.envs) && w.envs.some((e) => e.toLowerCase().includes(q))),
        );

    if (!selectEl) return;
    if (filteredSets.length === 0) {
      selectEl.innerHTML = '<option value="">(no matching wall sets)</option>';
      return;
    }

    selectEl.innerHTML = filteredSets
      .map((w) => {
        const tag = w.status ? ` [${w.status}]` : '';
        return `<option value="${esc(w.qualifiedId)}" ${w.qualifiedId === selectedId ? 'selected' : ''}>${esc(w.qualifiedId)} — ${esc(w.label)}${esc(tag)}</option>`;
      })
      .join('');
  }

  async function fetchWallSets(bustCache = false) {
    try {
      const res = await fetch(`${extBase}/api/wall-sets`);
      const data = await res.json();
      if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
      wallSets = Array.isArray(data.wallSets) ? data.wallSets : [];
      if (disposed) return;

      // Prefer requested asset, else first generated asset, else first asset.
      if (!selectedId || !wallSets.some((w) => w.qualifiedId === selectedId || w.id === selectedId)) {
        const generated = wallSets.find((w) => w.status === 'generated');
        selectedId = generated?.qualifiedId || wallSets[0]?.qualifiedId || '';
      }
      renderSelectOptions();
      loadSelectedWallSet(bustCache);
    } catch (e) {
      if (!disposed) {
        statusEl.innerHTML = `<strong style="color:#e56b6b">Could not load wall sets:</strong> ${esc(e.message)}`;
      }
    }
  }

  function computeCameraEye() {
    const cp = Math.cos(cam.pitch);
    const sp = Math.sin(cam.pitch);
    const cy = Math.cos(cam.yaw);
    const sy = Math.sin(cam.yaw);
    // Target sits down the corridor; orbit places eye behind target along +Z rotated by yaw/pitch.
    const ex = cam.targetX + cam.distance * cp * sy;
    const ey = cam.targetY - cam.distance * sp;
    const ez = cam.targetZ + cam.distance * cp * cy;
    return [ex, ey, ez];
  }

  function resizeCanvas() {
    if (!gl || !canvas) return false;
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const rect = canvas.getBoundingClientRect();
    const w = Math.max(1, Math.round(rect.width * dpr));
    const h = Math.max(1, Math.round(rect.height * dpr));
    if (canvas.width !== w || canvas.height !== h) {
      canvas.width = w;
      canvas.height = h;
      needsRender = true;
      return true;
    }
    return false;
  }

  function drawFrame() {
    if (disposed) return;
    rafId = window.requestAnimationFrame(drawFrame);
    if (!gl || !meshProg || !lineProg) return;
    resizeCanvas();
    if (!needsRender) return;
    needsRender = false;

    gl.viewport(0, 0, canvas.width, canvas.height);
    gl.clearColor(0.04, 0.05, 0.07, 1.0);
    gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);

    if (indexCount === 0) return;

    const aspect = canvas.width / Math.max(1, canvas.height);
    const proj = mat4Perspective((cam.fovDeg * Math.PI) / 180, aspect, 0.05, 60.0);
    const eye = computeCameraEye();
    const view = mat4LookAt(eye, [cam.targetX, cam.targetY, cam.targetZ], [0, 1, 0]);
    const mvp = mat4Multiply(proj, view);

    gl.useProgram(meshProg);
    gl.uniformMatrix4fv(gl.getUniformLocation(meshProg, 'uMvp'), false, mvp);
    gl.uniform1i(gl.getUniformLocation(meshProg, 'uAtlas'), 0);
    gl.uniform1i(gl.getUniformLocation(meshProg, 'uLightingMode'), lightingMode);
    gl.uniform1f(gl.getUniformLocation(meshProg, 'uExposure'), exposure);

    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, texture);
    gl.bindVertexArray(meshVao);
    gl.drawElements(gl.TRIANGLES, indexCount, gl.UNSIGNED_SHORT, 0);

    if ((seamGrid || showDiagonals) && (seamVertexCount > 0 || diagVertexCount > 0)) {
      gl.useProgram(lineProg);
      gl.uniformMatrix4fv(gl.getUniformLocation(lineProg, 'uMvp'), false, mvp);
      const uColor = gl.getUniformLocation(lineProg, 'uColor');
      if (seamGrid && seamVertexCount > 0) {
        gl.uniform4f(uColor, 0.25, 0.92, 0.95, 0.92);
        gl.bindVertexArray(seamVao);
        gl.drawArrays(gl.LINES, 0, seamVertexCount);
      }
      if (showDiagonals && diagVertexCount > 0) {
        gl.uniform4f(uColor, 1.0, 0.72, 0.24, 0.75);
        gl.bindVertexArray(diagVao);
        gl.drawArrays(gl.LINES, 0, diagVertexCount);
      }
    }

    gl.bindVertexArray(null);
  }

  function resetCamera() {
    const zSpan = corridorLength * 2.0;
    cam = {
      ...DEFAULT_CAMERA,
      targetZ: -Math.min(zSpan * 0.55, 3.2),
      distance: Math.min(zSpan * 0.52 + 1.1, 3.3),
    };
    needsRender = true;
  }

  function zoomBy(delta) {
    cam.distance = Math.max(0.45, Math.min(9.0, cam.distance + delta));
    needsRender = true;
  }

  // --- Pointer orbit & wheel zoom ---
  let dragging = false;
  let lastX = 0;
  let lastY = 0;

  const onPointerDown = (ev) => {
    if (ev.button !== 0) return;
    dragging = true;
    lastX = ev.clientX;
    lastY = ev.clientY;
    canvas.style.cursor = 'grabbing';
    canvas.focus();
    canvas.setPointerCapture?.(ev.pointerId);
  };
  const onPointerMove = (ev) => {
    if (!dragging) return;
    const dx = ev.clientX - lastX;
    const dy = ev.clientY - lastY;
    lastX = ev.clientX;
    lastY = ev.clientY;
    cam.yaw -= dx * 0.008;
    cam.pitch = Math.max(-1.25, Math.min(1.25, cam.pitch + dy * 0.008));
    needsRender = true;
  };
  const onPointerUp = (ev) => {
    if (!dragging) return;
    dragging = false;
    canvas.style.cursor = 'grab';
    canvas.releasePointerCapture?.(ev.pointerId);
  };
  const onWheel = (ev) => {
    ev.preventDefault();
    zoomBy(Math.sign(ev.deltaY) * 0.3);
  };
  const onKeyDown = (ev) => {
    const k = ev.key.toLowerCase();
    const step = 0.35;
    if (k === 'r') {
      resetCamera();
    } else if (k === 'g') {
      seamGrid = !seamGrid;
      seamsBtn?.classList.toggle('active', seamGrid);
      updateStatusBanner();
      needsRender = true;
    } else if (k === 'w' || ev.key === 'ArrowUp') {
      ev.preventDefault();
      cam.targetZ = Math.max(-corridorLength * 2.0 + 0.35, cam.targetZ - step);
      needsRender = true;
    } else if (k === 's' || ev.key === 'ArrowDown') {
      ev.preventDefault();
      cam.targetZ = Math.min(0.6, cam.targetZ + step);
      needsRender = true;
    } else if (k === 'a' || ev.key === 'ArrowLeft') {
      ev.preventDefault();
      cam.yaw += 0.14;
      needsRender = true;
    } else if (k === 'd' || ev.key === 'ArrowRight') {
      ev.preventDefault();
      cam.yaw -= 0.14;
      needsRender = true;
    }
  };

  canvas.addEventListener('pointerdown', onPointerDown);
  canvas.addEventListener('pointermove', onPointerMove);
  canvas.addEventListener('pointerup', onPointerUp);
  canvas.addEventListener('pointercancel', onPointerUp);
  canvas.addEventListener('wheel', onWheel, { passive: false });
  canvas.addEventListener('keydown', onKeyDown);

  filterInput?.addEventListener('input', () => {
    renderSelectOptions();
  });
  selectEl?.addEventListener('change', () => {
    selectedId = selectEl.value;
    loadSelectedWallSet(false);
    if (onSelectWallSet && selectedId) onSelectWallSet(selectedId);
  });
  lengthEl?.addEventListener('change', () => {
    corridorLength = Number.parseInt(lengthEl.value, 10) || 3;
    rebuildMesh();
    resetCamera();
  });
  doorEl?.addEventListener('change', () => {
    doorMode = doorEl.value || 'end';
    rebuildMesh();
  });
  filterModeBtn?.addEventListener('click', () => {
    filterMode = filterMode === 'nearest' ? 'linear' : 'nearest';
    filterModeBtn.textContent = filterMode === 'nearest' ? 'Nearest' : 'Linear';
    filterModeBtn.classList.toggle('active', filterMode === 'nearest');
    applyTextureFilter();
    updateStatusBanner();
  });
  seamsBtn?.addEventListener('click', () => {
    seamGrid = !seamGrid;
    seamsBtn.classList.toggle('active', seamGrid);
    updateStatusBanner();
    needsRender = true;
  });
  wireBtn?.addEventListener('click', () => {
    showDiagonals = !showDiagonals;
    wireBtn.classList.toggle('active', showDiagonals);
    updateStatusBanner();
    needsRender = true;
  });
  lightBtn?.addEventListener('click', () => {
    lightingMode = lightingMode === 1 ? 0 : 1;
    lightBtn.textContent = lightingMode === 1 ? 'Shaded' : 'Unlit';
    lightBtn.classList.toggle('active', lightingMode === 0);
    updateStatusBanner();
    needsRender = true;
  });
  container.querySelector('[data-act="ws-zoom-in"]')?.addEventListener('click', () => zoomBy(-0.45));
  container.querySelector('[data-act="ws-zoom-out"]')?.addEventListener('click', () => zoomBy(0.45));
  container.querySelector('[data-act="ws-reset"]')?.addEventListener('click', () => resetCamera());
  container.querySelector('[data-act="ws-reload"]')?.addEventListener('click', () => {
    toast('Reloading wall sets…');
    void fetchWallSets(true);
  });
  container.querySelector('[data-act="ws-open-full"]')?.addEventListener('click', () => {
    if (onOpenFull && currentEntry) onOpenFull(currentEntry);
  });

  const resizeObserver = typeof ResizeObserver !== 'undefined'
    ? new ResizeObserver(() => { needsRender = true; })
    : null;
  resizeObserver?.observe(canvas);

  resetCamera();
  if (preloadedSets) {
    renderSelectOptions();
    loadSelectedWallSet(false);
  } else {
    void fetchWallSets(false);
  }
  rafId = window.requestAnimationFrame(drawFrame);

  const selectWallSet = (id) => {
    if (!id) return;
    selectedId = id;
    if (wallSets.length > 0) {
      renderSelectOptions();
      loadSelectedWallSet(false);
    }
  };

  if (typeof ctx.onReady === 'function') {
    ctx.onReady({ selectWallSet });
  }

  return () => {
    disposed = true;
    if (rafId !== null) window.cancelAnimationFrame(rafId);
    resizeObserver?.disconnect();
    canvas.removeEventListener('pointerdown', onPointerDown);
    canvas.removeEventListener('pointermove', onPointerMove);
    canvas.removeEventListener('pointerup', onPointerUp);
    canvas.removeEventListener('pointercancel', onPointerUp);
    canvas.removeEventListener('wheel', onWheel);
    canvas.removeEventListener('keydown', onKeyDown);
    if (gl) {
      if (texture) gl.deleteTexture(texture);
      if (posBuf) gl.deleteBuffer(posBuf);
      if (normBuf) gl.deleteBuffer(normBuf);
      if (uvBuf) gl.deleteBuffer(uvBuf);
      if (idxBuf) gl.deleteBuffer(idxBuf);
      if (seamBuf) gl.deleteBuffer(seamBuf);
      if (diagBuf) gl.deleteBuffer(diagBuf);
      if (meshVao) gl.deleteVertexArray(meshVao);
      if (seamVao) gl.deleteVertexArray(seamVao);
      if (diagVao) gl.deleteVertexArray(diagVao);
      if (meshProg) gl.deleteProgram(meshProg);
      if (lineProg) gl.deleteProgram(lineProg);
    }
  };
}

export function mount(container, ctx = {}) {
  const initialRoute = parseWallSetRoute(ctx.route);
  let controller = null;
  const dispose = mountWallSetPreview(container, {
    ...ctx,
    wallSet: initialRoute.wallSetId || ctx.wallSet || '',
    onReady: (ctrl) => {
      controller = ctrl;
    },
    onSelectWallSet: (id) => {
      ctx.navigate?.(`/wall-sets/${encodeURIComponent(id)}`, { replace: true });
    },
  });
  const unsubscribeRoute = typeof ctx.onRouteChange === 'function'
    ? ctx.onRouteChange((nextRoute) => {
        const parsed = parseWallSetRoute(nextRoute);
        if (parsed.wallSetId && controller) {
          controller.selectWallSet(parsed.wallSetId);
        }
      })
    : null;
  return () => {
    if (typeof unsubscribeRoute === 'function') unsubscribeRoute();
    dispose();
  };
}

export async function mountInspector(container, ctx) {
  if (!ctx?.asset || !ctx?.extBase) return undefined;
  let wallSets = [];
  try {
    const res = await fetch(`${ctx.extBase}/api/wall-sets`);
    if (!res.ok) return undefined;
    const data = await res.json();
    wallSets = Array.isArray(data.wallSets) ? data.wallSets : [];
  } catch {
    return undefined;
  }

  const matched = matchWallSetForAsset(wallSets, ctx.asset);
  if (!matched) return undefined;

  return mountWallSetPreview(container, {
    ...ctx,
    compact: true,
    wallSets,
    wallSet: matched.qualifiedId,
    onOpenFull: (entry) => {
      const target = `/wall-sets/${encodeURIComponent(entry.qualifiedId)}`;
      if (typeof ctx.openPlugin === 'function') {
        ctx.openPlugin(ctx.pluginId || 'wall-set-3d', target);
      } else if (typeof ctx.navigate === 'function') {
        ctx.navigate(target);
      }
    },
  });
}

export default mount;
