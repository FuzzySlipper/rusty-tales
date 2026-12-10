/**
 * Pi extension for long-horizon Rusty Tales playtesting (especially local models).
 *
 * Monitors active context size between tool rounds inside a single prompt run:
 *   1. Soft threshold (default min(35% of window, 36K tokens)): injects a nudge
 *      asking the agent to save its map, quest clues, supplies, and next plan
 *      into `tales notes` and then call `playtest_compact`.
 *   2. `playtest_compact` tool (gated on `notes_updated: true`): compacts in-line
 *      at `turn_end` using a self-retaining CompactionEntry (`firstKeptEntryId: null`)
 *      and resumes immediately in the same `pi -p` run, working cleanly even with
 *      `--no-session` (zero disk session bloat).
 *   3. Hard safety valve (default ~1.5x soft or 60K tokens): auto-compacts if
 *      the agent ignores soft nudges so local models never stall in deep context.
 *
 * Usage:
 *   TALES_PLAYTEST_NOTES_SESSION=inkling-v3 \
 *   TALES_PLAYTEST_INSTANCE=inkling-v3 \
 *   TALES_PLAYTEST_COMPACT_TOKENS=36000 \
 *   pi -p --no-session -e scripts/pi-playtest-compact.ts --tools bash,write ...
 */

import {
  type ExtensionAPI,
  estimateTokens,
  generateSummaryWithUsage,
} from "@earendil-works/pi-coding-agent";
import { Type } from "typebox";

interface PendingCompact {
  handoff?: string;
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
  const softTokensCfg = envPositiveInt("TALES_PLAYTEST_COMPACT_TOKENS", 36000);
  const softPctCfg = envPositiveInt("TALES_PLAYTEST_COMPACT_PCT", 35);
  const hardTokensOverride = optionalEnvPositiveInt("TALES_PLAYTEST_HARD_COMPACT_TOKENS");
  const hardPctCfg = envPositiveInt("TALES_PLAYTEST_HARD_COMPACT_PCT", 55);
  const prodCooldown = envPositiveInt("TALES_PLAYTEST_PROD_COOLDOWN", 6);

  const notesSession = (process.env.TALES_PLAYTEST_NOTES_SESSION || "").trim();
  const talesBin = (process.env.TALES_PLAYTEST_TALES_BIN || "tales").trim();
  const instance = (process.env.TALES_PLAYTEST_INSTANCE || "").trim();
  const debug = process.env.TALES_PLAYTEST_COMPACT_DEBUG === "1";

  let pendingCompact: PendingCompact | null = null;
  let lastProdTurn = -999;
  let lastCompactTurn = -999;
  let compactionCount = 0;

  const notesHint = notesSession
    ? `\`${talesBin} notes set <name> "<text>" --tag <tags> --session ${notesSession}\` (and \`notes list|get|search --session ${notesSession}\`)`
    : `\`${talesBin} notes set <name> "<text>" --tag <tags>\` (and \`notes list|get|search\`)`;

  const observeHint = instance
    ? `\`${talesBin} live observe --instance ${instance}\``
    : `\`${talesBin} live observe\``;

  pi.registerTool({
    name: "playtest_compact",
    label: "Compact playtest context",
    description:
      "Compact conversation history mid-playthrough to keep context fast and sharp. " +
      "Before calling this tool, save your durable map, quest clues, party/supply state, and next plan " +
      "into `tales notes`, then call this tool with notes_updated=true and an optional brief handoff summary. " +
      "Compaction runs immediately after this turn and resumes automatically.",
    parameters: Type.Object({
      notes_updated: Type.Boolean({
        description:
          "Must be true to confirm you have saved or verified your current quest clues, map notes, and next plan in `tales notes`.",
      }),
      handoff: Type.Optional(
        Type.String({
          description:
            "Optional concise handoff note (current area/coords, active goal, saved note names, immediate next step) to preserve verbatim in the compacted summary.",
        }),
      ),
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

      pendingCompact = { handoff: params.handoff };
      if (debug) console.error(`[playtest-compact] tool accepted handoff=${JSON.stringify(params.handoff ?? "")}`);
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

  pi.on("session_before_compact", async (event) => {
    if (!event.customInstructions) {
      // Let default compaction run with playtest-aware instructions if it ever fires directly.
      return;
    }
  });

  pi.on("turn_end", async (event, ctx) => {
    if (debug) {
      console.error(
        `[playtest-compact] turn_end turn=${event.turnIndex} outcome=${event.outcome} ` +
          `tools=${event.toolResults.length} pending=${pendingCompact !== null}`,
      );
    }
    if (event.outcome !== "completed") return;

    const hasPendingRequest = pendingCompact !== null;
    const isActiveToolLoop = event.toolResults.length > 0;

    // Never trap a finished agent that stopped making tool calls and didn't request compaction.
    if (!hasPendingRequest && !isActiveToolLoop) return;

    const windowSize = ctx.model?.contextWindow || 128000;
    const softThreshold = Math.min(softTokensCfg, Math.floor((windowSize * softPctCfg) / 100));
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
          `[playtest-compact] compacted #${compactionCount} reason=${reason} turn=${event.turnIndex} ` +
            `tokensBefore=${tokens} summaryChars=${result.text.length}`,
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
                reason,
                compactionCount,
                tokensBefore: tokens,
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

    // Soft prod: remind the agent to persist durable notes and call playtest_compact.
    if (
      isActiveToolLoop &&
      tokens >= softThreshold &&
      event.turnIndex - lastProdTurn >= prodCooldown
    ) {
      lastProdTurn = event.turnIndex;
      const pctOfSoft = Math.round((tokens / Math.max(1, softThreshold)) * 100);
      console.error(
        `[playtest-compact] prod turn=${event.turnIndex} tokens=${tokens}/${softThreshold} (${pctOfSoft}%) hard=${hardThreshold}`,
      );

      const prodContent =
        `[Context check: ~${tokens.toLocaleString()} tokens used (soft target ${softThreshold.toLocaleString()}, auto-compact at ${hardThreshold.toLocaleString()}). ` +
        `To stay fast and sharp, take a quick pause now to save your current map landmarks, quest clues, NPCs, party/supplies, and next objective to ` +
        `${notesHint}, then call the \`playtest_compact\` tool with \`notes_updated: true\` and a brief \`handoff\` note.]`;

      return {
        entries: [
          ...event.entries,
          {
            type: "custom_message",
            customType: "playtest-compact-prod",
            content: prodContent,
            display: true,
          },
        ],
      };
    }
  });
}
