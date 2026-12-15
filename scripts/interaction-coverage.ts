#!/usr/bin/env node
/**
 * Persistent SQLite Combinatorial Coverage DB & Model B (Interaction Fallback Resolver)
 * collector, audit ledger, and JIT rule crystallizer.
 *
 * Uses built-in Node 24 `node:sqlite` (zero external npm dependencies).
 *
 * Subcommands:
 *   scan           Scan module JSON dirs, populate combinatorial matrix, mark authored rules
 *   ingest-unmapped Import player/agent `unmapped_intent` rows from Model A JSONL runs
 *   probe          Label pending frontier tuples via multi-provider teachers with closed-vocab validation
 *   status         Show coverage counts, verdict mix, blast-radius risk breakdown, and audit queue
 *   audit-report   Write Markdown review report (risky pyro/spread proposals, missing_vocabulary gaps, matched rules)
 *   adjudicate     Record human/author audit decision (approved_bake | approved_train | rejected_invalid)
 *   export-rules   Crystallize `approved_bake` rows into valid Tales `interactions.json` rule definitions
 *   export-sft     Export balanced Model B chat SFT JSONL (turning `rejected_invalid` into hard negatives!)
 */

import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import {
  MODEL_B_SYSTEM_PROMPT,
  type InteractionTuple,
  type ModelBMatched,
  type ModelBOutput,
  type ModuleVocabulary,
  buildCrystallizedRule,
  buildModelBChatMessages,
  findEntity,
  findMatchingAuthoredRule,
  formatClosedVocabularyBlock,
  formatModelBUserPrompt,
  scanModuleVocabulary,
  validateModelBOutput,
} from "./interaction-coverage-core.ts";

const DEFAULT_DB = ".runtime/interaction-coverage/coverage.sqlite";

function openDb(dbPath: string): DatabaseSync {
  fs.mkdirSync(path.dirname(path.resolve(dbPath)), { recursive: true });
  const db = new DatabaseSync(dbPath);
  db.exec(`
    PRAGMA journal_mode = WAL;
    CREATE TABLE IF NOT EXISTS modules (
      module_id TEXT PRIMARY KEY,
      dirs_json TEXT NOT NULL,
      vocab_json TEXT NOT NULL,
      updated_at TEXT NOT NULL
    );
    CREATE TABLE IF NOT EXISTS tuples (
      id INTEGER PRIMARY KEY AUTOINCREMENT,
      tuple_key TEXT NOT NULL UNIQUE,
      module_id TEXT NOT NULL,
      verb TEXT NOT NULL,
      subject_id TEXT,
      subject_cond TEXT,
      target_id TEXT NOT NULL,
      target_kind TEXT NOT NULL,
      target_cond TEXT,
      source TEXT NOT NULL,
      priority INTEGER NOT NULL DEFAULT 10,
      status TEXT NOT NULL DEFAULT 'pending',
      authored_rule_id TEXT,
      verdict TEXT,
      blast_radius TEXT DEFAULT 'none',
      label_json TEXT,
      proposed_rule_json TEXT,
      provider TEXT,
      audit_status TEXT NOT NULL DEFAULT 'pending',
      audit_note TEXT,
      updated_at TEXT NOT NULL
    );
    CREATE INDEX IF NOT EXISTS idx_tuples_mod_status ON tuples(module_id, status, priority DESC);
    CREATE INDEX IF NOT EXISTS idx_tuples_audit ON tuples(module_id, audit_status, blast_radius);
  `);
  return db;
}

function makeTupleKey(t: InteractionTuple): string {
  return [
    t.moduleId,
    t.verb.toLowerCase(),
    t.subjectId || "-",
    t.subjectCond || "-",
    t.targetKind,
    t.targetId,
    t.targetCond || "-",
  ].join("|");
}

function parseFlags(argv: string[]): { cmd: string; flags: Map<string, string>; positional: string[] } {
  const cmd = argv[0] || "help";
  const flags = new Map<string, string>();
  const positional: string[] = [];
  for (let i = 1; i < argv.length; i++) {
    const a = argv[i];
    if (a.startsWith("--") && i + 1 < argv.length && !argv[i + 1].startsWith("--")) {
      flags.set(a.slice(2), argv[++i]);
    } else if (a.startsWith("--")) {
      flags.set(a.slice(2), "true");
    } else {
      positional.push(a);
    }
  }
  return { cmd, flags, positional };
}

let cachedDeepSeekKey: string | null = null;
function getDeepSeekKey(): string {
  if (cachedDeepSeekKey) return cachedDeepSeekKey;
  if (process.env.DEEPSEEK_API_KEY) {
    cachedDeepSeekKey = process.env.DEEPSEEK_API_KEY;
    return cachedDeepSeekKey;
  }
  const authPath = path.join(os.homedir(), ".pi/agent/auth.json");
  const auth = JSON.parse(fs.readFileSync(authPath, "utf8"));
  const key = auth?.deepseek?.key;
  if (!key) throw new Error("Missing deepseek API key in ~/.pi/agent/auth.json");
  cachedDeepSeekKey = String(key);
  return cachedDeepSeekKey;
}

async function callOpenAICompat(
  baseUrl: string,
  model: string,
  apiKey: string | null,
  systemPrompt: string,
  userPrompt: string,
  extraBody?: Record<string, unknown>,
): Promise<string> {
  const url = `${baseUrl.replace(/\/+$/, "")}/chat/completions`;
  const headers: Record<string, string> = { "Content-Type": "application/json" };
  if (apiKey) headers.Authorization = `Bearer ${apiKey}`;

  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 120_000);
  try {
    const res = await fetch(url, {
      method: "POST",
      headers,
      body: JSON.stringify({
        model,
        messages: [
          { role: "system", content: systemPrompt },
          { role: "user", content: userPrompt },
        ],
        temperature: 0.15,
        max_tokens: 3200,
        ...(extraBody || {}),
      }),
      signal: controller.signal,
    });
    const text = await res.text();
    if (!res.ok) throw new Error(`HTTP ${res.status} from ${url}: ${text.slice(0, 260)}`);
    const json = JSON.parse(text);
    const content = json?.choices?.[0]?.message?.content;
    if (typeof content !== "string" || !content.trim()) {
      throw new Error(`Empty response from ${model}: ${text.slice(0, 260)}`);
    }
    return content;
  } finally {
    clearTimeout(timer);
  }
}

async function callProvider(spec: string, systemPrompt: string, userPrompt: string): Promise<string> {
  const idx = spec.indexOf(":");
  if (idx < 0) throw new Error(`Invalid provider spec '${spec}'`);
  const kind = spec.slice(0, idx).toLowerCase();
  const rest = spec.slice(idx + 1);

  if (kind === "deepseek") {
    return callOpenAICompat("https://api.deepseek.com/v1", rest, getDeepSeekKey(), systemPrompt, userPrompt);
  }
  if (kind === "m5") {
    return callOpenAICompat(
      "http://192.168.1.24:13305/api/v1",
      rest,
      "lemonade",
      systemPrompt,
      userPrompt,
      { chat_template_kwargs: { enable_thinking: false } },
    );
  }
  if (kind === "nimo") {
    return callOpenAICompat(
      "http://192.168.1.23:13305/api/v1",
      rest,
      "lemonade",
      systemPrompt,
      userPrompt,
      { chat_template_kwargs: { enable_thinking: false } },
    );
  }
  if (kind === "agy") {
    const combined = `${systemPrompt}\n\n---\n\n${userPrompt}`;
    const res = spawnSync(
      "agy",
      ["--model", rest, "--disable-slash-commands", "--output-format", "text", `-p=${combined}`],
      { encoding: "utf8", timeout: 120_000, maxBuffer: 4 * 1024 * 1024 },
    );
    if (res.status !== 0) {
      throw new Error(`agy (${rest}) failed (${res.status}): ${(res.stderr || res.stdout || "").slice(0, 300)}`);
    }
    return String(res.stdout || "").trim();
  }
  if (kind === "claude") {
    const res = spawnSync(
      "claude",
      [
        "-p",
        "--model",
        rest,
        "--tools",
        "",
        "--no-session-persistence",
        "--output-format",
        "text",
        "--system-prompt",
        systemPrompt,
      ],
      { input: userPrompt, encoding: "utf8", timeout: 120_000, maxBuffer: 4 * 1024 * 1024 },
    );
    if (res.status !== 0) {
      throw new Error(`claude (${rest}) failed (${res.status}): ${(res.stderr || res.stdout || "").slice(0, 300)}`);
    }
    return String(res.stdout || "").trim();
  }
  if (kind === "codex") {
    const tmpOut = path.join(os.tmpdir(), `codex-cov-${process.pid}-${Date.now()}.txt`);
    try {
      const res = spawnSync(
        "codex",
        [
          "exec",
          "--ephemeral",
          "--skip-git-repo-check",
          "-s",
          "read-only",
          "-m",
          rest,
          "-c",
          "model_reasoning_effort=low",
          "-o",
          tmpOut,
          "-",
        ],
        { input: `${systemPrompt}\n\n---\n\n${userPrompt}`, encoding: "utf8", timeout: 150_000 },
      );
      if (res.status !== 0) throw new Error(`codex (${rest}) failed: ${(res.stderr || "").slice(0, 300)}`);
      return fs.existsSync(tmpOut) ? fs.readFileSync(tmpOut, "utf8").trim() : String(res.stdout || "").trim();
    } finally {
      try {
        if (fs.existsSync(tmpOut)) fs.unlinkSync(tmpOut);
      } catch {
        // ignore
      }
    }
  }
  throw new Error(`Unknown provider '${kind}'`);
}

function extractJsonArray(raw: string): any[] {
  const cleaned = raw
    .replace(/<think>[\s\S]*?<\/think>/gi, "")
    .replace(/```(?:json)?/gi, "")
    .trim();
  const s = cleaned.indexOf("[");
  if (s < 0) throw new Error(`No JSON array in response: ${cleaned.slice(0, 220)}`);
  let depth = 0;
  let inStr = false;
  let esc = false;
  let end = -1;
  for (let i = s; i < cleaned.length; i++) {
    const ch = cleaned[i];
    if (inStr) {
      if (esc) esc = false;
      else if (ch === "\\") esc = true;
      else if (ch === '"') inStr = false;
    } else {
      if (ch === '"') inStr = true;
      else if (ch === "[") depth++;
      else if (ch === "]") {
        depth--;
        if (depth === 0) {
          end = i;
          break;
        }
      }
    }
  }
  if (end <= s) throw new Error(`Unclosed JSON array in response: ${cleaned.slice(0, 220)}`);
  const parsed = JSON.parse(cleaned.slice(s, end + 1));
  if (!Array.isArray(parsed)) throw new Error("Not a JSON array");
  return parsed;
}

/**
 * Computes a heuristic interestingness priority (1..100) for a candidate matrix tuple
 * so frontier probing hits physically interesting/ambiguous pairs early while still
 * keeping plenty of dull negatives in the mix.
 */
function scoreTuplePriority(vocab: ModuleVocabulary, t: InteractionTuple): number {
  const subj = findEntity(vocab, t.subjectId, "item");
  const targ = findEntity(vocab, t.targetId, t.targetKind);
  let score = 20;
  if (t.targetCond || t.subjectCond) score += 25;
  if (t.targetKind === "object") score += 15;
  if (t.targetKind === "actor") score += 10;

  const sTags = new Set(subj?.tags || []);
  const tTags = new Set(targ?.tags || []);
  const sId = (subj?.id || "").toLowerCase();
  const tId = (targ?.id || "").toLowerCase();

  // Elemental / tool / fuel / liquid / food interactions get top priority
  if (/water|bucket|flask|oil|flint|spark|frost|gust|axe|hammer|sickle|honey|dough|flour|charcoal|ore|ingot|sword/.test(sId)) {
    score += 15;
  }
  if (sTags.has("igniter") || sTags.has("fuel") || tTags.has("flammable") || tTags.has("fuel") || tTags.has("forge") || tTags.has("oven")) {
    score += 20;
  }
  if (/forge|oven|well|sink|mill|hive|anvil|door|window|crate|wardrobe|curtain|wheat|flour|dough|charcoal|ingot|kindling|letter/.test(tId)) {
    score += 12;
  }
  if (t.verb !== "use") score += 18;
  return Math.min(95, score);
}

function cmdScan(db: DatabaseSync, flags: Map<string, string>) {
  const moduleId = flags.get("module");
  const dirsRaw = flags.get("dirs");
  if (!moduleId || !dirsRaw) {
    throw new Error("scan requires --module <id> --dirs <dir1,dir2,...>");
  }
  const dirs = dirsRaw.split(",").map((d) => path.resolve(d.trim())).filter(Boolean);
  const vocab = scanModuleVocabulary(moduleId, dirs);
  const now = new Date().toISOString();

  db.prepare(
    `INSERT INTO modules(module_id, dirs_json, vocab_json, updated_at)
     VALUES (?, ?, ?, ?)
     ON CONFLICT(module_id) DO UPDATE SET dirs_json=excluded.dirs_json, vocab_json=excluded.vocab_json, updated_at=excluded.updated_at`,
  ).run(moduleId, JSON.stringify(dirs), JSON.stringify(vocab), now);

  const insertStmt = db.prepare(`
    INSERT INTO tuples (
      tuple_key, module_id, verb, subject_id, subject_cond, target_id, target_kind, target_cond,
      source, priority, status, authored_rule_id, verdict, blast_radius, audit_status, updated_at
    ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
    ON CONFLICT(tuple_key) DO UPDATE SET
      authored_rule_id = COALESCE(excluded.authored_rule_id, tuples.authored_rule_id),
      status = CASE WHEN excluded.status = 'authored' THEN 'authored' ELSE tuples.status END,
      verdict = CASE WHEN excluded.status = 'authored' THEN 'authored' ELSE tuples.verdict END,
      audit_status = CASE WHEN excluded.status = 'authored' THEN 'auto' ELSE tuples.audit_status END,
      updated_at = excluded.updated_at
  `);

  const allTargets = [...vocab.objects, ...vocab.actors, ...vocab.items];
  const keyTargetConds: Array<string | null> = [null];
  for (const c of vocab.conditions) {
    if (["hot", "overheated", "burning", "soaked", "oiled", "frozen"].includes(c.id)) {
      keyTargetConds.push(c.id);
    }
  }
  const limitedTargetConds = keyTargetConds.slice(0, 4); // base + up to 3 salient active conditions

  let totalInserted = 0;
  let authoredCount = 0;

  const enqueue = (t: InteractionTuple, source: string, basePriority?: number) => {
    const authored = findMatchingAuthoredRule(vocab, t);
    const key = makeTupleKey(t);
    const prio = basePriority ?? scoreTuplePriority(vocab, t);
    if (authored) authoredCount++;
    insertStmt.run(
      key,
      t.moduleId,
      t.verb,
      t.subjectId,
      t.subjectCond,
      t.targetId,
      t.targetKind,
      t.targetCond,
      source,
      prio,
      authored ? "authored" : "pending",
      authored ? authored.id : null,
      authored ? "authored" : null,
      "none",
      authored ? "auto" : "pending",
      now,
    );
    totalInserted++;
  };

  db.exec("BEGIN");
  try {
    // 1. Full canonical binary `use <item> on <target>` matrix (base state)
    for (const item of vocab.items) {
      for (const targ of allTargets) {
        if (targ.kind === "item" && targ.id === item.id) continue;
        enqueue(
          {
            moduleId,
            verb: "use",
            subjectId: item.id,
            subjectCond: null,
            targetId: targ.id,
            targetKind: targ.kind,
            targetCond: null,
          },
          "matrix_binary_use",
        );
      }
    }

    // 2. Salient conditioned target variants (e.g. hot forge/ingot/oven, burning door/table, soaked fuel)
    for (const cond of limitedTargetConds.filter(Boolean)) {
      for (const item of vocab.items) {
        for (const targ of [...vocab.objects, ...vocab.items]) {
          if (targ.kind === "item" && targ.id === item.id) continue;
          // Only attach condition variants to plausible physical targets (objects or items with tags)
          if (targ.kind === "item" && !targ.tags.some((tg) => ["fuel", "ingot", "ore", "dough", "grain", "flammable"].includes(tg))) {
            continue;
          }
          enqueue(
            {
              moduleId,
              verb: "use",
              subjectId: item.id,
              subjectCond: null,
              targetId: targ.id,
              targetKind: targ.kind,
              targetCond: cond,
            },
            "matrix_conditioned",
          );
        }
      }
    }

    // 3. Creative physical unary/binary verbs on objects (smash, burn, douse, climb, pry, kick)
    const creativeVerbs = ["smash", "burn", "douse", "pry", "climb"];
    for (const verb of creativeVerbs) {
      for (const obj of vocab.objects) {
        enqueue(
          {
            moduleId,
            verb,
            subjectId: null,
            subjectCond: null,
            targetId: obj.id,
            targetKind: "object",
            targetCond: null,
          },
          "matrix_creative_unary",
          70,
        );
      }
    }

    // 4. Non-`use` authored verbs tested against cross-entity targets (e.g. `fill`, `spark`, `douse`, `chop`, `give`)
    const extraAuthoredVerbs = [
      ...new Set(vocab.interactions.flatMap((r) => r.verbs).filter((v) => v !== "use")),
    ];
    for (const verb of extraAuthoredVerbs) {
      for (const item of vocab.items.slice(0, 12)) {
        for (const targ of vocab.objects.slice(0, 10)) {
          enqueue(
            {
              moduleId,
              verb,
              subjectId: item.id,
              subjectCond: null,
              targetId: targ.id,
              targetKind: "object",
              targetCond: null,
            },
            "matrix_authored_verb_cross",
          );
        }
      }
    }
    db.exec("COMMIT");
  } catch (err) {
    db.exec("ROLLBACK");
    throw err;
  }

  console.log(
    JSON.stringify(
      {
        action: "scan",
        moduleId,
        stimuli: vocab.stimuli.map((s) => s.id),
        conditions: vocab.conditions.map((c) => c.id),
        items: vocab.items.length,
        objects: vocab.objects.length,
        actors: vocab.actors.length,
        authoredInteractions: vocab.interactions.length,
        tuplesScanned: totalInserted,
        authoredMatched: authoredCount,
      },
      null,
      2,
    ),
  );
}

function loadVocab(db: DatabaseSync, moduleId: string): ModuleVocabulary {
  const row = db.prepare("SELECT vocab_json FROM modules WHERE module_id = ?").get(moduleId) as
    | { vocab_json: string }
    | undefined;
  if (!row) throw new Error(`Module '${moduleId}' not scanned in DB. Run 'scan' first.`);
  return JSON.parse(row.vocab_json);
}

function cmdIngestUnmapped(db: DatabaseSync, flags: Map<string, string>) {
  const moduleId = flags.get("module");
  const jsonlList = flags.get("jsonl");
  if (!moduleId || !jsonlList) {
    throw new Error("ingest-unmapped requires --module <id> --jsonl <file1,file2,...>");
  }
  const vocab = loadVocab(db, moduleId);
  const files = jsonlList.split(",").map((s) => s.trim()).filter(Boolean);
  const now = new Date().toISOString();

  const insertStmt = db.prepare(`
    INSERT INTO tuples (
      tuple_key, module_id, verb, subject_id, subject_cond, target_id, target_kind, target_cond,
      source, priority, status, authored_rule_id, verdict, blast_radius, audit_status, updated_at
    ) VALUES (?, ?, ?, ?, NULL, ?, ?, NULL, 'unmapped_ingest', 100, 'pending', NULL, NULL, 'none', 'pending', ?)
    ON CONFLICT(tuple_key) DO UPDATE SET
      priority = MAX(tuples.priority, 100),
      source = CASE WHEN tuples.status = 'pending' THEN 'unmapped_ingest' ELSE tuples.source END,
      updated_at = excluded.updated_at
  `);

  let seen = 0;
  let ingested = 0;
  for (const f of files) {
    if (!fs.existsSync(f)) continue;
    for (const line of fs.readFileSync(f, "utf8").split("\n")) {
      if (!line.trim()) continue;
      let row: any;
      try {
        row = JSON.parse(line);
      } catch {
        continue;
      }
      const lbl = row?.label;
      if (!lbl || lbl.kind !== "unmapped_intent") continue;
      seen++;

      const subj = findEntity(vocab, lbl.item || null, "item");
      const targ = findEntity(vocab, lbl.target || null);
      if (!targ) continue; // Only ingest grounded entities in this module's vocabulary

      const tuple: InteractionTuple = {
        moduleId,
        verb: String(lbl.verb || "use").toLowerCase().replace(/\s+/g, "_"),
        subjectId: subj ? subj.id : null,
        subjectCond: null,
        targetId: targ.id,
        targetKind: targ.kind,
        targetCond: null,
      };
      if (findMatchingAuthoredRule(vocab, tuple)) continue;

      insertStmt.run(
        makeTupleKey(tuple),
        tuple.moduleId,
        tuple.verb,
        tuple.subjectId,
        tuple.targetId,
        tuple.targetKind,
        now,
      );
      ingested++;
    }
  }
  console.log(JSON.stringify({ action: "ingest-unmapped", moduleId, unmappedSeen: seen, groundedIngested: ingested }, null, 2));
}

async function cmdProbe(db: DatabaseSync, flags: Map<string, string>) {
  const moduleId = flags.get("module");
  const provider = flags.get("provider") || "deepseek:deepseek-flash";
  const count = Number(flags.get("count") || "40");
  const batchSize = Math.max(1, Math.min(12, Number(flags.get("batch") || "8")));
  const strategy = flags.get("strategy") || "balanced";
  if (!moduleId) throw new Error("probe requires --module <id>");

  const vocab = loadVocab(db, moduleId);

  let rows: any[];
  if (strategy === "priority") {
    rows = db
      .prepare(
        `SELECT * FROM tuples WHERE module_id = ? AND status = 'pending'
         ORDER BY priority DESC, RANDOM() LIMIT ?`,
      )
      .all(moduleId, count);
  } else {
    // Balanced: 70% top-priority plausible/unmapped frontier + 30% random negative sampling
    const hiCount = Math.ceil(count * 0.7);
    const loCount = count - hiCount;
    const hi = db
      .prepare(
        `SELECT * FROM tuples WHERE module_id = ? AND status = 'pending'
         ORDER BY priority DESC, RANDOM() LIMIT ?`,
      )
      .all(moduleId, hiCount);
    const hiIds = new Set(hi.map((r: any) => r.id));
    const lo = db
      .prepare(
        `SELECT * FROM tuples WHERE module_id = ? AND status = 'pending'
         ORDER BY RANDOM() LIMIT ?`,
      )
      .all(moduleId, loCount + hiIds.size)
      .filter((r: any) => !hiIds.has(r.id))
      .slice(0, loCount);
    rows = [...hi, ...lo];
  }

  console.log(
    `[probe] module=${moduleId} provider=${provider} strategy=${strategy} selected=${rows.length} batch=${batchSize}`,
  );

  const updateStmt = db.prepare(`
    UPDATE tuples
    SET status = ?, verdict = ?, blast_radius = ?, label_json = ?, proposed_rule_json = ?,
        provider = ?, audit_status = ?, updated_at = ?
    WHERE id = ?
  `);

  let labeled = 0;
  let rejectedInvalidVocab = 0;
  const verdictCounts: Record<string, number> = { matched: 0, invalid: 0, missing_vocabulary: 0 };
  const blastCounts: Record<string, number> = { none: 0, local: 0, adjacent_spread: 0, destructive: 0 };

  for (let offset = 0; offset < rows.length; offset += batchSize) {
    const chunk = rows.slice(offset, offset + batchSize);
    const tuples: InteractionTuple[] = chunk.map((r: any) => ({
      moduleId: r.module_id,
      verb: r.verb,
      subjectId: r.subject_id,
      subjectCond: r.subject_cond,
      targetId: r.target_id,
      targetKind: r.target_kind,
      targetCond: r.target_cond,
    }));

    const batchPrompt = [
      formatClosedVocabularyBlock(vocab),
      "",
      "Evaluate EACH numbered unauthored interaction below using ONLY the declared stimuli, conditions, and items in [CLOSED VOCABULARY].",
      "Return ONLY a JSON array of objects, each with `index` plus the exact Model B fields (`verdict`, ...).",
      "Do NOT invent any stimulus, condition, or item ID not listed above.",
      "",
      ...tuples.map((t, i) => `### CASE ${i}\n${formatModelBUserPrompt(vocab, t).split("[/CLOSED VOCABULARY]\n\n")[1]}`),
    ].join("\n\n");

    let arr: any[];
    try {
      const raw = await callProvider(provider, MODEL_B_SYSTEM_PROMPT, batchPrompt);
      arr = extractJsonArray(raw);
    } catch (err: any) {
      console.error(`[probe] batch ${offset} error: ${err?.message || err}`);
      continue;
    }

    const now = new Date().toISOString();
    for (let i = 0; i < arr.length; i++) {
      const item = arr[i];
      const idx = typeof item?.index === "number" ? item.index : i;
      if (idx < 0 || idx >= chunk.length) continue;

      const validated = validateModelBOutput(JSON.stringify(item), vocab);
      if (!validated.ok) {
        rejectedInvalidVocab++;
        console.warn(`[probe] vocab/schema reject on id=${chunk[idx].id}: ${validated.error}`);
        continue;
      }

      const out: ModelBOutput = validated.value;
      const blast = out.verdict === "matched" ? out.blast_radius : "none";
      const proposedRule =
        out.verdict === "matched" ? JSON.stringify(buildCrystallizedRule(tuples[idx], out, vocab)) : null;

      // Auto-mark plain `invalid` as pending_low; risky `adjacent_spread`/`destructive` & `missing_vocabulary` stay high-visibility pending!
      const auditStatus = out.verdict === "invalid" ? "auto" : "pending";

      updateStmt.run(
        out.verdict,
        out.verdict,
        blast,
        JSON.stringify(out),
        proposedRule,
        provider,
        auditStatus,
        now,
        chunk[idx].id,
      );
      labeled++;
      verdictCounts[out.verdict] = (verdictCounts[out.verdict] || 0) + 1;
      blastCounts[blast] = (blastCounts[blast] || 0) + 1;
    }
    console.log(
      `[probe] ${moduleId} progress ${Math.min(offset + batchSize, rows.length)}/${rows.length} (labeled=${labeled}: matched=${verdictCounts.matched} invalid=${verdictCounts.invalid} missing=${verdictCounts.missing_vocabulary} vocab_rej=${rejectedInvalidVocab})`,
    );
  }

  console.log(
    JSON.stringify(
      {
        action: "probe",
        moduleId,
        provider,
        labeled,
        rejectedInvalidVocab,
        verdicts: verdictCounts,
        blastRadius: blastCounts,
      },
      null,
      2,
    ),
  );
}

function cmdStatus(db: DatabaseSync) {
  const mods = db.prepare("SELECT module_id, updated_at FROM modules ORDER BY module_id").all() as any[];
  const summary: Record<string, any> = {};
  for (const m of mods) {
    const byStatus = db
      .prepare("SELECT status, COUNT(*) as n FROM tuples WHERE module_id = ? GROUP BY status")
      .all(m.module_id) as Array<{ status: string; n: number }>;
    const byBlast = db
      .prepare(
        "SELECT blast_radius, COUNT(*) as n FROM tuples WHERE module_id = ? AND status = 'matched' GROUP BY blast_radius",
      )
      .all(m.module_id) as Array<{ blast_radius: string; n: number }>;
    const byAudit = db
      .prepare("SELECT audit_status, COUNT(*) as n FROM tuples WHERE module_id = ? GROUP BY audit_status")
      .all(m.module_id) as Array<{ audit_status: string; n: number }>;
    const byProvider = db
      .prepare(
        "SELECT provider, COUNT(*) as n FROM tuples WHERE module_id = ? AND provider IS NOT NULL GROUP BY provider",
      )
      .all(m.module_id) as Array<{ provider: string; n: number }>;

    const statusObj = Object.fromEntries(byStatus.map((x) => [x.status, x.n]));
    const total = byStatus.reduce((a, b) => a + b.n, 0);
    const covered = total - (statusObj.pending || 0);
    summary[m.module_id] = {
      total,
      covered,
      coveragePct: total ? Number(((100 * covered) / total).toFixed(1)) : 0,
      byStatus: statusObj,
      matchedBlastRadius: Object.fromEntries(byBlast.map((x) => [x.blast_radius, x.n])),
      byAudit: Object.fromEntries(byAudit.map((x) => [x.audit_status, x.n])),
      byProvider: Object.fromEntries(byProvider.map((x) => [x.provider, x.n])),
    };
  }
  console.log(JSON.stringify(summary, null, 2));
}

function cmdAuditReport(db: DatabaseSync, flags: Map<string, string>) {
  const outPath = flags.get("out");
  const modFilter = flags.get("module");
  const mods = modFilter
    ? [{ module_id: modFilter }]
    : (db.prepare("SELECT module_id FROM modules ORDER BY module_id").all() as Array<{ module_id: string }>);

  const lines: string[] = [
    "# Interaction Coverage DB — Audit & Gap Ledger",
    "",
    `Generated: ${new Date().toISOString()}`,
    "",
  ];

  for (const { module_id } of mods) {
    lines.push(`## Module: \`${module_id}\``);
    lines.push("");

    // 1. High-risk / Pyro / Adjacent-Spread / Destructive Audit Queue
    const risky = db
      .prepare(
        `SELECT * FROM tuples
         WHERE module_id = ? AND status = 'matched' AND blast_radius IN ('adjacent_spread', 'destructive')
         ORDER BY CASE blast_radius WHEN 'destructive' THEN 0 ELSE 1 END, id LIMIT 25`,
      )
      .all(module_id) as any[];
    lines.push(`### 1. High-Risk / Blast-Radius Audit Queue (${risky.length})`);
    if (risky.length === 0) {
      lines.push("_No adjacent-spread or destructive proposals flagged._");
    } else {
      for (const r of risky) {
        const lbl = JSON.parse(r.label_json) as ModelBMatched;
        const opsStr = lbl.operations
          .map((o) => `${o.op}(${o.stimulus || o.condition || o.item || o.key || ""}${o.amount ? `:${o.amount}` : ""} -> ${o.to})`)
          .join(", ");
        lines.push(
          `- **#${r.id}** [\`${r.blast_radius}\`, audit=\`${r.audit_status}\`, ${r.provider}] \`${r.verb} ${r.subject_id || "(bare)"} -> ${r.target_kind}:${r.target_id}${r.target_cond ? `[${r.target_cond}]` : ""}\` ⇒ \`${opsStr}\` — _"${lbl.text}"_`,
        );
      }
    }
    lines.push("");

    // 2. Top Missing Vocabulary Gaps (grouped conceptually)
    const gaps = db
      .prepare(
        `SELECT * FROM tuples WHERE module_id = ? AND status = 'missing_vocabulary' ORDER BY priority DESC, id LIMIT 30`,
      )
      .all(module_id) as any[];
    lines.push(`### 2. Missing Vocabulary Gap Ledger (${gaps.length} shown)`);
    if (gaps.length === 0) {
      lines.push("_No missing_vocabulary gaps logged yet._");
    } else {
      const conceptCounts = new Map<string, number>();
      for (const g of gaps) {
        const lbl = JSON.parse(g.label_json);
        for (const c of lbl.missing_concepts || []) {
          conceptCounts.set(c, (conceptCounts.get(c) || 0) + 1);
        }
      }
      const topConcepts = [...conceptCounts.entries()]
        .sort((a, b) => b[1] - a[1])
        .slice(0, 12)
        .map(([k, v]) => `\`${k}\` (${v})`)
        .join(", ");
      if (topConcepts) lines.push(`Top requested missing concepts: ${topConcepts}`, "");

      for (const g of gaps) {
        const lbl = JSON.parse(g.label_json);
        lines.push(
          `- **#${g.id}** [${g.source}, ${g.provider}] \`${g.verb} ${g.subject_id || "(bare)"} -> ${g.target_kind}:${g.target_id}${g.target_cond ? `[${g.target_cond}]` : ""}\` — **needs** [${(lbl.missing_concepts || []).join(", ")}]: ${lbl.suggested_effect}`,
        );
      }
    }
    lines.push("");

    // 3. Candidate Local Crystallization Rules (`matched`, `local`)
    const locals = db
      .prepare(
        `SELECT * FROM tuples WHERE module_id = ? AND status = 'matched' AND blast_radius = 'local' ORDER BY priority DESC, id LIMIT 25`,
      )
      .all(module_id) as any[];
    lines.push(`### 3. Candidate Local Rules for JIT Crystallization (${locals.length} shown)`);
    for (const r of locals) {
      const lbl = JSON.parse(r.label_json) as ModelBMatched;
      const opsStr = lbl.operations
        .map((o) => `${o.op}(${o.stimulus || o.condition || o.item || o.key || ""}${o.amount ? `:${o.amount}` : ""} -> ${o.to})`)
        .join(", ");
      lines.push(
        `- **#${r.id}** [audit=\`${r.audit_status}\`, ${r.provider}] \`${r.verb} ${r.subject_id || "(bare)"} -> ${r.target_kind}:${r.target_id}${r.target_cond ? `[${r.target_cond}]` : ""}\` ⇒ \`${opsStr}\` — _"${lbl.text}"_`,
      );
    }
    lines.push("");
  }

  const md = lines.join("\n");
  if (outPath) {
    fs.mkdirSync(path.dirname(path.resolve(outPath)), { recursive: true });
    fs.writeFileSync(outPath, md, "utf8");
    console.log(`Wrote audit report -> ${outPath} (${lines.length} lines)`);
  } else {
    console.log(md);
  }
}

function cmdAdjudicate(db: DatabaseSync, flags: Map<string, string>) {
  const idsRaw = flags.get("id") || flags.get("ids");
  const decision = flags.get("decision");
  const note = flags.get("note") || null;
  if (!idsRaw || !decision || !["approved_bake", "approved_train", "rejected_invalid"].includes(decision)) {
    throw new Error(
      "adjudicate requires --id <n[,n2,...]> --decision <approved_bake|approved_train|rejected_invalid> [--note '...']",
    );
  }
  const ids = idsRaw.split(",").map((x) => Number(x.trim())).filter((n) => Number.isFinite(n));
  const now = new Date().toISOString();
  const stmt = db.prepare("UPDATE tuples SET audit_status = ?, audit_note = ?, updated_at = ? WHERE id = ?");
  for (const id of ids) {
    stmt.run(decision, note, now, id);
  }
  console.log(JSON.stringify({ action: "adjudicate", ids, decision, note }));
}

function cmdExportRules(db: DatabaseSync, flags: Map<string, string>) {
  const moduleId = flags.get("module");
  const outPath = flags.get("out");
  const includePendingLocal = flags.get("include-pending-local") === "true";
  if (!moduleId || !outPath) {
    throw new Error("export-rules requires --module <id> --out <file.json>");
  }
  const sql = includePendingLocal
    ? `SELECT proposed_rule_json FROM tuples
       WHERE module_id = ? AND status = 'matched'
         AND (audit_status = 'approved_bake' OR (audit_status = 'pending' AND blast_radius = 'local'))
         AND proposed_rule_json IS NOT NULL`
    : `SELECT proposed_rule_json FROM tuples
       WHERE module_id = ? AND status = 'matched' AND audit_status = 'approved_bake' AND proposed_rule_json IS NOT NULL`;
  const rows = db.prepare(sql).all(moduleId) as Array<{ proposed_rule_json: string }>;

  const seenIds = new Set<string>();
  const rules: any[] = [];
  for (const r of rows) {
    const rule = JSON.parse(r.proposed_rule_json);
    if (seenIds.has(rule.id)) continue;
    seenIds.add(rule.id);
    rules.push(rule);
  }
  fs.mkdirSync(path.dirname(path.resolve(outPath)), { recursive: true });
  fs.writeFileSync(outPath, JSON.stringify(rules, null, 2) + "\n", "utf8");
  console.log(JSON.stringify({ action: "export-rules", moduleId, exported: rules.length, outPath }));
}

function cmdExportSft(db: DatabaseSync, flags: Map<string, string>) {
  const outDir = flags.get("out-dir");
  if (!outDir) throw new Error("export-sft requires --out-dir <dir>");
  fs.mkdirSync(outDir, { recursive: true });

  const mods = db.prepare("SELECT module_id, vocab_json FROM modules").all() as Array<{
    module_id: string;
    vocab_json: string;
  }>;
  const vocabMap = new Map<string, ModuleVocabulary>();
  for (const m of mods) vocabMap.set(m.module_id, JSON.parse(m.vocab_json));

  const rows = db
    .prepare(
      `SELECT * FROM tuples
       WHERE status IN ('matched', 'invalid', 'missing_vocabulary')
         AND label_json IS NOT NULL`,
    )
    .all() as any[];

  const sftRows: any[] = [];
  const counts: Record<string, number> = { matched: 0, invalid: 0, missing_vocabulary: 0, audit_overrides: 0 };

  for (const r of rows) {
    const vocab = vocabMap.get(r.module_id);
    if (!vocab) continue;
    const tuple: InteractionTuple = {
      moduleId: r.module_id,
      verb: r.verb,
      subjectId: r.subject_id,
      subjectCond: r.subject_cond,
      targetId: r.target_id,
      targetKind: r.target_kind,
      targetCond: r.target_cond,
    };

    let label: ModelBOutput = JSON.parse(r.label_json);
    // Crucial wrangling mechanism: human-rejected pyro/nonsense proposals become HARD NEGATIVE `invalid` SFT rows!
    if (r.audit_status === "rejected_invalid") {
      label = {
        verdict: "invalid",
        reason: r.audit_note || "That produces no meaningful effect here.",
      };
      counts.audit_overrides++;
    }

    counts[label.verdict] = (counts[label.verdict] || 0) + 1;
    sftRows.push({
      schema: "tales-model-b-sft-v1",
      tupleId: r.id,
      moduleId: r.module_id,
      verdict: label.verdict,
      auditStatus: r.audit_status,
      provider: r.provider,
      label,
      messages: buildModelBChatMessages(vocab, tuple, label),
    });
  }

  const outFile = path.join(outDir, "model_b_all.jsonl");
  fs.writeFileSync(outFile, sftRows.map((x) => JSON.stringify(x)).join("\n") + (sftRows.length ? "\n" : ""), "utf8");
  console.log(JSON.stringify({ action: "export-sft", count: sftRows.length, counts, outFile }, null, 2));
}

async function main() {
  const { cmd, flags } = parseFlags(process.argv.slice(2));
  if (cmd === "help" || cmd === "--help" || cmd === "-h") {
    console.log(
      [
        "Usage: node scripts/interaction-coverage.ts <command> [options]",
        "  --db <path>            SQLite Coverage DB path (default: .runtime/interaction-coverage/coverage.sqlite)",
        "",
        "Commands:",
        "  scan --module <id> --dirs <d1,d2,...>",
        "  ingest-unmapped --module <id> --jsonl <f1,f2,...>",
        "  probe --module <id> --count <n> --provider <spec> [--batch 8] [--strategy balanced|priority]",
        "  status",
        "  audit-report [--module <id>] [--out <file.md>]",
        "  adjudicate --id <n[,n2]> --decision <approved_bake|approved_train|rejected_invalid> [--note '...']",
        "  export-rules --module <id> --out <file.json> [--include-pending-local]",
        "  export-sft --out-dir <dir>",
      ].join("\n"),
    );
    return;
  }

  const dbPath = flags.get("db") || DEFAULT_DB;
  const db = openDb(dbPath);
  try {
    if (cmd === "scan") cmdScan(db, flags);
    else if (cmd === "ingest-unmapped") cmdIngestUnmapped(db, flags);
    else if (cmd === "probe") await cmdProbe(db, flags);
    else if (cmd === "status") cmdStatus(db);
    else if (cmd === "audit-report") cmdAuditReport(db, flags);
    else if (cmd === "adjudicate") cmdAdjudicate(db, flags);
    else if (cmd === "export-rules") cmdExportRules(db, flags);
    else if (cmd === "export-sft") cmdExportSft(db, flags);
    else throw new Error(`Unknown command '${cmd}'`);
  } finally {
    db.close();
  }
}

main().catch((err) => {
  console.error("[interaction-coverage] FATAL:", err);
  process.exit(1);
});
