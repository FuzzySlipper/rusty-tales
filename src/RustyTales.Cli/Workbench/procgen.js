// The Workbench's procedural generation view: pick a generator, seed and
// instance; step through the canvas after each layer; change a layer's values
// and see it run again; compare two seeds; write the changes into the
// generator file. Every run and write goes through /api/procgen, which runs
// the same Core generator as `tales gen`, and shows the matching command.
(() => {
  const view = document.getElementById("view-procgen");
  if (!view) return;

  const $ = (id) => document.getElementById(id);
  const ps = {
    list: [],
    gen: null,
    seed: 1,
    seedB: null,
    instance: "main",
    params: {}, // run params, as --param gives them; only those unlike the generator's are sent
    edits: new Map(), // path -> value as sent (JSON text, or text that isn't JSON)
    layer: -1, // trace index; -1 follows the last layer
    show: "terrain",
    features: true,
    edges: true,
    runA: null,
    runB: null,
    runToken: 0,
    timer: null,
    pins: [],
    saved: null,
  };

  const PASSABLE = ["#8d8270", "#6f9a55", "#5f8fb8", "#b0804f", "#9a6fb8", "#b0a24f", "#5fb0a0"];
  const SOLID = ["#3b4150", "#2c3a4f", "#4a3b50", "#50453b"];
  const RAMP = [[16, 33, 61], [61, 196, 171], [228, 169, 76]];

  function el(tag, attrs = {}, text = null) {
    const node = document.createElement(tag);
    for (const [k, v] of Object.entries(attrs)) {
      if (v === null || v === undefined || v === false) continue;
      if (k === "class") node.className = v;
      else node.setAttribute(k, v === true ? "" : String(v));
    }
    if (text !== null) node.textContent = text;
    return node;
  }

  async function postJson(url, body) {
    const res = await fetch(url, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
    return res.json();
  }

  // ---------- generators ----------

  async function loadList(keep) {
    try {
      const res = await fetch("api/procgen");
      const data = await res.json();
      ps.list = data.generators || [];
    } catch {
      ps.list = [];
    }
    $("tab-procgen-count").textContent = String(ps.list.length);
    renderList();
    const current = keep && ps.gen && ps.list.find((g) => g.id === ps.gen.id);
    if (current) {
      ps.gen = current;
      for (const name of Object.keys(ps.params)) if (!(name in current.parameters)) delete ps.params[name];
      for (const [name, value] of Object.entries(current.parameters)) if (!(name in ps.params)) ps.params[name] = value;
      renderParams();
      renderFields();
    } else if (ps.list.length) {
      select(ps.list[0].id);
    } else {
      $("procgen-empty").hidden = false;
    }
  }

  function renderList() {
    const list = $("procgen-list");
    list.innerHTML = "";
    for (const gen of ps.list) {
      const row = el("li", { class: `item-row${ps.gen?.id === gen.id ? " active" : ""}`, "data-generator": gen.id });
      const top = el("div", { class: "item-row-top" });
      top.appendChild(el("span", { class: "item-row-name" }, gen.name));
      top.appendChild(el("span", { class: "pill pill-muted" }, gen.view.replace("_", " ")));
      row.appendChild(top);
      row.appendChild(el("span", { class: "item-row-sub" }, `${gen.id} · ${gen.size[0]}×${gen.size[1]} · ${gen.layers.length} layers`));
      row.addEventListener("click", () => select(gen.id));
      list.appendChild(row);
    }
  }

  function select(id) {
    ps.gen = ps.list.find((g) => g.id === id) || null;
    if (!ps.gen) return;
    ps.edits.clear();
    ps.saved = null;
    const recipe = ps.gen.recipes?.[0];
    ps.seed = recipe?.seed ?? 1;
    ps.instance = recipe?.instance ?? "main";
    ps.params = { ...ps.gen.parameters, ...(recipe?.parameters || {}) };
    ps.layer = -1;
    $("procgen-seed").value = String(ps.seed);
    $("procgen-instance").value = ps.instance;
    $("procgen-title").textContent = ps.gen.name;
    $("procgen-meta").textContent = `${ps.gen.qualifiedId} · ${ps.gen.file}${recipe ? ` · baked with seed ${recipe.seed} into ${recipe.out}` : ""}`;
    $("procgen-empty").hidden = true;
    renderList();
    renderParams();
    renderShowOptions();
    renderFields();
    loadPins();
    run();
  }

  function renderParams() {
    const holder = $("procgen-params");
    holder.innerHTML = "";
    for (const [name, value] of Object.entries(ps.params)) {
      const label = el("label", { class: "procgen-label" }, `${name} `);
      const input = el("input", { class: "search-input procgen-seed", type: "number", step: "any", value, "data-param": name });
      input.addEventListener("input", () => {
        if (input.value === "") return;
        ps.params[name] = Number(input.value);
        input.classList.toggle("changed", ps.params[name] !== ps.gen.parameters[name]);
        schedule();
      });
      input.classList.toggle("changed", value !== ps.gen.parameters[name]);
      label.appendChild(input);
      holder.appendChild(label);
    }
  }

  function runParams() {
    const given = {};
    for (const [name, value] of Object.entries(ps.params)) {
      if (value !== ps.gen.parameters[name]) given[name] = value;
    }
    return given;
  }

  // ---------- running ----------

  function editList() {
    return [...ps.edits].map(([path, value]) => `${path}=${value}`);
  }

  function runOne(seed) {
    return postJson("api/procgen/run", { generator: ps.gen.id, seed, instance: ps.instance, params: runParams(), edits: editList() })
      .catch((err) => ({ ok: false, error: err.message }));
  }

  function schedule() {
    clearTimeout(ps.timer);
    ps.timer = setTimeout(run, 250);
  }

  async function run() {
    if (!ps.gen) return;
    const token = ++ps.runToken;
    $("procgen-status").textContent = "Running…";
    const [a, b] = await Promise.all([runOne(ps.seed), ps.seedB === null ? Promise.resolve(null) : runOne(ps.seedB)]);
    if (token !== ps.runToken) return;
    ps.runA = a;
    ps.runB = b;
    renderShowOptions();
    renderScrubber();
    draw();
    renderStatus();
    renderChanges();
  }

  function traceLength() {
    return ps.runA?.layers?.length || ps.gen?.layers.length || 0;
  }

  function layerIndex() {
    const n = traceLength();
    return ps.layer < 0 || ps.layer >= n ? n - 1 : ps.layer;
  }

  function setLayer(index) {
    ps.layer = index >= traceLength() - 1 ? -1 : Math.max(0, index);
    renderScrubber();
    draw();
    highlightLayer();
  }

  function renderScrubber() {
    const n = traceLength();
    const range = $("procgen-layer");
    range.max = String(Math.max(0, n - 1));
    range.value = String(layerIndex());
    const layer = ps.runA?.layers?.[layerIndex()] || ps.gen?.layers[layerIndex()];
    $("procgen-layer-label").textContent = layer
      ? `${layerIndex() + 1}/${n} · after ${layer.id} (${layer.step})${layer.skipped ? " · skipped: its when didn't hold" : ""}`
      : "";
    highlightLayer();
  }

  function renderStatus() {
    const status = $("procgen-status");
    status.innerHTML = "";
    status.classList.toggle("procgen-status-error", !!ps.runA && !ps.runA.ok);
    const a = ps.runA;
    if (!a) return;
    if (a.ok) {
      status.appendChild(el("span", {}, `Attempt ${a.attempt} passed its checks.`));
      for (const failure of a.failures || []) {
        status.appendChild(el("div", { class: "procgen-failure" }, `Attempt ${failure.attempt} failed ${failure.check}: ${failure.message}`));
      }
    } else {
      status.appendChild(el("div", {}, a.error || "The run failed."));
      for (const d of a.diagnostics || []) {
        if (d.message === a.error) continue;
        status.appendChild(el("div", { class: "procgen-failure" }, `${d.rule} ${d.path || ""}: ${d.message}`));
      }
      if (a.layers?.length) {
        status.appendChild(el("div", { class: "procgen-failure" }, "Showing attempt 1 without its checks."));
      }
    }
    if (ps.runB && !ps.runB.ok) {
      status.appendChild(el("div", { class: "procgen-failure" }, `Seed ${ps.seedB}: ${ps.runB.error}`));
    }
    $("procgen-command").textContent = [a.command, ps.runB?.command].filter(Boolean).join("\n");
  }

  // ---------- drawing ----------

  function renderShowOptions() {
    const select = $("procgen-show");
    const channels = Object.keys(ps.runA?.layers?.[layerIndex()]?.canvas?.channels || {});
    const options = ["terrain", "regions", ...channels.map((c) => `channel:${c}`)];
    if (select.dataset.options === options.join("|")) return;
    select.dataset.options = options.join("|");
    select.innerHTML = "";
    for (const option of options) {
      select.appendChild(el("option", { value: option }, option.startsWith("channel:") ? `Channel: ${option.slice(8)}` : option === "terrain" ? "Terrain" : "Regions"));
    }
    select.value = options.includes(ps.show) ? ps.show : "terrain";
    ps.show = select.value;
  }

  function terrainColors() {
    const colors = {};
    let passable = 0;
    let solid = 0;
    for (const terrain of ps.gen?.terrains || []) {
      colors[terrain.glyph] = terrain.color || (terrain.solid ? SOLID[solid++ % SOLID.length] : PASSABLE[passable++ % PASSABLE.length]);
    }
    return colors;
  }

  function ramp(v) {
    const t = Math.max(0, Math.min(1, v)) * 2;
    const [from, to] = t <= 1 ? [RAMP[0], RAMP[1]] : [RAMP[1], RAMP[2]];
    const f = t <= 1 ? t : t - 1;
    return `rgb(${from.map((c, i) => Math.round(c + (to[i] - c) * f)).join(",")})`;
  }

  function hue(text) {
    let h = 0;
    for (const ch of text) h = (h * 31 + ch.charCodeAt(0)) % 360;
    return h;
  }

  function cellSize(canvas) {
    const shell = $("procgen-canvases");
    const columns = ps.seedB === null ? 1 : 2;
    const available = Math.max(120, (shell.clientWidth - 24 * columns) / columns);
    const tall = Math.max(120, shell.clientHeight - 40);
    return Math.max(4, Math.min(36, Math.floor(Math.min(available / canvas.width, tall / canvas.height))));
  }

  function draw() {
    drawRun($("procgen-canvas-a"), $("procgen-caption-a"), ps.runA, ps.seed);
    $("procgen-fig-b").hidden = ps.seedB === null;
    if (ps.seedB !== null) drawRun($("procgen-canvas-b"), $("procgen-caption-b"), ps.runB, ps.seedB);
    renderLegend();
  }

  function drawRun(canvasEl, caption, runResult, seed) {
    const ctx = canvasEl.getContext("2d");
    const layers = runResult?.layers;
    if (!layers?.length) {
      canvasEl.width = 1;
      canvasEl.height = 1;
      caption.textContent = runResult ? `seed ${seed} · nothing to show` : "";
      return;
    }
    const index = Math.min(layerIndex(), layers.length - 1);
    const layer = layers[index];
    const c = layer.canvas;
    const size = cellSize(c);
    canvasEl.width = c.width * size;
    canvasEl.height = c.height * size;
    canvasEl.dataset.size = String(size);
    canvasEl._procgen = c;
    const colors = terrainColors();
    const channel = ps.show.startsWith("channel:") ? c.channels[ps.show.slice(8)] : null;
    for (let y = 0; y < c.height; y++) {
      for (let x = 0; x < c.width; x++) {
        const glyph = c.rows[y][x];
        let fill = colors[glyph] || "#555";
        if (ps.show === "regions") {
          const region = c.regions[y][x];
          fill = region > 0 ? `hsl(${(region * 67) % 360} 55% 50%)` : (ps.gen.terrains.find((t) => t.glyph === glyph)?.solid ? "#232833" : "#3a4150");
        } else if (channel) {
          fill = ramp(channel[y][x]);
        }
        ctx.fillStyle = fill;
        ctx.fillRect(x * size, y * size, size, size);
        if (ps.show === "terrain" && size >= 14) {
          ctx.fillStyle = "rgba(10, 12, 16, 0.55)";
          ctx.font = `${Math.floor(size * 0.55)}px ui-monospace, monospace`;
          ctx.textAlign = "center";
          ctx.textBaseline = "middle";
          ctx.fillText(glyph, x * size + size / 2, y * size + size / 2 + 1);
        }
      }
    }
    if (size >= 8) {
      ctx.strokeStyle = "rgba(0, 0, 0, 0.18)";
      ctx.lineWidth = 1;
      for (let x = 1; x < c.width; x++) {
        ctx.beginPath();
        ctx.moveTo(x * size + 0.5, 0);
        ctx.lineTo(x * size + 0.5, c.height * size);
        ctx.stroke();
      }
      for (let y = 1; y < c.height; y++) {
        ctx.beginPath();
        ctx.moveTo(0, y * size + 0.5);
        ctx.lineTo(c.width * size, y * size + 0.5);
        ctx.stroke();
      }
    }
    for (const [x, y] of c.locked || []) {
      ctx.strokeStyle = "rgba(255, 255, 255, 0.35)";
      ctx.beginPath();
      ctx.moveTo(x * size, (y + 1) * size);
      ctx.lineTo((x + 1) * size, y * size);
      ctx.stroke();
    }
    if (ps.edges) {
      for (const edge of c.edges || []) {
        const [ax, ay] = edge.a;
        const [bx, by] = edge.b;
        const vertical = ay === by;
        const px = vertical ? Math.max(ax, bx) * size : Math.min(ax, bx) * size;
        const py = vertical ? Math.min(ay, by) * size : Math.max(ay, by) * size;
        ctx.strokeStyle = edge.mark === "door" ? "#e4a94c" : edge.mark === "wall" ? "#ece6d9" : "#3dc4ab";
        ctx.lineWidth = edge.mark === "open" ? 1 : Math.max(2, size / 6);
        ctx.beginPath();
        if (vertical) {
          ctx.moveTo(px, py + size * 0.15);
          ctx.lineTo(px, py + size * 0.85);
        } else {
          ctx.moveTo(px + size * 0.15, py);
          ctx.lineTo(px + size * 0.85, py);
        }
        ctx.stroke();
      }
    }
    if (ps.features) {
      for (const feature of c.features || []) {
        const cx = feature.x * size + size / 2;
        const cy = feature.y * size + size / 2;
        ctx.fillStyle = `hsl(${hue(feature.kind)} 80% 62%)`;
        ctx.strokeStyle = "#0f1217";
        ctx.lineWidth = 2;
        ctx.beginPath();
        ctx.arc(cx, cy, Math.max(3, size * 0.34), 0, Math.PI * 2);
        ctx.fill();
        ctx.stroke();
        if (size >= 14) {
          ctx.fillStyle = "#0f1217";
          ctx.font = `bold ${Math.floor(size * 0.42)}px ui-sans-serif, sans-serif`;
          ctx.textAlign = "center";
          ctx.textBaseline = "middle";
          ctx.fillText(feature.kind[0].toUpperCase(), cx, cy + 1);
        }
      }
    }
    const unchecked = runResult.ok ? `attempt ${runResult.attempt}` : "attempt 1 unchecked";
    caption.textContent = `seed ${seed} · ${unchecked} · after ${layer.id} (${layer.step})${layer.skipped ? " · skipped" : ""}`;
  }

  function renderLegend() {
    const legend = $("procgen-legend");
    legend.innerHTML = "";
    const c = ps.runA?.layers?.[Math.min(layerIndex(), (ps.runA?.layers?.length || 1) - 1)]?.canvas;
    if (!c || !ps.gen) return;
    if (ps.show === "terrain") {
      const colors = terrainColors();
      for (const terrain of ps.gen.terrains) {
        const count = c.rows.reduce((n, row) => n + [...row].filter((g) => g === terrain.glyph).length, 0);
        const chip = el("span", { class: "legend-chip" });
        const swatch = el("i", { class: "swatch" });
        swatch.style.background = colors[terrain.glyph];
        chip.appendChild(swatch);
        chip.appendChild(document.createTextNode(`${terrain.glyph} ${terrain.name}${terrain.solid ? " (solid)" : ""} · ${count}`));
        legend.appendChild(chip);
      }
    } else if (ps.show === "regions") {
      const regions = new Set(c.regions.flat().filter((r) => r > 0));
      legend.appendChild(el("span", { class: "legend-chip" }, `${regions.size} region${regions.size === 1 ? "" : "s"} (one colour each; grey is none)`));
    } else {
      legend.appendChild(el("span", { class: "legend-chip procgen-ramp" }, `${ps.show.slice(8)}: 0`));
      legend.appendChild(el("span", { class: "legend-chip" }, "→ 1"));
    }
    const kinds = {};
    for (const feature of c.features || []) kinds[feature.kind] = (kinds[feature.kind] || 0) + 1;
    for (const [kind, count] of Object.entries(kinds)) {
      const chip = el("span", { class: "legend-chip" });
      const dot = el("i", { class: "dot" });
      dot.style.background = `hsl(${hue(kind)} 80% 62%)`;
      chip.appendChild(dot);
      chip.appendChild(document.createTextNode(`${kind}${count > 1 ? ` ×${count}` : ""}`));
      legend.appendChild(chip);
    }
  }

  function hover(event) {
    const canvasEl = event.currentTarget;
    const c = canvasEl._procgen;
    if (!c) return;
    const size = Number(canvasEl.dataset.size);
    const rect = canvasEl.getBoundingClientRect();
    const x = Math.floor(((event.clientX - rect.left) * (canvasEl.width / rect.width)) / size);
    const y = Math.floor(((event.clientY - rect.top) * (canvasEl.height / rect.height)) / size);
    if (x < 0 || y < 0 || x >= c.width || y >= c.height) return;
    const terrain = ps.gen.terrains.find((t) => t.glyph === c.rows[y][x]);
    const parts = [`(${x}, ${y})`, terrain ? terrain.name : c.rows[y][x]];
    if (c.regions[y][x] > 0) parts.push(`region ${c.regions[y][x]}`);
    for (const [name, values] of Object.entries(c.channels)) parts.push(`${name} ${values[y][x].toFixed(2)}`);
    for (const feature of c.features.filter((f) => f.x === x && f.y === y)) parts.push(feature.kind);
    if ((c.locked || []).some(([lx, ly]) => lx === x && ly === y)) parts.push("locked");
    $("procgen-hover").textContent = parts.join(" · ");
  }

  // ---------- fields ----------

  function original(path) {
    return ps.gen.fields.find((f) => f.path === path)?.value;
  }

  function setEdit(path, sent, same) {
    if (same) ps.edits.delete(path);
    else ps.edits.set(path, sent);
    ps.saved = null;
    schedule();
    renderChanges();
  }

  function fieldInput(field) {
    const path = field.path;
    const edited = ps.edits.has(path);
    if (typeof field.value === "number") {
      const input = el("input", { class: `search-input procgen-input${edited ? " changed" : ""}`, type: "number", step: "any", value: edited ? ps.edits.get(path) : field.value, "data-path": path });
      input.addEventListener("input", () => {
        if (input.value === "") return;
        input.classList.toggle("changed", Number(input.value) !== field.value);
        setEdit(path, input.value, Number(input.value) === field.value);
      });
      return input;
    }
    if (typeof field.value === "boolean") {
      const input = el("input", { type: "checkbox", "data-path": path });
      input.checked = edited ? ps.edits.get(path) === "true" : field.value;
      input.addEventListener("change", () => setEdit(path, input.checked ? "true" : "false", input.checked === field.value));
      return input;
    }
    const current = edited ? JSON.parse(ps.edits.get(path)) : field.value;
    const input = el("input", { class: `search-input procgen-input procgen-text${edited ? " changed" : ""}`, type: "text", value: current, "data-path": path, spellcheck: "false" });
    input.addEventListener("change", () => {
      input.classList.toggle("changed", input.value !== field.value);
      setEdit(path, JSON.stringify(input.value), input.value === field.value);
    });
    return input;
  }

  function renderFields() {
    const body = $("procgen-fields");
    body.innerHTML = "";
    if (!ps.gen) return;
    const groups = [{ title: "Generator", note: "Canvas size, attempts and params.", match: (p) => !p.startsWith("$.layers["), index: null }];
    ps.gen.layers.forEach((layer) => groups.push({
      title: `${layer.index + 1} · ${layer.id}`,
      step: layer.step,
      note: layer.note,
      match: (p) => p.startsWith(`$.layers[${layer.index}].`),
      prefix: `$.layers[${layer.index}].`,
      index: layer.index,
    }));
    for (const group of groups) {
      const section = el("section", { class: "procgen-group", "data-layer": group.index ?? "" });
      const head = el("div", { class: "procgen-group-head" });
      head.appendChild(el("strong", {}, group.title));
      if (group.step) head.appendChild(el("span", { class: "pill pill-muted" }, group.step));
      if (group.index !== null) {
        head.classList.add("clickable");
        head.title = "Show the canvas after this layer";
        head.addEventListener("click", () => setLayer(group.index));
      }
      section.appendChild(head);
      if (group.note) section.appendChild(el("div", { class: "procgen-note" }, group.note));
      const fields = ps.gen.fields.filter((f) => group.match(f.path));
      for (const field of fields) {
        const row = el("label", { class: "procgen-field" });
        row.appendChild(el("span", { class: "procgen-field-name", title: field.path }, group.prefix ? field.path.slice(group.prefix.length) : field.path.slice(2)));
        row.appendChild(fieldInput(field));
        section.appendChild(row);
      }
      if (!fields.length) section.appendChild(el("div", { class: "procgen-note" }, "Nothing to tune here."));
      body.appendChild(section);
    }
    highlightLayer();
  }

  function highlightLayer() {
    const traced = ps.runA?.layers?.[layerIndex()];
    const index = traced ? ps.gen?.layers.findIndex((l) => l.id === traced.id) : layerIndex();
    document.querySelectorAll("#procgen-fields .procgen-group").forEach((section) => {
      const active = section.dataset.layer === String(index);
      if (active && !section.classList.contains("active") && view.classList.contains("active")) {
        section.scrollIntoView({ block: "nearest" });
      }
      section.classList.toggle("active", active);
    });
  }

  function renderChanges() {
    const pill = $("procgen-save-state");
    const n = ps.edits.size;
    pill.textContent = n ? `${n} unsaved change${n === 1 ? "" : "s"}` : ps.saved ? "written" : "saved";
    pill.className = `pill ${n ? "pill-warn" : "pill-ok"}`;
    $("btn-procgen-write").disabled = n === 0;
    $("btn-procgen-revert").disabled = n === 0;
    const list = $("procgen-changes");
    list.innerHTML = "";
    for (const [path, value] of ps.edits) {
      const chip = el("li", { class: "procgen-change" });
      chip.appendChild(el("code", {}, `${path}=${value}`));
      const remove = el("button", { class: "btn btn-sm", type: "button", title: "Drop this change" }, "✕");
      remove.addEventListener("click", () => {
        ps.edits.delete(path);
        renderFields();
        renderChanges();
        schedule();
      });
      chip.appendChild(remove);
      list.appendChild(chip);
    }
    const result = $("procgen-save-result");
    result.innerHTML = "";
    if (ps.saved) {
      result.appendChild(el("div", {}, `Wrote ${ps.saved.changes.length} change${ps.saved.changes.length === 1 ? "" : "s"} into ${ps.saved.file}; the module validates with them.`));
      result.appendChild(el("code", { class: "procgen-command-line" }, ps.saved.command));
      if (ps.saved.rebake?.length) {
        result.appendChild(el("div", {}, "Baked areas keep the old result until baked again:"));
        for (const command of ps.saved.rebake) result.appendChild(el("code", { class: "procgen-command-line" }, command));
      }
    }
  }

  async function write() {
    if (!ps.edits.size) return;
    const result = await postJson("api/procgen/save", { generator: ps.gen.id, edits: editList() });
    if (!result.ok) {
      $("procgen-status").textContent = result.error + (result.diagnostics ? ` ${result.diagnostics.map((d) => `${d.path}: ${d.message}`).join(" ")}` : "");
      $("procgen-status").classList.add("procgen-status-error");
      return;
    }
    ps.saved = result;
    ps.edits.clear();
    await loadList(true);
    renderChanges();
    loadPins();
    run();
  }

  function addCustom() {
    const input = $("procgen-custom");
    const text = input.value.trim();
    const equals = text.indexOf("=");
    if (equals <= 0 || !text.startsWith("$")) {
      $("procgen-status").textContent = "A change is <path>=<value>, such as $.layers[2].tries=20.";
      return;
    }
    ps.edits.set(text.slice(0, equals).trim(), text.slice(equals + 1).trim());
    input.value = "";
    renderFields();
    renderChanges();
    schedule();
  }

  // ---------- review pins ----------

  async function loadPins() {
    if (!ps.gen) return;
    try {
      const data = await (await fetch("api/reviews")).json();
      ps.pins = (data.pins || []).filter((pin) => pin.targetKind === "definition" && pin.target === ps.gen.reviewTarget);
    } catch {
      ps.pins = [];
    }
    const list = $("procgen-pins");
    list.innerHTML = "";
    for (const pin of ps.pins) {
      const item = el("li", { class: "procgen-pin" });
      item.appendChild(el("span", { class: `pill ${pin.status === "approved" ? "pill-ok" : pin.status === "resolved" ? "pill-muted" : "pill-warn"}` }, pin.stale ? `${pin.status} (stale)` : pin.status));
      item.appendChild(el("span", {}, pin.note || "(no note)"));
      list.appendChild(item);
    }
    if (!ps.pins.length) list.appendChild(el("li", { class: "procgen-note" }, "No review pins on this generator."));
  }

  async function pin() {
    const note = $("procgen-pin-note").value.trim();
    const status = $("procgen-pin-status").value;
    const res = await fetch("api/reviews", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ targetKind: "definition", target: ps.gen.reviewTarget, status, note, author: "human" }),
    });
    if (res.ok) $("procgen-pin-note").value = "";
    loadPins();
  }

  // ---------- controls ----------

  function readSeed(id) {
    const value = $(id).value.trim();
    return /^\d+$/.test(value) ? Number(value) : null;
  }

  $("procgen-seed").addEventListener("change", () => {
    ps.seed = readSeed("procgen-seed") ?? ps.seed;
    $("procgen-seed").value = String(ps.seed);
    run();
  });
  $("btn-procgen-prev-seed").addEventListener("click", () => {
    ps.seed = Math.max(0, ps.seed - 1);
    $("procgen-seed").value = String(ps.seed);
    run();
  });
  $("btn-procgen-next-seed").addEventListener("click", () => {
    ps.seed += 1;
    $("procgen-seed").value = String(ps.seed);
    run();
  });
  $("btn-procgen-reseed").addEventListener("click", () => {
    ps.seed = 1 + Math.floor(Math.random() * 99999);
    $("procgen-seed").value = String(ps.seed);
    run();
  });
  $("procgen-seed-b").addEventListener("change", () => {
    ps.seedB = readSeed("procgen-seed-b");
    run();
  });
  $("procgen-instance").addEventListener("change", () => {
    ps.instance = $("procgen-instance").value.trim() || "main";
    run();
  });
  $("procgen-show").addEventListener("change", () => {
    ps.show = $("procgen-show").value;
    draw();
  });
  $("chk-procgen-features").addEventListener("change", (e) => {
    ps.features = e.target.checked;
    draw();
  });
  $("chk-procgen-edges").addEventListener("change", (e) => {
    ps.edges = e.target.checked;
    draw();
  });
  $("procgen-layer").addEventListener("input", (e) => setLayer(Number(e.target.value)));
  $("btn-procgen-layer-prev").addEventListener("click", () => setLayer(layerIndex() - 1));
  $("btn-procgen-layer-next").addEventListener("click", () => setLayer(layerIndex() + 1));
  $("btn-procgen-write").addEventListener("click", write);
  $("btn-procgen-revert").addEventListener("click", () => {
    ps.edits.clear();
    renderFields();
    renderChanges();
    run();
  });
  $("btn-procgen-custom").addEventListener("click", addCustom);
  $("procgen-custom").addEventListener("keydown", (e) => {
    if (e.key === "Enter") addCustom();
  });
  $("btn-procgen-copy").addEventListener("click", () => navigator.clipboard?.writeText($("procgen-command").textContent));
  $("btn-procgen-pin").addEventListener("click", pin);
  for (const id of ["procgen-canvas-a", "procgen-canvas-b"]) $(id).addEventListener("mousemove", hover);
  document.addEventListener("keydown", (e) => {
    if (!view.classList.contains("active") || e.target.closest("input, select, textarea")) return;
    if (e.key === "ArrowLeft" || e.key === "[") setLayer(layerIndex() - 1);
    if (e.key === "ArrowRight" || e.key === "]") setLayer(layerIndex() + 1);
  });
  new ResizeObserver(() => {
    if (view.classList.contains("active") && ps.runA) draw();
  }).observe($("procgen-canvases"));

  loadList(false);
})();
