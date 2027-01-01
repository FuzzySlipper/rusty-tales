using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    /// <summary>
    /// Runs one of the built-in event kinds (text, perception, ask, set,
    /// branch, teleport, treasure, and the end) and returns the
    /// next event, or null when the chain stops here. <see cref="EventChain"/>
    /// runs the kinds a domain registers itself.
    /// </summary>
    internal Definition? RunBuiltInEvent(Definition evt, string kind, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement json = evt.Json;
        switch (kind)
        {
            case "text":
                _state.ViewEvent = json.TryGetProperty("views", out JsonElement views)
                    && views.ValueKind == JsonValueKind.Array
                    && views.GetArrayLength() > 0
                    ? evt
                    : null;
                _state.ViewedCharacter = null;
                string? messageId = json.TryGetProperty("message_id", out JsonElement msgIdEl) && msgIdEl.ValueKind == JsonValueKind.String
                    ? msgIdEl.GetString()
                    : null;
                bool pageWait = json.TryGetProperty("page_wait", out JsonElement pageWaitEl) && pageWaitEl.ValueKind == JsonValueKind.True;
                facts.Add(new TextFact(json.GetProperty("text").GetString()!, messageId, pageWait));
                Definition? nextText = Chain.Next(evt, "$.next");
                if (PauseOnPageWait && pageWait)
                {
                    _awaitingPageWait = true;
                    _pendingPageWaitNext = nextText;
                    return null;
                }

                return nextText;
            case "perception":
                ResolvePerception(evt, dice, facts);
                return Chain.Next(evt, "$.next");
            case "set":
                SetVariable(_rules.Reference(evt, "$.variable"), Evaluate(evt, "$.value", dice), facts);
                return Chain.Next(evt, "$.next");
            case "branch":
                int index = 0;
                foreach (JsonElement _ in json.GetProperty("branches").EnumerateArray())
                {
                    if (Evaluate(evt, $"$.branches[{index}].when", dice).Boolean)
                    {
                        return _rules.Reference(evt, $"$.branches[{index}].next");
                    }

                    index++;
                }

                return Chain.Next(evt, "$.otherwise");
            case "teleport":
                Definition area = json.TryGetProperty("generator", out _) ? AreaGeneration.GeneratedArea(evt, dice) : _rules.Reference(evt, "$.area");
                MovePartyToArea(area, json.GetProperty("entry").GetString()!, dice, facts);
                return Chain.Next(evt, "$.next");
            case "call":
                if (Chain.Next(evt, "$.next") is Definition returnNext)
                {
                    _state.CallStack.Add(returnNext);
                }

                return _rules.Reference(evt, "$.event");
            case "return":
                if (_state.CallStack.Count > Chain.UnwindFloor)
                {
                    int top = _state.CallStack.Count - 1;
                    Definition resumed = _state.CallStack[top];
                    _state.CallStack.RemoveAt(top);
                    return resumed;
                }

                return null;
            case "picture":
                return Chain.Next(evt, "$.next");
            case "select_member":
                return RunSelectMember(evt, dice, facts);
            case "for_each_member":
                return RunForEachMember(evt, dice, facts);
            case "end":
                string endText = json.GetProperty("text").GetString()!;
                _state.Ended = true;
                _state.EndedText = endText;
                facts.Add(new EndedFact(endText));
                return null;
            default:
                throw new InvalidOperationException($"Unhandled built-in event kind '{kind}' on {evt.QualifiedId}.");
        }
    }

    internal List<(int Number, string Label, int PartySlot)> SelectMemberOptions(Definition evt)
    {
        bool includeDead = evt.Json.TryGetProperty("include_dead", out JsonElement deadEl) && deadEl.ValueKind == JsonValueKind.True;
        bool hasWhen = evt.Json.TryGetProperty("when", out _);
        Evaluator evaluator = new(_rules, null);
        List<(int Number, string Label, int PartySlot)> options = [];
        for (int i = 0; i < _state.Party.Count; i++)
        {
            Characters.Character member = _state.Party[i];
            if (!includeDead && member.Durable.Dead)
            {
                continue;
            }

            if (hasWhen)
            {
                Scope scope = Operations.Scope(member.ToCreature());
                if (!Located(evt, "$.when", () => evaluator.Evaluate(_rules.Expression(evt, "$.when"), scope).Boolean))
                {
                    continue;
                }
            }

            string cls = string.IsNullOrWhiteSpace(member.ClassText) ? $"Level {member.Level}" : member.ClassText;
            options.Add((options.Count + 1, $"{member.Name} ({cls})", i + 1));
        }

        return options;
    }

    private Definition? RunSelectMember(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement json = evt.Json;
        string mode = json.TryGetProperty("mode", out JsonElement modeEl) && modeEl.ValueKind == JsonValueKind.String
            ? modeEl.GetString()!
            : (json.TryGetProperty("member", out _) ? "slot" : "choose");

        if (mode == "slot")
        {
            int slot = json.TryGetProperty("member", out JsonElement memEl) && memEl.ValueKind == JsonValueKind.Number
                ? memEl.GetInt32()
                : 1;
            if (slot < 1 || slot > _state.Party.Count)
            {
                return Chain.Next(evt, "$.on_none");
            }

            _state.SelectedMember = slot;
            return Chain.Next(evt, "$.next");
        }

        List<(int Number, string Label, int PartySlot)> eligible = SelectMemberOptions(evt);
        if (eligible.Count == 0)
        {
            return Chain.Next(evt, "$.on_none");
        }

        switch (mode)
        {
            case "choose":
            {
                string prompt = json.TryGetProperty("prompt", out JsonElement promptEl) && !string.IsNullOrWhiteSpace(promptEl.GetString())
                    ? promptEl.GetString()!
                    : "Choose a party member:";
                _state.PendingMenu = evt;
                facts.Add(new MenuFact(prompt, eligible.Select(o => (o.Number, o.Label)).ToList()));
                return null;
            }
            case "first":
                _state.SelectedMember = eligible[0].PartySlot;
                return Chain.Next(evt, "$.next");
            case "random":
            {
                int pick = (int)dice.Roll(1, eligible.Count) - 1;
                _state.SelectedMember = eligible[pick].PartySlot;
                return Chain.Next(evt, "$.next");
            }
            case "best":
            {
                Evaluator evaluator = new(_rules, dice);
                bool hasScore = json.TryGetProperty("score", out _);
                int bestSlot = eligible[0].PartySlot;
                decimal bestScore = decimal.MinValue;
                foreach ((_, _, int slot) in eligible)
                {
                    Characters.Character c = _state.Party[slot - 1];
                    decimal score = hasScore
                        ? Located(evt, "$.score", () => evaluator.Evaluate(_rules.Expression(evt, "$.score"), Operations.Scope(c.ToCreature())).Number)
                        : c.LevelNow;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestSlot = slot;
                    }
                }

                _state.SelectedMember = bestSlot;
                return Chain.Next(evt, "$.next");
            }
            default:
                _state.SelectedMember = eligible[0].PartySlot;
                return Chain.Next(evt, "$.next");
        }
    }

    private Definition? RunForEachMember(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        List<(int Number, string Label, int PartySlot)> eligible = SelectMemberOptions(evt);
        Definition? next = Chain.Next(evt, "$.next");
        if (eligible.Count == 0)
        {
            return next;
        }

        Definition body = _rules.Reference(evt, "$.body");
        bool shouldRestore = !evt.Json.TryGetProperty("restore_selected", out JsonElement rsEl) || rsEl.ValueKind != JsonValueKind.False;
        int? previousSelected = _state.SelectedMember;
        List<string> remainingIds = eligible.Skip(1).Select(o => _state.Party[o.PartySlot - 1].Id).ToList();
        _state.MemberLoops.Add(new MemberLoopFrame
        {
            Event = evt,
            Body = body,
            Next = next,
            RemainingIds = remainingIds,
            RestoreSelected = previousSelected,
            ShouldRestoreSelected = shouldRestore,
            CallStackFloor = _state.CallStack.Count,
        });
        _state.SelectedMember = eligible[0].PartySlot;
        return body;
    }

    /// <summary>Advances the top <c>for_each_member</c> loop frame to its next live party member, or finishes the loop and returns its <c>next</c> event.</summary>
    internal Definition? AdvanceMemberLoop()
    {
        while (_state.MemberLoops.Count > 0)
        {
            MemberLoopFrame frame = _state.MemberLoops[^1];
            while (frame.RemainingIds.Count > 0)
            {
                string nextId = frame.RemainingIds[0];
                frame.RemainingIds.RemoveAt(0);
                int idx = _state.Party.FindIndex(c => string.Equals(c.Id, nextId, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    _state.SelectedMember = idx + 1;
                    return frame.Body;
                }
            }

            _state.MemberLoops.RemoveAt(_state.MemberLoops.Count - 1);
            if (frame.ShouldRestoreSelected)
            {
                _state.SelectedMember = frame.RestoreSelected;
            }

            if (frame.Next is Definition loopNext)
            {
                return loopNext;
            }
        }

        return null;
    }

    /// <summary>
    /// Moves the party to a named entry. <paramref name="facing"/> overrides the entry's own; without
    /// <paramref name="carry"/> (a wiped or respawned party) whatever it had attached stays behind.
    /// </summary>
    internal void MovePartyToArea(
        Definition area,
        string entryName,
        DiceRoller dice,
        List<PlayFact> facts,
        Facing? facing = null,
        bool carry = true)
    {
        Definition previousArea = _state.Area;
        GridExploration.PlaceAt(_state, area, area.Json.GetProperty("entries").GetProperty(entryName));
        if (facing is Facing turned)
        {
            GridExploration.Face(_state, turned);
        }

        ArriveFrom(previousArea, entryName, carry, dice, facts);
    }

    /// <summary>Moves the party to a cell with no entry of its own: a teleport's or a pit's landing, or across a sector's edge.</summary>
    internal void MovePartyToCell(Definition area, int x, int y, Facing facing, DiceRoller dice, List<PlayFact> facts)
    {
        Definition previousArea = _state.Area;
        GridExploration.PlaceAt(_state, area, x, y, facing);
        ArriveFrom(previousArea, "", carry: true, dice, facts);
    }

    /// <summary>Everything that follows from the party standing somewhere it didn't walk to, whichever way it got there.</summary>
    private void ArriveFrom(Definition previousArea, string entryName, bool carry, DiceRoller dice, List<PlayFact> facts)
    {
        Definition area = _state.Area;
        ContinuousWorldDomain.RefreshInitialGrounded(this);
        ClearPresentation();
        Board.HandleRelocation(previousArea, area, _state.X, _state.Y, carry, facts);
        Actors.SnapScheduled(area);
        Domains.Systemic.SystemicDomain.InitializeCurrentArea(this);
        if (Grid.CellFlag(area, _state.X, _state.Y, "spinner"))
        {
            GridExploration.Face(_state, (Facing)(dice.Roll(1, 4) - 1));
        }

        facts.Add(new ArrivedFact(area.Name, _state.X, _state.Y, _state.Facing));
        Claims.PlayerArrives(previousArea.QualifiedId, dice, facts);
        if (_state.Area != area)
        {
            // Whoever is here sent the party on, and it has arrived there.
            return;
        }

        SyncTactics(dice, facts);
        Lighting.RecordExploredCells();
        if (Grid.CellFlag(area, _state.X, _state.Y, "antimagic"))
        {
            Upkeep.DispelAntiMagicConditions(dice, facts);
        }

        Puzzles.SyncWeightedTriggers(previousArea, dice, facts);
        if (_state.Area != previousArea)
        {
            Puzzles.SyncWeightedTriggers(_state.Area, dice, facts);
        }

        if (area != previousArea || entryName.Length > 0)
        {
            RaiseAreaEntered(previousArea.QualifiedId, entryName, dice, facts);
        }
    }
}
