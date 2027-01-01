using System.Globalization;
using System.Text.Json.Nodes;
using Rusty.Engine.Persistence;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Inference;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Persistence;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Trace;
using RustyTales.Presentation;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales play</c>: plays a campaign from a command script (or stdin)
/// and prints the transcript. The runner scopes each command's dice, so a
/// save resumed later rolls exactly as an unbroken run.
/// </summary>
internal static class PlayCommand
{
    public const string Usage =
        "Usage: tales play --campaign <path> [--party <file>,... | --roster <dir>] [--stable <dir>] [--seed <n>] [--rng-sequence <file>] [--new-game <id>=<value>]... [--script <file>] [--save <save>] [--combat-control auto|manual] [--helpers disabled|remote|bundled] [--helpers-url <url>] [--helpers-config <file>] [--trace [<path.jsonl|json>]] [--trace-out <path.jsonl|json>] [--pause-on-page-wait] [--verbose] [--fail-on-refusal] [--store <dir>] [--modules <dir>]... [--extension <id>]...\n"
        + "       tales play --campaign <path> --load <save> [--stable <dir>] [--rng-sequence <file>] [--script <file>] [--save <save>] [--helpers disabled|remote|bundled] [--helpers-url <url>] [--helpers-config <file>] [--trace [<path.jsonl|json>]] [--trace-out <path.jsonl|json>] [--pause-on-page-wait] [--verbose] [--fail-on-refusal] [--store <dir>] [--modules <dir>]... [--extension <id>]...\n"
        + "Omit --party/--roster for campaigns that declare starting_party or allow an empty starting party (party.min == 0). --stable attaches a FileStateStore for cross-module character stable TS operations. A save is a file, or with --store a save slot in that Engine persistence root (the Game's is .runtime/persistence under rusty dev).";

    private sealed record ScriptLine(string Text, int Number);

    /// <summary>Rewrites optional path argument after <c>--trace &lt;path&gt;</c> into <c>--trace --trace-out &lt;path&gt;</c> so both boolean <c>--trace</c> and <c>--trace &lt;path&gt;</c> work seamlessly.</summary>
    private static List<string> NormalizeTraceArgs(IEnumerable<string> args)
    {
        List<string> raw = args.ToList();
        List<string> normalized = new(raw.Count + 1);
        for (int i = 0; i < raw.Count; i++)
        {
            string token = raw[i];
            normalized.Add(token);
            if (token == "--trace" && i + 1 < raw.Count && !raw[i + 1].StartsWith('-'))
            {
                normalized.Add("--trace-out");
                normalized.Add(raw[++i]);
            }
        }

        return normalized;
    }

    public static int Run(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(NormalizeTraceArgs(args), ["--campaign", "--modules", "--extension", "--party", "--roster", "--stable", "--seed", "--rng-sequence", "--new-game", "--script", "--save", "--load", "--store", "--combat-control", "--helpers", "--helpers-url", "--helpers-config", "--trace-out"], ["--trace", "--pause-on-page-wait", "--verbose", "--fail-on-refusal"]);
        bool loading = parsed.Single("--load") is not null;
        if (error is null && (parsed.Positionals.Count != 0 || parsed.Single("--campaign") is null || (loading && (parsed.Single("--party") is not null || parsed.Single("--roster") is not null))))
        {
            error = Usage;
        }

        if (error is null && parsed.Single("--party") is not null && parsed.Single("--roster") is not null)
        {
            error = "Pass either --party or --roster, not both.";
        }

        if (error is null && loading && parsed.Single("--seed") is not null)
        {
            error = "--seed can't be used with --load: a save continues with its own seed.";
        }

        if (error is null && parsed.Has("--fail-on-refusal") && parsed.Single("--script") is null)
        {
            error = "--fail-on-refusal requires --script; it cannot be used with interactive input.";
        }

        ulong seed = 1;
        if (error is null && parsed.Single("--seed") is string seedText && !ulong.TryParse(seedText, NumberStyles.None, CultureInfo.InvariantCulture, out seed))
        {
            error = $"--seed must be a whole number from 0 to {ulong.MaxValue}, but was '{seedText}'.";
        }

        string? store = parsed.Single("--store") is string storeText ? Path.GetFullPath(storeText, workingDirectory) : null;
        if (error is null && store is not null)
        {
            error = SlotError("--load", parsed.Single("--load")) ?? SlotError("--save", parsed.Single("--save"));
            if (error is null && loading && !Directory.Exists(store))
            {
                error = $"--store: there is no persistence root at {store}.";
            }
        }

        Dictionary<string, JsonNode?> newGameOverrides = new(StringComparer.Ordinal);
        foreach (string rawPair in parsed.All("--new-game"))
        {
            int eq = rawPair.IndexOf('=');
            if (eq <= 0)
            {
                return output.UsageError($"--new-game expects <id>=<value>, but was '{rawPair}'.");
            }

            string optId = rawPair[..eq].Trim();
            string optVal = rawPair[(eq + 1)..];
            newGameOverrides[optId] = JsonValue.Create(optVal);
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        CombatControlMode control = CombatControlMode.Automatic;
        if (parsed.Single("--combat-control") is string controlText && !TryControl(controlText, out control))
        {
            return output.UsageError($"--combat-control must be auto or manual, but was '{controlText}'.");
        }

        ForcedSequenceRandom? forcedRandom = null;
        if (parsed.Single("--rng-sequence") is string rngSequenceArg)
        {
            string rngSequencePath = Path.GetFullPath(rngSequenceArg, workingDirectory);
            try
            {
                string rngJson = File.ReadAllText(rngSequencePath);
                forcedRandom = ForcedSequenceRandom.ParseJson(rngJson, DeterministicRandom.Shared);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException)
            {
                return output.UsageError($"--rng-sequence: {exception.Message}");
            }
        }

        // Helpers stay strictly disabled in headless `tales play` unless opted in via --helpers or --helpers-config.
        HelpersHost? helpersHost = null;
        string? helpersModeArg = parsed.Single("--helpers");
        string? helpersUrlArg = parsed.Single("--helpers-url");
        string? helpersConfigArg = parsed.Single("--helpers-config");
        if (helpersModeArg is not null || helpersUrlArg is not null || helpersConfigArg is not null)
        {
            string cfgPath = helpersConfigArg is not null
                ? Path.GetFullPath(helpersConfigArg, workingDirectory)
                : HelpersConfigStore.DefaultConfigPath();
            HelpersConfig helpersConfig = HelpersConfigStore.Load(cfgPath);
            if (helpersModeArg is not null)
            {
                if (!HelpersConfig.TryParseMode(helpersModeArg, out HelpersMode parsedHelpersMode))
                {
                    return output.UsageError($"--helpers must be disabled, remote, or bundled, but was '{helpersModeArg}'.");
                }

                helpersConfig.Mode = HelpersConfig.FormatMode(parsedHelpersMode);
                if (parsedHelpersMode != HelpersMode.Disabled)
                {
                    helpersConfig.Sir.Enabled = true;
                }
            }

            if (helpersUrlArg is not null)
            {
                helpersConfig.Remote.BaseUrl = helpersUrlArg;
                if (helpersModeArg is null)
                {
                    helpersConfig.Mode = "remote";
                    helpersConfig.Sir.Enabled = true;
                }
            }

            List<string> helpersErrors = helpersConfig.Validate();
            if (helpersErrors.Count > 0)
            {
                return output.UsageError(string.Join(" ", helpersErrors));
            }

            helpersHost = new HelpersHost(helpersConfig, cfgPath);
        }

        using HelpersHost? ownedHelpers = helpersHost;

        List<ModuleDiagnostic> problems = [];
        (byte[] Json, string Location)? loadedSave = null;
        if (loading)
        {
            loadedSave = ReadSave(store, parsed.Single("--load")!, workingDirectory, problems);
            if (loadedSave is null)
            {
                return output.Problems(problems);
            }
        }

        // A save loads with the module versions it was made under, even beside newer ones.
        ModuleSet set = ModuleSets.Load(
            Path.GetFullPath(parsed.Single("--campaign")!, workingDirectory),
            parsed.All("--modules").Select(directory => Path.GetFullPath(directory, workingDirectory)).ToList(),
            domains,
            ModuleSets.Extensions(parsed),
            loadedSave is { } loaded ? SaveFile.Modules(loaded.Json) : null);
        if (set.Rules is null || !set.IsValid)
        {
            return output.ModuleErrors(set);
        }

        RuleSet rules = set.Rules;
        CampaignState? state = loadedSave is { } saved
            ? SaveFile.Read(saved.Json, saved.Location, set, problems, output.LoadWarnings)
            : NewGame(rules, set, parsed.Single("--party"), parsed.Single("--roster"), seed, workingDirectory, problems);
        if (state is null)
        {
            return output.Problems(problems);
        }

        // Commands are read once the game is ready, so a save or party that can't load never waits on standard input.
        List<ScriptLine> commands;
        string? scriptPath = parsed.Single("--script") is string script
            ? Path.GetFullPath(script, workingDirectory)
            : null;
        try
        {
            commands = ReadScript(scriptPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return output.UsageError($"--script: {exception.Message}");
        }

        List<PlayStep> transcript = [];
        List<ModuleDiagnostic> refusals = [];
        string? traceOutPath = parsed.Single("--trace-out") is string traceOutRaw
            ? Path.GetFullPath(traceOutRaw, workingDirectory)
            : null;
        CanonicalTraceEmitter? traceEmitter = traceOutPath is not null ? new CanonicalTraceEmitter() : null;
        traceEmitter?.BeginRun(state.Seed, state.Campaign.QualifiedId, forcedRandom?.Metadata.ToJsonObject());
        int traceStepIndex = 0;
        string? stableDir = parsed.Single("--stable") is string stableText ? Path.GetFullPath(stableText, workingDirectory)
            : parsed.Single("--roster") is string rosterText ? Path.GetFullPath(rosterText, workingDirectory)
            : null;
        using FileStateStore? stableStore = stableDir is not null ? new FileStateStore(stableDir, CharacterStableStore.Scope) : null;
        CampaignRunner runner = new(rules, state) { StableStore = stableStore };
        runner.DefaultCombatControl = control;
        runner.CollectCombatBehaviorTraces = parsed.Has("--trace");
        runner.PauseOnPageWait = parsed.Has("--pause-on-page-wait");
        bool includeScriptTraces = parsed.Has("--trace") || parsed.Has("--verbose");
        if (parsed.Has("--verbose"))
        {
            runner.VerboseFeedbackOverride = true;
        }
        bool invalidScript = false;

        void RecordTraceStep(string? input, IReadOnlyList<PlayFact> facts, string? stepError = null)
        {
            if (traceEmitter is null)
            {
                return;
            }

            traceEmitter.RecordStep(traceStepIndex++, input, facts, RawStateCatalog.Capture(runner), stepError);
        }

        void ExecuteScript()
        {
            ITalesRandom random = (ITalesRandom?)forcedRandom ?? DeterministicRandom.Shared;
            if (!loading)
            {
                CampaignTitleScreen.ApplyNewGameState(runner, newGameOverrides);
                List<PlayFact> startFacts = runner.Begin(random);
                CampaignTitleScreen.ApplyNewGameCommands(runner, newGameOverrides, random, startFacts);
                transcript.Add(new PlayStep(null, startFacts));
                RecordTraceStep(null, startFacts);
            }
            else if (runner.ContinuePassing(random) is { Count: > 0 } passed)
            {
                // The save was made while a long wait or journey was still passing.
                transcript.Add(new PlayStep(null, passed));
                RecordTraceStep(null, passed);
            }

            string? pendingSirSuggestion = null;
            foreach (ScriptLine scriptLine in commands)
            {
                string command = scriptLine.Text;

                // A failed wake ends the run there, unless the script itself looks at it or deals with it.
                if (runner.TimeStopped && !CampaignRunner.RunsWhileTimeStopped(command))
                {
                    break;
                }

                if (!CombatScript.IsCombatCommand(command))
                {
                    string effectiveCommand = command;
                    bool usedPendingConfirm = false;
                    if (pendingSirSuggestion is string pending
                        && (string.Equals(command.Trim(), "confirm", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(command.Trim(), "yes", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(command.Trim(), "y", StringComparison.OrdinalIgnoreCase)))
                    {
                        effectiveCommand = pending;
                        usedPendingConfirm = true;
                    }

                    pendingSirSuggestion = null;
                    int commandsBefore = state.Commands;
                    List<PlayFact> facts = runner.Execute(effectiveCommand, random);
                    if (runner.LastFastSystemicMatch is { } fastMatch && helpersHost is { IsOsirisActive: true })
                    {
                        RecordFastSystemicAudit(helpersHost, runner, effectiveCommand, fastMatch);
                    }
                    else if (runner.LastSystemicNoMatchingRule is { } missedRule && helpersHost is { IsOsirisActive: true } && !usedPendingConfirm)
                    {
                        TryResolveOsirisIntent(
                            helpersHost,
                            runner,
                            effectiveCommand,
                            missedRule.Verb,
                            missedRule.SubjectToken,
                            missedRule.TargetToken,
                            random,
                            ref facts);
                    }
                    else if (runner.LastCommandMissedParser && helpersHost is { IsSirActive: true } && !usedPendingConfirm)
                    {
                        ParserContextSnapshot snap = runner.CaptureParserContext();
                        SirContext sirCtx = new(
                            Mode: snap.Mode,
                            Area: snap.Area,
                            Location: snap.Location,
                            ValidCommands: snap.ValidCommands,
                            Targets: snap.Targets,
                            Exits: snap.Exits,
                            RecentText: transcript.TakeLast(4).SelectMany(step => step.Facts.Select(f => f.Describe())).TakeLast(4).ToList());
                        SirDecision decision = helpersHost.RouteSirSync(effectiveCommand, sirCtx);
                        if (decision.Outcome == SirOutcome.AutoExecute && !string.IsNullOrWhiteSpace(decision.CanonicalCommand))
                        {
                            IReadOnlyList<string> cmds = decision.Commands is { Count: > 0 } ? decision.Commands : [decision.CanonicalCommand];
                            state.Commands = commandsBefore;
                            List<PlayFact> routedFacts = [];
                            List<string> executedCmds = [];
                            foreach (string canonical in cmds)
                            {
                                List<PlayFact> stepFacts = runner.Execute(canonical, random);
                                if (runner.LastFastSystemicMatch is { } routedFast && helpersHost.IsOsirisActive)
                                {
                                    RecordFastSystemicAudit(helpersHost, runner, canonical, routedFast);
                                }
                                else if (runner.LastSystemicNoMatchingRule is { } routedMiss && helpersHost.IsOsirisActive)
                                {
                                    TryResolveOsirisIntent(
                                        helpersHost,
                                        runner,
                                        canonical,
                                        routedMiss.Verb,
                                        routedMiss.SubjectToken,
                                        routedMiss.TargetToken,
                                        random,
                                        ref stepFacts);
                                }
                                else if (runner.LastCommandMissedParser)
                                {
                                    break;
                                }

                                executedCmds.Add(canonical);
                                routedFacts.AddRange(stepFacts);
                            }

                            if (executedCmds.Count > 0)
                            {
                                effectiveCommand = string.Join(" ; ", executedCmds);
                                facts = routedFacts;
                            }
                        }
                        else if (decision.Outcome == SirOutcome.Confirm && !string.IsNullOrWhiteSpace(decision.CanonicalCommand))
                        {
                            pendingSirSuggestion = decision.CanonicalCommand;
                            facts.Add(new TextFact($"Sir suggests '{decision.CanonicalCommand}' ({decision.Confidence:P0}) — type 'confirm' to run it."));
                        }
                        else if (decision.Outcome == SirOutcome.Clarify && !string.IsNullOrWhiteSpace(decision.ClarificationMessage))
                        {
                            // If Sir clarified on a structured "<verb> <item> on <target>" / "<verb> <target> with <item>"
                            // whose entities actually exist in-scene, escalate directly to Osiris (#13107).
                            bool escalated = helpersHost.IsOsirisActive
                                && RustyTales.Core.Domains.Systemic.SystemicDomain.TryParseOsirisCandidate(
                                    effectiveCommand,
                                    out string cVerb,
                                    out string? cSubj,
                                    out string cTarg)
                                && TryResolveOsirisIntent(helpersHost, runner, effectiveCommand, cVerb, cSubj, cTarg, random, ref facts);
                            if (!escalated)
                            {
                                facts.Add(new TextFact($"Sir: {decision.ClarificationMessage}"));
                            }
                        }
                        else if (decision.Outcome == SirOutcome.UnmappedIntent && decision.UnmappedIntent is { } unmapped)
                        {
                            if (!TryResolveOsirisIntent(helpersHost, runner, effectiveCommand, unmapped.Verb, unmapped.Item, unmapped.Target, random, ref facts))
                            {
                                string reason = string.IsNullOrWhiteSpace(unmapped.Reason) ? "no matching command exists here" : unmapped.Reason;
                                facts.Add(new TextFact($"Sir: '{unmapped.Verb}' isn't available here ({reason})."));
                            }
                        }
                    }
                    else if (runner.LastCommandMissedParser
                        && helpersHost is { IsOsirisActive: true, IsSirActive: false }
                        && !usedPendingConfirm
                        && RustyTales.Core.Domains.Systemic.SystemicDomain.TryParseOsirisCandidate(
                            effectiveCommand,
                            out string directVerb,
                            out string? directSubj,
                            out string directTarg))
                    {
                        TryResolveOsirisIntent(helpersHost, runner, effectiveCommand, directVerb, directSubj, directTarg, random, ref facts);
                    }

                    transcript.Add(new PlayStep(effectiveCommand, facts));
                    RecordTraceStep(effectiveCommand, facts);
                    if (parsed.Has("--fail-on-refusal"))
                    {
                        AddRefusals(refusals, facts, scriptLine, scriptPath!, state, set.Root!.Id);
                    }

                    continue;
                }

                (CombatScriptCommand? combatCommand, string? scriptError) = CombatScript.Parse(command);
                if (scriptError is not null)
                {
                    invalidScript = true;
                    transcript.Add(new PlayStep(command, [], Error: scriptError));
                    RecordTraceStep(command, [], scriptError);
                    continue;
                }

                CampaignCombatCommandResult result = ExecuteCombat(runner, combatCommand!, random);
                bool trace = parsed.Has("--trace");
                transcript.Add(new PlayStep(
                    command,
                    result.Facts,
                    result,
                    Trace: trace,
                    BehaviorTrace: trace ? result.Observation.BehaviorTrace : null));
                RecordTraceStep(command, result.Facts);
                if (parsed.Has("--fail-on-refusal") && !result.Accepted)
                {
                    AddRefusal(
                        refusals,
                        result.Reason ?? "the combat command was refused.",
                        scriptLine,
                        scriptPath!,
                        state,
                        set.Root!.Id,
                        "Use `combat inspect` to see the active actor, legal actions, target IDs, and paths, then retry with a valid combat choice.");
                }
            }
        }

        try
        {
            Headless(rules, runner, ExecuteScript);
        }
        catch (ForcedRandomException rngError)
        {
            ModuleDiagnostic diag = new("rng.sequence", rngError.Message, set.Root!.Id, parsed.Single("--rng-sequence") ?? "--rng-sequence");
            if (parsed.Has("--fail-on-refusal") && refusals.Count > 0)
            {
                refusals.Add(diag);
                return output.PlayFailure(state, transcript, refusals, includeScriptTraces);
            }

            output.PlayTranscript(state, transcript, includeScriptTraces);
            return output.Problems([diag]);
        }
        catch (RuleFailure failure)
        {
            if (parsed.Has("--fail-on-refusal") && refusals.Count > 0)
            {
                refusals.Add(failure.Diagnostic);
                return output.PlayFailure(state, transcript, refusals, includeScriptTraces);
            }

            output.PlayTranscript(state, transcript, includeScriptTraces);
            return output.Problems([failure.Diagnostic]);
        }

        if (traceEmitter is not null && traceOutPath is not null)
        {
            TraceDocument traceDoc = traceEmitter.Complete();
            string? traceDir = Path.GetDirectoryName(traceOutPath);
            if (!string.IsNullOrEmpty(traceDir))
            {
                Directory.CreateDirectory(traceDir);
            }

            bool isJsonLines = traceOutPath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                || traceOutPath.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase);
            string serialized = isJsonLines
                ? CanonicalTraceEmitter.WriteJsonLines(traceDoc)
                : CanonicalTraceEmitter.WriteJson(traceDoc);
            File.WriteAllText(traceOutPath, serialized);
        }

        if (parsed.Single("--save") is string save && Save(store, save, SaveFile.ToJson(state, set), workingDirectory) is ModuleDiagnostic problem)
        {
            return output.Problems([problem]);
        }

        if (FailedWake(runner, state) is ModuleDiagnostic failedWake)
        {
            refusals.Add(failedWake);
        }

        if (refusals.Count > 0)
        {
            return output.PlayFailure(state, transcript, refusals, includeScriptTraces);
        }

        output.PlayTranscript(state, transcript, includeScriptTraces);
        return invalidScript ? TalesCli.Invalid : TalesCli.Ok;
    }

    /// <summary>Runs <paramref name="play"/> with the spatial Engine a continuous area needs, and without one otherwise.</summary>
    internal static void Headless(RuleSet rules, CampaignRunner runner, Action play)
    {
        if (!rules.HasContinuousAreas)
        {
            play();
            return;
        }

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            runner.SpatialBackend = new EngineSpatialBackend(engine.Spatial, engine.Crowd);
            try
            {
                play();
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    /// <summary>What a run that ends with time stopped reports, so that it never passes for a good one.</summary>
    internal static ModuleDiagnostic? FailedWake(CampaignRunner runner, CampaignState state)
    {
        return Core.Domains.SimulationsDomain.FailureIn(state.Domains) is Sdk.Simulations.GroupFailure failure
            ? new ModuleDiagnostic(
                "simulation.failed",
                $"Time stopped at {runner.Calendar.DateAt(failure.AtMs).Formatted}: {failure.Simulation} \"{failure.Group}\" failed: {failure.Cause}. Fix it and use `simulation retry`, or go on without the group with `simulation set_aside`; --save keeps this moment.",
                failure.Simulation[..failure.Simulation.IndexOf(':', StringComparison.Ordinal)])
            : null;
    }

    private static CampaignCombatCommandResult ExecuteCombat(CampaignRunner runner, CombatScriptCommand command, ITalesRandom random)
    {
        if (command is CombatInspectCommand)
        {
            CombatObservation? observation = runner.Fights.ObserveCombat(random);
            return observation is null
                ? new CampaignCombatCommandResult(false, "No combat is waiting for a command.", CombatScript.EmptyObservation(), [])
                : new CampaignCombatCommandResult(true, null, observation, []);
        }

        if (command is CombatAutoStepCommand)
        {
            CombatObservation? observation = runner.Fights.ObserveCombat(random);
            if (observation is null)
            {
                return new CampaignCombatCommandResult(false, "No combat is waiting for a command.", CombatScript.EmptyObservation(), []);
            }

            if (observation.ActiveActorId is not string activeActor)
            {
                return new CampaignCombatCommandResult(false, "Combat is advancing automatically; there is no active actor to step.", observation, []);
            }

            CombatantObservation? activeCombatant = observation.Combatants.FirstOrDefault(combatant => combatant.Id == activeActor);
            if (activeCombatant?.Controller != CombatControlMode.Manual)
            {
                return new CampaignCombatCommandResult(false, $"Active actor '{activeActor}' is already automatic; use combat control {activeActor} manual before auto-step, or keep the persistent automatic controller.", observation, []);
            }

            return runner.Fights.StepCombatAutomatically(activeActor, random);
        }

        return command switch
        {
            CombatContinueCommand => runner.Fights.ResumeCombat(random),
            CombatControlCommand control => runner.Fights.SetCombatController(control.ActorId, control.Mode, random),
            CombatUseActionCommand action => runner.Fights.SubmitCombat(ResolveUseActionCell(runner, action, random), random),
            CombatMoveCommand move => runner.Fights.SubmitCombat(new CombatCommand.UseAction(move.ActorId, move.ActionId, [move.TargetId], move.Path), random),
            CombatEndTurnCommand endTurn => runner.Fights.SubmitCombat(new CombatCommand.EndTurn(endTurn.ActorId), random),
            CombatTakeBackCommand takeBack => runner.Fights.SubmitCombat(new CombatCommand.TakeBack(takeBack.ActorId), random),
            CombatReadyCommand => runner.Fights.SubmitCombat(new CombatCommand.Ready(), random),
            CombatSurrenderCommand => runner.Fights.SubmitCombat(new CombatCommand.Surrender(0), random),
            CombatDisengageCommand => runner.Fights.SubmitCombat(new CombatCommand.Disengage(0), random),
            CombatDecisionCommand decision => runner.Fights.SubmitCombat(new CombatCommand.Decide(decision.DecisionId, decision.OptionId), random),
            _ => new CampaignCombatCommandResult(false, "The combat script command is not supported.", CombatScript.EmptyObservation(), []),
        };
    }

    private static CombatCommand.UseAction ResolveUseActionCell(CampaignRunner runner, CombatUseActionCommand action, ITalesRandom random)
    {
        Cell? targetCell = action.TargetCell;
        if (targetCell is null && !string.IsNullOrWhiteSpace(action.Direction)
            && CombatGeometry.TryParseDirection(action.Direction, out int dx, out int dy))
        {
            CombatObservation? obs = runner.Fights.ObserveCombat(random);
            Cell? actorPos = obs?.Combatants.FirstOrDefault(m => string.Equals(m.Id, action.ActorId, StringComparison.Ordinal))?.Position;
            if (actorPos is Cell pos)
            {
                targetCell = new Cell(pos.X + dx, pos.Y + dy, pos.Floor);
            }
        }

        return action.ToAction(targetCell);
    }

    private static bool TryControl(string text, out CombatControlMode mode)
    {
        mode = text.ToLowerInvariant() switch
        {
            "auto" or "automatic" => CombatControlMode.Automatic,
            "manual" => CombatControlMode.Manual,
            _ => (CombatControlMode)(-1),
        };
        return mode is CombatControlMode.Automatic or CombatControlMode.Manual;
    }

    private static void AddRefusals(
        List<ModuleDiagnostic> diagnostics,
        IReadOnlyList<PlayFact> facts,
        ScriptLine scriptLine,
        string scriptPath,
        CampaignState state,
        string campaignModule)
    {
        foreach (RefusedFact refused in facts.OfType<RefusedFact>())
        {
            AddRefusal(
                diagnostics,
                refused.Reason,
                scriptLine,
                scriptPath,
                state,
                campaignModule,
                $"Use status or look in the script and `tales map render {state.Area.QualifiedId} --module <campaign path>` to inspect the current state and map before retrying.");
        }

        foreach (RustyTales.Sdk.Scripts.ScriptRefusedFact refused in facts.OfType<RustyTales.Sdk.Scripts.ScriptRefusedFact>())
        {
            AddRefusal(
                diagnostics,
                $"{refused.Module}'s {refused.Call}: {refused.Reason}",
                scriptLine,
                scriptPath,
                state,
                campaignModule,
                $"Use status or look in the script and `tales map render {state.Area.QualifiedId} --module <campaign path>` to inspect the current state and map before retrying.");
        }
    }

    private static void AddRefusal(
        List<ModuleDiagnostic> diagnostics,
        string reason,
        ScriptLine scriptLine,
        string scriptPath,
        CampaignState state,
        string campaignModule,
        string guidance)
    {
        diagnostics.Add(new ModuleDiagnostic(
            "play.refusal",
            $"Script line {scriptLine.Number} command '{scriptLine.Text}' was refused: {reason} The party is in {state.Area.QualifiedId} at [{state.X}, {state.Y}], facing {Facings.Name(state.Facing)}. {guidance}",
            campaignModule,
            scriptPath,
            $"line {scriptLine.Number}"));
    }

    internal static string? SlotError(string option, string? slot)
    {
        return slot is null || SaveSlots.IsValidName(slot)
            ? null
            : $"{option} names a save slot when --store is given; '{slot}' isn't one. Use {SaveSlots.NameDescription}.";
    }

    /// <summary>The save's JSON and where it came from (a file, or a slot in the store), for messages.</summary>
    internal static (byte[] Json, string Location)? ReadSave(string? store, string save, string workingDirectory, List<ModuleDiagnostic> problems)
    {
        if (store is null)
        {
            string path = Path.GetFullPath(save, workingDirectory);
            try
            {
                return (File.ReadAllBytes(path), path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                problems.Add(new ModuleDiagnostic("save.read", $"Can't read the save: {exception.Message}", File: path));
                return null;
            }
        }

        string location = $"{SaveSlots.Location(save)} in {store}";
        byte[]? json;
        try
        {
            using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = store });
            json = host.Call(engine =>
            {
                using SaveSlots slots = new(new EngineStateStore(engine, SaveSlots.Scope));
                return slots.Read(save);
            });
        }
        catch (PersistenceStorageException exception)
        {
            problems.Add(new ModuleDiagnostic("save.store", $"Can't read the save: {exception.Message}", File: location));
            return null;
        }

        if (json is null)
        {
            problems.Add(new ModuleDiagnostic("save.store", $"The slot is empty. Save to it with --store {store} --save {save}.", File: location));
            return null;
        }

        return (json, location);
    }

    internal static ModuleDiagnostic? Save(string? store, string save, string json, string workingDirectory)
    {
        if (store is null)
        {
            string full = Path.GetFullPath(save, workingDirectory);
            try
            {
                File.WriteAllText(full, json);
                return null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new ModuleDiagnostic("save.write", $"Can't write the save: {exception.Message}", File: full);
            }
        }

        try
        {
            using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = store });
            host.Call(engine =>
            {
                using SaveSlots slots = new(new EngineStateStore(engine, SaveSlots.Scope));
                slots.Write(save, json);
            });
            return null;
        }
        catch (PersistenceStorageException exception)
        {
            return new ModuleDiagnostic("save.store", $"Can't write the save: {exception.Message}", File: $"{SaveSlots.Location(save)} in {store}");
        }
    }

    internal static CampaignState? NewGame(RuleSet rules, ModuleSet set, string? partyFiles, string? rosterDir, ulong seed, string workingDirectory, List<ModuleDiagnostic> problems)
    {
        List<Definition> campaigns = rules.OfType(DefinitionTypes.Campaign).Where(campaign => campaign.Module == set.Root!.Id).ToList();
        if (campaigns.Count != 1)
        {
            problems.Add(new ModuleDiagnostic("play.campaign", $"--campaign must be a campaign module; {set.Root!.Id} has no campaign definition."));
            return null;
        }

        List<Character> party = [];
        List<Character>? reserves = null;
        if (!PartyDomain.IsIn(rules.Domains))
        {
            // Without the party domain the campaign plays with no party: its own domains keep who plays.
            if (partyFiles is not null || rosterDir is not null)
            {
                problems.Add(new ModuleDiagnostic("play.party", $"{campaigns[0].Name}'s module set has no party domain, so it takes no --party or --roster.", campaigns[0].Module, campaigns[0].File, "$.party"));
                return null;
            }
        }
        else if (rosterDir is not null)
        {
            string fullRosterDir = Path.GetFullPath(rosterDir, workingDirectory);
            using FileStateStore rosterStore = new(fullRosterDir, CharacterStableStore.Scope);
            List<string> warnings = [];
            List<StableEntry> entries = CharacterStableStore.Load(rosterStore, warnings);
            if (CharacterRoster.LoadStartingPartyAndReserves(set, campaigns[0], entries, problems) is not (List<Character> activeParty, List<Character> rosterReserves))
            {
                return null;
            }

            party.AddRange(activeParty);
            reserves = rosterReserves;
        }
        else if (partyFiles is not null)
        {
            foreach (string file in partyFiles.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (CharacterFile.Read(Path.GetFullPath(file, workingDirectory), set, problems) is Character character)
                {
                    party.Add(character);
                }
            }
        }
        else if (CampaignRunner.StartingParty(rules, campaigns[0]) is List<Character> fixedParty)
        {
            party.AddRange(fixedParty);
        }
        else if (PartyDomain.SizeOf(campaigns[0]).Min == 0)
        {
            // Party-free (or min: 0) campaign starts cleanly with an empty party.
        }
        else
        {
            problems.Add(new ModuleDiagnostic("play.party", $"{campaigns[0].Name} has no starting_party; pass --party <file>,..., --roster <dir>, or declare starting_party on the campaign.", campaigns[0].Module, campaigns[0].File, "$.party"));
            return null;
        }

        (int min, int max) = PartyDomain.SizeOf(campaigns[0]);
        if (problems.Count == 0 && PartyDomain.IsIn(rules.Domains) && (party.Count < min || party.Count > max))
        {
            problems.Add(new ModuleDiagnostic("play.party", $"{campaigns[0].Name} takes a party of {min} to {max}; this one has {party.Count}.", campaigns[0].Module, campaigns[0].File, "$.party"));
        }

        if (problems.Count > 0)
        {
            return null;
        }

        try
        {
            return CampaignRunner.NewState(rules, campaigns[0], party, seed, roster: reserves);
        }
        catch (RuleFailure failure)
        {
            problems.Add(failure.Diagnostic);
            return null;
        }
    }

    private static List<ScriptLine> ReadScript(string? scriptPath)
    {
        IEnumerable<string> lines = scriptPath is null
            ? ReadAll(Console.In)
            : File.ReadAllLines(scriptPath);
        return lines
            .Select((line, index) => new ScriptLine(StripComment(line).Trim(), index + 1))
            .Where(line => line.Text.Length > 0)
            .ToList();
    }

    private static string StripComment(string line)
    {
        char quote = '\0';
        bool hasToken = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < line.Length && (line[i + 1] == quote || line[i + 1] == '\\'))
                {
                    i++;
                }
                else if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c == '#')
            {
                return line[..i];
            }

            if (c == '"' || (c == '\'' && !hasToken && line.IndexOf('\'', i + 1) >= 0))
            {
                quote = c;
                hasToken = true;
                continue;
            }

            hasToken = !char.IsWhiteSpace(c);
        }

        return line;
    }

    private static void RecordFastSystemicAudit(
        HelpersHost helpers,
        CampaignRunner runner,
        string rawInput,
        CampaignRunner.SystemicNoMatchingRule match)
    {
        RustyTales.Core.Domains.Systemic.SystemicAdjudicationSnapshot? snap =
            RustyTales.Core.Domains.Systemic.OsirisSystemicBridge.CaptureContext(
                runner,
                match.Verb,
                match.SubjectToken,
                match.TargetToken);
        if (snap is null)
        {
            return;
        }

        OsirisAdjudicationRequest req = ToOsirisRequest(rawInput, snap);
        helpers.RecordFastRuleAudit(
            req.ModuleId,
            req.Verb,
            rawInput,
            OsirisRulingCache.ComputeStateKey(req),
            OsirisVerdict.Matched,
            0.05);
    }

    private static OsirisAdjudicationRequest ToOsirisRequest(
        string rawInput,
        RustyTales.Core.Domains.Systemic.SystemicAdjudicationSnapshot snap)
    {
        static OsirisEntitySnapshot MapEntity(RustyTales.Core.Domains.Systemic.SystemicEntitySnapshot e) =>
            new(e.Id, e.Name, e.Kind, e.Tags, e.Conditions, e.Material, e.State, e.Sealed, e.Contents, e.Description);

        return new OsirisAdjudicationRequest(
            snap.ModuleId,
            snap.Verb,
            rawInput,
            snap.Subject is null ? null : MapEntity(snap.Subject),
            MapEntity(snap.Target),
            snap.NearbyEntities.Select(MapEntity).ToList(),
            snap.Stimuli.Select(s => new OsirisVocabStimulus(s.Id, s.Name, s.Description)).ToList(),
            snap.Conditions.Select(c => new OsirisVocabCondition(c.Id, c.Name, c.Description)).ToList(),
            snap.Materials.Select(m => new OsirisVocabMaterial(m.Id, m.Tag, m.Reactions)).ToList(),
            snap.ItemIds,
            snap.WorldExceptionTags,
            snap.Flows is null
                ? null
                : new OsirisFlowsContext(
                    snap.Flows.BurningVoxels,
                    snap.Flows.BurningKw,
                    snap.Flows.SmokeGrams,
                    snap.Flows.WaterCubicMetres,
                    snap.Flows.LocalNote));
    }

    private static bool TryResolveOsirisIntent(
        HelpersHost helpers,
        CampaignRunner runner,
        string rawInput,
        string verb,
        string? subjectToken,
        string? targetToken,
        ITalesRandom random,
        ref List<PlayFact> facts)
    {
        if (!helpers.IsOsirisActive)
        {
            return false;
        }

        RustyTales.Core.Domains.Systemic.SystemicAdjudicationSnapshot? snap =
            RustyTales.Core.Domains.Systemic.OsirisSystemicBridge.CaptureContext(
                runner,
                verb,
                subjectToken,
                targetToken);
        if (snap is null)
        {
            return false;
        }

        OsirisAdjudicationRequest req = ToOsirisRequest(rawInput, snap);

        OsirisAdjudication ruling = helpers.AdjudicateOsirisSync(req);
        if (ruling.Verdict == OsirisVerdict.Matched && ruling.Operations.Count > 0)
        {
            List<RustyTales.Core.Domains.Systemic.SystemicClosedOp> ops = ruling.Operations
                .Select(o => new RustyTales.Core.Domains.Systemic.SystemicClosedOp(
                    o.Op, o.To, o.Stimulus, o.Amount, o.Condition, o.Item, o.Count, o.Key, o.Value, o.Text))
                .ToList();
            string pathTag = ruling.Path == OsirisDecisionPath.Cache ? "cache" : "osiris";
            facts = RustyTales.Core.Domains.Systemic.OsirisSystemicBridge.ApplyClosedOps(
                runner,
                snap,
                ops,
                ruling.ConsumeSubject,
                ruling.NarrationText,
                random,
                $"osiris:{pathTag}");
            return true;
        }

        if (ruling.Verdict == OsirisVerdict.Invalid && !string.IsNullOrWhiteSpace(ruling.InvalidReason))
        {
            facts = [new RefusedFact(ruling.InvalidReason)];
            return true;
        }

        if (ruling.Verdict == OsirisVerdict.MissingVocabulary)
        {
            string concepts = ruling.MissingConcepts is { Count: > 0 } ? string.Join(", ", ruling.MissingConcepts) : "unknown";
            string effect = string.IsNullOrWhiteSpace(ruling.SuggestedEffect) ? "unrepresented interaction" : ruling.SuggestedEffect;
            facts.Add(new TextFact($"Osiris [missing_vocabulary]: needs [{concepts}] — {effect}"));
            return true;
        }

        return false;
    }

    private static IEnumerable<string> ReadAll(TextReader reader)
    {
        while (reader.ReadLine() is string line)
        {
            yield return line;
        }
    }
}
