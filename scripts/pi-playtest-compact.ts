/**
 * Pi extension for long-horizon Rusty Tales playtesting (especially local models).
 *
 * Monitors active context size between tool rounds inside a single prompt run:
 *   1. Soft threshold (default min(35% of window, 36K tokens)): injects a nudge
 *      asking the agent to save its map, quest clues, supplies, and next plan
 *      into `tales notes` and then call `playtest_compact`.
 *   2. `playtest_compact` tool (gated on `notes_updated: true` + `handoff`):
 *      by default performs instant zero-LLM compaction (`mode=handoff`, 0ms) at
 *      `turn_end` by combining the original setup/goal prompt, the agent's
 *      explicit `handoff` summary, and the current `tales notes` page index into
 *      a self-retaining CompactionEntry (`firstKeptEntryId: null`), then resumes
 *      immediately in the same `pi -p --no-session` run. Set
 *      `TALES_PLAYTEST_COMPACT_MODE=llm` to force LLM summarization instead.
 *   3. Hard safety valve (default ~1.5x soft or 60K tokens): auto-compacts via
 *      LLM summarization if the agent ignores soft nudges so local models never
 *      stall in deep context.
 *
 * Usage:
 *   TALES_NOTES_DIR=/home/agent/dev/rusty-tales/.runtime/notebooks \
 *   TALES_PLAYTEST_NOTES_SESSION=qwen4-q8-v2 \
 *   TALES_PLAYTEST_INSTANCE=qwen4-q8-v2 \
 *   TALES_PLAYTEST_COMPACT_TOKENS=36000 \
 *   pi -p --no-session --no-mcp -e scripts/pi-playtest-compact.ts \
 *     --tools bash,write,playtest_compact ...
 */

import fs from "node:fs";
import path from "node:path";
import {
  type ExtensionAPI,
  estimateTokens,
  generateSummaryWithUsage,
} from "@earendil-works/pi-coding-agent";
import { Type } from "typebox";

interface PendingCompact {
  handoff: string;
}

export interface PlaytestCompactOptions {
  /** When true, nudges and resume messages reference typed `tales_*` harness tools instead of raw CLI bash commands. */
  useHarnessTools?: boolean;
  /** Optional hook returning `context_edit` prunes (e.g. superseded `tales_observe` blobs) to append on non-compacting turns. */
  collectContextEdits?: (event: any) => any[];
  /** Optional hook returning a semantic gameplay boundary (combat victory, quest progress, area exit) detected on this turn. */
  consumeSemanticBoundary?: () => { kind: string; summary: string } | null;
}

function envPositiveInt(name: string, fallback: number): number {
  const raw = process.env[name];
  if (!raw) return fallback;
  const parsed = Number(raw);
  return Number.isFinite(parsed) && parsed > 0 ? Math.floor(parsed) : fallback;
}

function optionalEnvPositiveInt(name: string): number | null {
  const raw = process.env[name];
  if (!raw) return null;
  const parsed = Number(raw);
  return Number.isFinite(parsed) && parsed > 0 ? Math.floor(parsed) : null;
}

function extractTextContent(content: unknown): string {
  if (typeof content === "string") return content;
  if (!Array.isArray(content)) return "";
  const parts: string[] = [];
  for (const item of content) {
    if (item && typeof item === "object" && (item as any).type === "text" && typeof (item as any).text === "string") {
      parts.push((item as any).text);
    }
  }
  return parts.join("\n");
}

function captureInitialUserPrompt(ctx: any, contextMessages: any[]): string | null {
  const branch = ctx?.sessionManager?.getBranch?.();
  if (Array.isArray(branch)) {
    for (const entry of branch) {
      if (entry?.type === "message" && entry?.message?.role === "user") {
        const text = extractTextContent(entry.message.content).trim();
        if (text) return text;
      }
    }
  }
  for (const msg of contextMessages ?? []) {
    if (msg?.role === "user") {
      const text = extractTextContent(msg.content).trim();
      if (text) return text;
    }
  }
  return null;
}

function listNotebookPages(notesDir: string, notesSession: string): string[] {
  const sessionFolder = path.join(notesDir, notesSession || "default");
  try {
    return fs
      .readdirSync(sessionFolder)
      .filter((f) => f.endsWith(".md"))
      .map((f) => f.slice(0, -3))
      .sort();
  } catch {
    return [];
  }
}

function buildHandoffCompactionSummary(
  initialPrompt: string | null,
  handoff: string,
  notePages: string[],
  notesSession: string,
  talesBin: string,
  instance: string,
  compactionCount: number,
  useHarnessTools: boolean,
): string {
  const sections: string[] = [];

  if (initialPrompt) {
    sections.push(`## Original Setup & Goal\n${initialPrompt}`);
  } else {
    const fallbackLines = ["## Setup"];
    if (instance) fallbackLines.push(`- Live instance: \`--instance ${instance}\``);
    if (!useHarnessTools) fallbackLines.push(`- CLI binary: \`${talesBin}\``);
    if (notesSession) fallbackLines.push(`- Notes session: \`--session ${notesSession}\``);
    sections.push(fallbackLines.join("\n"));
  }

  sections.push(`## Playtest Handoff (Compaction #${compactionCount})\n${handoff.trim()}`);

  const sessionFlag = notesSession ? ` --session ${notesSession}` : "";
  if (notePages.length > 0) {
    const readHint = useHarnessTools
      ? `Pages available via \`tales_notes\` (\`op: "get"\`, \`name: "<name>"\`): ${notePages.map((n) => `\`${n}\``).join(", ")}`
      : `Pages available via \`${talesBin} notes get <name>${sessionFlag}\`: ${notePages.map((n) => `\`${n}\``).join(", ")}`;
    sections.push(`## Saved Notebook Pages\n${readHint}`);
  } else {
    const saveHint = useHarnessTools
      ? `(No pages found on disk yet; save durable state with \`tales_notes\` \`op: "set"\`.)`
      : `(No pages found on disk yet; save durable state with \`${talesBin} notes set <name> "<text>"${sessionFlag}\`.)`;
    sections.push(`## Saved Notebook Pages\n${saveHint}`);
  }

  return sections.join("\n\n");
}

function buildPlaytestSummaryInstructions(
  notesSession: string,
  talesBin: string,
  instance: string,
  handoff?: string,
): string {
  const lines = [
    "This is an active solo Rusty Tales playtest session. Preserve EVERYTHING needed to continue seamlessly without repeating work:",
    "- Exact setup: CLI binary path, `--instance` name, `--session` notes name, strict blind-play rules, and required exit interview file path (if specified in the user prompt).",
    "- Campaign goal, current area, coordinates, facing, party members, HP/MP/gold/food/key items/relics/virtues/runes.",
    "- Quest clues, NPC topics already asked, town/dungeon landmarks, portals, and areas already explored vs unexplored.",
    "- Any `tales notes` note names already saved in this session, plus the immediate next concrete step.",
    "- Omit repetitive step-by-step movement logs and raw terrainMap dumps once summarized.",
  ];
  if (notesSession) {
    lines.push(`- Notebook command: \`${talesBin} notes list|get|set|search --session ${notesSession}\`.`);
  }
  if (instance) {
    lines.push(`- Live instance: \`--instance ${instance}\`.`);
  }
  if (handoff && handoff.trim()) {
    lines.push(`- Agent handoff note (preserve faithfully): ${handoff.trim()}`);
  }
  return lines.join("\n");
}

function estimateContextTokens(ctx: any, contextMessages: any[]): number {
  const usage = ctx?.getContextUsage?.();
  if (usage && typeof usage.tokens === "number" && Number.isFinite(usage.tokens) && usage.tokens > 0) {
    return Math.round(usage.tokens);
  }
  let total = 0;
  for (const msg of contextMessages ?? []) {
    try {
      total += estimateTokens(msg);
    } catch {
      total += Math.ceil(JSON.stringify(msg ?? "").length / 4);
    }
  }
  return total;
}

function findPreviousCompactionSummary(ctx: any): string | undefined {
  const branch = ctx?.sessionManager?.getBranch?.();
  if (!Array.isArray(branch)) return undefined;
  for (let i = branch.length - 1; i >= 0; i--) {
    const entry = branch[i];
    if (entry?.type === "compaction" && typeof entry.summary === "string" && entry.summary.trim()) {
      return entry.summary;
    }
  }
  return undefined;
}

export default function playtestCompact(pi: ExtensionAPI): void {
  registerPlaytestCompact(pi);
}

export function registerPlaytestCompact(pi: ExtensionAPI, options: PlaytestCompactOptions = {}): void {
  const useHarnessTools = options.useHarnessTools === true;
  const softTokensCfg = envPositiveInt("TALES_PLAYTEST_COMPACT_TOKENS", 36000);
  const softPctCfg = envPositiveInt("TALES_PLAYTEST_COMPACT_PCT", 35);
  const hardTokensOverride = optionalEnvPositiveInt("TALES_PLAYTEST_HARD_COMPACT_TOKENS");
  const hardPctCfg = envPositiveInt("TALES_PLAYTEST_HARD_COMPACT_PCT", 55);
  const semanticMinOverride = optionalEnvPositiveInt("TALES_PLAYTEST_SEMANTIC_MIN_TOKENS");
  const semanticEnabled = process.env.TALES_HARNESS_SEMANTIC_COMPACT !== "0";
  const prodCooldown = envPositiveInt("TALES_PLAYTEST_PROD_COOLDOWN", 6);
  const maxLengthRecoveries = envPositiveInt("TALES_PLAYTEST_MAX_LENGTH_RECOVERIES", 3);
  const compactMode = (process.env.TALES_PLAYTEST_COMPACT_MODE || "handoff").trim().toLowerCase();

  const notesDir = (process.env.TALES_NOTES_DIR || path.join(process.cwd(), ".runtime", "notebooks")).trim();
  const notesSession = (process.env.TALES_PLAYTEST_NOTES_SESSION || process.env.TALES_NOTES_SESSION || "").trim();
  const talesBin = (process.env.TALES_PLAYTEST_TALES_BIN || "tales").trim();
  const instance = (process.env.TALES_PLAYTEST_INSTANCE || "").trim();
  const debug = process.env.TALES_PLAYTEST_COMPACT_DEBUG === "1";

  let initialPrompt: string | null = null;
  let pendingCompact: PendingCompact | null = null;
  let lastProdTurn = -999;
  let lastCompactTurn = -999;
  let compactionCount = 0;
  let consecutiveLengthRecoveries = 0;

  const notesHint = useHarnessTools
    ? "`tales_notes` (`op: \"set\" | \"get\" | \"list\" | \"search\"`)"
    : notesSession
      ? `\`${talesBin} notes set <name> "<text>" --tag <tags> --session ${notesSession}\` (and \`notes list|get|search --session ${notesSession}\`)`
      : `\`${talesBin} notes set <name> "<text>" --tag <tags>\` (and \`notes list|get|search\`)`;

  const observeHint = useHarnessTools
    ? "`tales_observe`"
    : instance
      ? `\`${talesBin} live observe --instance ${instance}\``
      : `\`${talesBin} live observe\``;

  const journalHint = useHarnessTools
    ? "`tales_journal`"
    : instance
      ? `\`${talesBin} live play journal --instance ${instance}\``
      : `\`${talesBin} live play journal\``;

  const playStepHint = useHarnessTools ? "`tales_play` / `tales_move_steps`" : "`tales live play`";

  pi.registerTool({
    name: "playtest_compact",
    label: "Compact playtest context",
    description:
      "Instantly compact conversation history mid-playthrough to keep context fast and sharp. " +
      "Before calling this tool, save your durable map, quest clues, party/supply state, and next plan " +
      "into `tales notes`, then call this tool with notes_updated=true and a concise `handoff` summary " +
      "covering your current location, progress, relics/clues, saved notes, and immediate next step. " +
      "Compaction runs immediately at the end of this turn and resumes automatically.",
    parameters: Type.Object({
      notes_updated: Type.Boolean({
        description:
          "Must be true to confirm you have saved or verified your current quest clues, map notes, and next plan in `tales notes`.",
      }),
      handoff: Type.String({
        description:
          "Concise handoff summary preserved verbatim after compaction (current area/coords, party & supplies, key clues/items/relics, areas explored vs unexplored, saved note names, and immediate next step).",
      }),
    }),
    async execute(_toolCallId, params) {
      if (params.notes_updated !== true) {
        return {
          isError: true,
          content: [
            {
              type: "text",
              text:
                `Compaction blocked: set notes_updated=true only after saving your current state, ` +
                `clues, map notes, and next plan with ${notesHint}.`,
            },
          ],
          details: { accepted: false },
        };
      }

      const handoff = (params.handoff || "").trim();
      if (!handoff && compactMode !== "llm") {
        return {
          isError: true,
          content: [
            {
              type: "text",
              text:
                "Compaction blocked: provide a non-empty `handoff` summary (current location, party/supplies, " +
                "progress/clues/relics, saved note names, and immediate next step) so context can compact instantaneously.",
            },
          ],
          details: { accepted: false },
        };
      }

      pendingCompact = { handoff };
      if (debug) console.error(`[playtest-compact] tool accepted handoffChars=${handoff.length}`);
      return {
        content: [
          {
            type: "text",
            text:
              "Compaction scheduled for the end of this turn. Stop issuing further game commands in this turn; " +
              "you will be resumed automatically with fresh compacted context right after.",
          },
        ],
        details: { accepted: true },
      };
    },
  });

  pi.on("turn_end", async (event, ctx) => {
    if (debug) {
      console.error(
        `[playtest-compact] turn_end turn=${event.turnIndex} outcome=${event.outcome} ` +
          `tools=${event.toolResults.length} pending=${pendingCompact !== null}`,
      );
    }
    // Erase aborted tool-less spiral turns from context so the poisoned reasoning
    // doesn't linger when the runner starts a fresh journal-anchor recovery turn.
    if (event.outcome === "aborted" && event.toolResults.length === 0 && event.messageEntryId) {
      return {
        entries: [
          ...event.entries,
          {
            type: "context_edit",
            targetId: event.messageEntryId,
            replacement: null,
          },
        ],
      };
    }
    if (event.outcome !== "completed") return;

    if (!initialPrompt) {
      initialPrompt = captureInitialUserPrompt(ctx, event.context?.contextMessages ?? []);
    }

    const stopReason = (event.message as any)?.stopReason;
    if (stopReason === "length" && event.toolResults.length === 0) {
      if (consecutiveLengthRecoveries < maxLengthRecoveries) {
        consecutiveLengthRecoveries += 1;
        console.error(
          `[playtest-compact] length-recovery #${consecutiveLengthRecoveries}/${maxLengthRecoveries} turn=${event.turnIndex}`,
        );
        return {
          entries: [
            ...event.entries,
            {
              type: "context_edit",
              targetId: event.messageEntryId,
              replacement: null,
            },
            {
              type: "custom_message",
              customType: "playtest-length-recovery",
              content:
                "Your previous response hit the output token limit before emitting a tool call and was discarded. " +
                "Keep your reasoning brief and emit ONE concrete next tool call now " +
                `(e.g. ${observeHint}, a ${playStepHint} step, \`playtest_compact\`, or writing the exit interview if done).`,
              display: true,
            },
          ],
          continue: true,
        };
      }
      console.error(
        `[playtest-compact] length-recovery exhausted (${consecutiveLengthRecoveries}/${maxLengthRecoveries}) at turn=${event.turnIndex}`,
      );
      return;
    }
    consecutiveLengthRecoveries = 0;

    const hasPendingRequest = pendingCompact !== null;
    const isActiveToolLoop = event.toolResults.length > 0;

    // Always consume any pending boundary flag so stale milestones don't carry over across unrelated turns.
    const boundary = semanticEnabled ? (options.consumeSemanticBoundary?.() ?? null) : null;

    // Never trap a finished agent that stopped making tool calls and didn't request compaction.
    if (!hasPendingRequest && !isActiveToolLoop) return;

    const windowSize = ctx.model?.contextWindow || 128000;
    const softThreshold = Math.min(softTokensCfg, Math.floor((windowSize * softPctCfg) / 100));
    const semanticMinTokens = semanticMinOverride ?? Math.max(8000, Math.round(softThreshold * 0.55));
    const hardThreshold =
      hardTokensOverride ??
      Math.max(Math.round(softThreshold * 1.5), Math.min(60000, Math.floor((windowSize * hardPctCfg) / 100)));

    const tokens = estimateContextTokens(ctx, event.context?.contextMessages ?? []);
    if (event.turnIndex > 0 && event.turnIndex % 15 === 0) {
      console.error(
        `[playtest-compact] heartbeat turn=${event.turnIndex} tokens=${tokens}/${softThreshold} hard=${hardThreshold} compactions=${compactionCount}`,
      );
    }
    const shouldHardCompact =
      !hasPendingRequest &&
      isActiveToolLoop &&
      tokens >= hardThreshold &&
      event.turnIndex - lastCompactTurn >= 3;

    if (hasPendingRequest || shouldHardCompact) {
      const request = pendingCompact;
      pendingCompact = null;
      const reason = hasPendingRequest ? "agent-tool" : "hard-threshold";
      const useInstantHandoff = reason === "agent-tool" && compactMode !== "llm" && Boolean(request?.handoff);

      const notePages = listNotebookPages(notesDir, notesSession);

      if (useInstantHandoff) {
        compactionCount += 1;
        lastCompactTurn = event.turnIndex;
        lastProdTurn = event.turnIndex;

        const summary = buildHandoffCompactionSummary(
          initialPrompt,
          request!.handoff,
          notePages,
          notesSession,
          talesBin,
          instance,
          compactionCount,
          useHarnessTools,
        );

        console.error(
          `[playtest-compact] compacted #${compactionCount} mode=handoff reason=${reason} turn=${event.turnIndex} ` +
            `tokensBefore=${tokens} summaryChars=${summary.length} notes=${notePages.length}`,
        );

        const resumeContent =
          `Instant context compaction #${compactionCount} complete (reduced from ~${tokens.toLocaleString()} tokens). ` +
          `Your original setup, handoff summary, and saved notebook index are preserved above. ` +
          `Read any needed notes (${notesHint}), run ${journalHint} or ${observeHint} to verify your live quest progress and position, and continue playing toward the campaign goal.`;

        return {
          entries: [
            ...event.entries,
            {
              type: "compaction",
              summary,
              firstKeptEntryId: null,
              details: {
                source: "playtest-compact",
                mode: "handoff",
                reason,
                compactionCount,
                tokensBefore: tokens,
                notePages,
              },
            },
            {
              type: "custom_message",
              customType: "playtest-compact-resume",
              content: resumeContent,
              display: true,
            },
          ],
          continue: true,
        };
      }

      if (!ctx.model) {
        console.error(`[playtest-compact] skipped compaction (${reason}): no active model`);
        return;
      }

      const auth = await ctx.modelRegistry.getApiKeyAndHeaders(ctx.model);
      if (!auth.ok) {
        console.error(`[playtest-compact] skipped compaction (${reason}): auth error: ${auth.error}`);
        return;
      }

      const instructions = buildPlaytestSummaryInstructions(
        notesSession,
        talesBin,
        instance,
        request?.handoff,
      );
      const previousSummary = findPreviousCompactionSummary(ctx);

      try {
        const result = await generateSummaryWithUsage(
          event.context.contextMessages,
          ctx.model,
          undefined,
          auth.apiKey,
          auth.headers,
          undefined,
          instructions,
          previousSummary,
        );

        compactionCount += 1;
        lastCompactTurn = event.turnIndex;
        lastProdTurn = event.turnIndex;

        console.error(
          `[playtest-compact] compacted #${compactionCount} mode=llm reason=${reason} turn=${event.turnIndex} ` +
            `tokensBefore=${tokens} summaryChars=${result.text.length} notes=${notePages.length}`,
        );

        const resumeContent =
          reason === "agent-tool"
            ? `Context compaction #${compactionCount} complete (reduced from ~${tokens.toLocaleString()} tokens). ` +
              `Re-check your notebook (${notesHint}) if needed and run ${observeHint} to verify your live position, then continue playing toward the campaign goal.`
            : `Automatic safety-valve compaction #${compactionCount} ran at ~${tokens.toLocaleString()} tokens to prevent context slowdown. ` +
              `Consider saving your current map/clues/plan with ${notesHint}, run ${observeHint} to verify your live position, and continue playing toward the campaign goal.`;

        return {
          entries: [
            ...event.entries,
            {
              type: "compaction",
              summary: result.text,
              firstKeptEntryId: null,
              usage: result.usage,
              details: {
                source: "playtest-compact",
                mode: "llm",
                reason,
                compactionCount,
                tokensBefore: tokens,
                notePages,
              },
            },
            {
              type: "custom_message",
              customType: "playtest-compact-resume",
              content: resumeContent,
              display: true,
            },
          ],
          continue: true,
        };
      } catch (err) {
        console.error(
          `[playtest-compact] compaction failed (${reason}): ${err instanceof Error ? err.message : String(err)}`,
        );
        return;
      }
    }

    const pruneEdits = isActiveToolLoop ? (options.collectContextEdits?.(event) ?? []) : [];
    if (pruneEdits.length > 0) {
      console.error(
        `[playtest-compact] pruned ${pruneEdits.length} stale snapshot(s) at turn=${event.turnIndex} tokens=${tokens}`,
      );
    }

    // Soft prod: remind the agent to persist durable notes and call playtest_compact
    // either at a clean semantic boundary (once past semanticMinTokens) or at softThreshold.
    const boundaryProd =
      isActiveToolLoop &&
      boundary !== null &&
      tokens >= semanticMinTokens &&
      event.turnIndex - lastProdTurn >= prodCooldown;
    const tokenProd =
      isActiveToolLoop &&
      tokens >= softThreshold &&
      event.turnIndex - lastProdTurn >= prodCooldown;

    if (boundaryProd || tokenProd) {
      lastProdTurn = event.turnIndex;
      const pctOfSoft = Math.round((tokens / Math.max(1, softThreshold)) * 100);
      const reasonTag = boundaryProd && !tokenProd ? `semantic:${boundary!.kind}` : "soft-threshold";
      console.error(
        `[playtest-compact] prod reason=${reasonTag} turn=${event.turnIndex} tokens=${tokens}/${softThreshold} (${pctOfSoft}%) hard=${hardThreshold}`,
      );

      const prodContent =
        boundaryProd && !tokenProd
          ? `[Milestone boundary: ${boundary!.summary} (~${tokens.toLocaleString()} tokens used). ` +
            `This is a clean point to update your durable map/clues/plan with ${notesHint} and call ` +
            `\`playtest_compact\` with \`notes_updated: true\` and a concise \`handoff\` summary (instant 0ms reset).]`
          : `[Context check: ~${tokens.toLocaleString()} tokens used (soft target ${softThreshold.toLocaleString()}, auto-compact at ${hardThreshold.toLocaleString()}). ` +
            `To stay fast and sharp, take a quick pause now to save your current map landmarks, quest clues, NPCs, party/supplies, and next objective to ` +
            `${notesHint}, then call the \`playtest_compact\` tool with \`notes_updated: true\` and a concise \`handoff\` summary (instant compaction).]`;

      return {
        entries: [
          ...event.entries,
          ...pruneEdits,
          {
            type: "custom_message",
            customType: "playtest-compact-prod",
            content: prodContent,
            display: true,
          },
        ],
      };
    }

    if (pruneEdits.length > 0) {
      return {
        entries: [...event.entries, ...pruneEdits],
      };
    }
  });
}
