using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Combat;

/// <summary>
/// Advanced combat spell semantics (#11686):
/// side-switching (charm/mind control), creature transformation (polymorph/slime),
/// time stop (turn freezing), and global combat lighting overrides (eclipse/darkness).
/// </summary>
public sealed partial class CombatRunner
{
    private CombatTimeStopState? _timeStop;
    private CombatLightingState? _combatLighting;

    private void InitializeOriginalSides()
    {
        foreach (Combatant member in Everyone)
        {
            if (member.OriginalSide < 0)
            {
                member.OriginalSide = member.Side;
            }
        }
    }

    private void ApplySwitchSide(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, Combatant who, int before)
    {
        if (who.Defeated)
        {
            return;
        }

        if (who.OriginalSide < 0)
        {
            who.OriginalSide = who.Side;
        }

        string sideMode = operation.TryGetProperty("side", out JsonElement sideEl) && sideEl.ValueKind == JsonValueKind.String
            ? sideEl.GetString()!
            : "actor";

        if (sideMode == "original")
        {
            RevertSideSwitch(who, before, actor);
            return;
        }

        int newSide = sideMode == "opposite"
            ? (who.Side == 0 ? 1 : 0)
            : actor.Side;

        int? rounds = null;
        if (operation.TryGetProperty("rounds", out _))
        {
            int evaluated = (int)decimal.Truncate(Number(owner, $"{path}.rounds", scope));
            if (evaluated <= 0)
            {
                return;
            }

            rounds = evaluated;
        }

        if (who.Side == who.OriginalSide && who.OriginalController is null)
        {
            who.OriginalController = who.Controller;
        }

        string controllerMode = operation.TryGetProperty("controller", out JsonElement ctrlEl) && ctrlEl.ValueKind == JsonValueKind.String
            ? ctrlEl.GetString()!
            : "automatic";

        who.Side = newSide;
        who.SideOverrideRounds = newSide == who.OriginalSide ? null : rounds;
        who.SideOverrideAppliedThisTurn = newSide != who.OriginalSide && ReferenceEquals(who, _activeActor);

        if (newSide != who.OriginalSide)
        {
            who.Controller = controllerMode switch
            {
                "manual" => CombatControlMode.Manual,
                "inherit" => who.Controller,
                _ => CombatControlMode.Automatic,
            };
        }
        else if (who.OriginalController is CombatControlMode restored)
        {
            who.Controller = restored;
            who.OriginalController = null;
        }

        Record(new SideSwitchedFact(who.DisplayName, newSide, who.SideOverrideRounds, Reverted: newSide == who.OriginalSide), before, actor, [who]);
    }

    private void RevertSideSwitch(Combatant who, int? before = null, Combatant? source = null)
    {
        if (who.OriginalSide < 0 || (who.Side == who.OriginalSide && who.SideOverrideRounds is null))
        {
            return;
        }

        who.Side = who.OriginalSide;
        who.SideOverrideRounds = null;
        who.SideOverrideAppliedThisTurn = false;
        if (who.OriginalController is CombatControlMode restored)
        {
            who.Controller = restored;
            who.OriginalController = null;
        }

        Record(new SideSwitchedFact(who.DisplayName, who.Side, null, Reverted: true), before, source ?? who, [who]);
    }

    private void TickSideSwitchAtTurnEnd(Combatant who)
    {
        if (who.SideOverrideRounds is not int left)
        {
            who.SideOverrideAppliedThisTurn = false;
            return;
        }

        if (who.SideOverrideAppliedThisTurn)
        {
            who.SideOverrideAppliedThisTurn = false;
            return;
        }

        left--;
        if (left > 0)
        {
            who.SideOverrideRounds = left;
            return;
        }

        RevertSideSwitch(who);
    }

    /// <summary>Reads every fighter's sheet and what it can do again, after anything at all may have happened to its character.</summary>
    internal void RefreshFighters()
    {
        RefreshSheets();
        foreach (Combatant member in _sides.SelectMany(side => side.Members))
        {
            member.RefreshUsesAndReactions(_rules, _combat);
        }
    }

    /// <summary>Reads again what every fighter's character is and has, after something outside the fight's own rules may have changed it.</summary>
    internal void RefreshSheets()
    {
        foreach (Combatant member in Everyone)
        {
            member.RefreshSheet();
        }
    }

    /// <summary>
    /// Moves a stat of <paramref name="who"/> for good, at once. A shape it has assumed changes too, and the
    /// change is still there when it takes its own form again.
    /// </summary>
    private bool AlterStat(Combatant who, string stat, decimal delta, out decimal applied, out decimal after)
    {
        decimal changed = 0;
        decimal now = 0;
        bool known = InTrueForm(who, () => who.Character is Character character
            ? CharacterMutations.ApplyAlterStat(_rules, character, stat, delta, out changed, out now)
            : CharacterMutations.ApplyAlterStatToCreature(_rules, who.Creature, stat, delta, out changed, out now));
        if (known && who.ActiveTransform is CombatTransformRecord form && stat != "age")
        {
            bool track = _rules.TryTrack(stat, out _, out _);
            if (track || form.FormValues.ContainsKey(stat))
            {
                CharacterMutations.ApplyAlterStatToCreature(_rules, who.Creature, stat, delta, out changed, out now);
                if (!track)
                {
                    form.FormValues[stat] = who.Creature.Values[stat];
                }
            }
        }

        applied = changed;
        after = now;
        return known;
    }

    /// <summary>Takes levels from <paramref name="who"/> for good, at once, with what they gave it. Returns the change made.</summary>
    private int AlterLevel(Combatant who, int delta, out int level)
    {
        int applied = 0;
        int now = 0;
        CombatTransformRecord? form = who.ActiveTransform;
        string? track = _rules.LevelTrack?.Id;
        decimal? before = track is null ? null : form?.OriginalTrackMaximums.GetValueOrDefault(track);
        InTrueForm(who, () =>
        {
            applied = who.Character is Character character
                ? CharacterMutations.ApplyAlterLevel(_rules, character, delta, out now)
                : CharacterMutations.ApplyAlterLevelToCreature(_rules, who.Creature, delta, out now);
            return applied != 0;
        });
        if (before - form?.OriginalTrackMaximums.GetValueOrDefault(track!) is decimal lost && lost > 0)
        {
            // The shape loses as much as the form under it.
            TrackValue value = who.Creature.Track(track!);
            value.Max = value.Max is decimal maximum ? Math.Min(maximum, Math.Max(1, maximum - lost)) : null;
            value.Current = value.Current > value.Max ? value.Max : value.Current;
        }

        who.RefreshUsesAndReactions(_rules, _combat);
        level = now;
        return applied;
    }

    /// <summary>
    /// Makes <paramref name="change"/> to the form <paramref name="who"/> had before it was transformed, whose
    /// track maxima are kept aside meanwhile, and reads its sheet again.
    /// </summary>
    private static bool InTrueForm(Combatant who, Func<bool> change)
    {
        if (who.ActiveTransform is not CombatTransformRecord active)
        {
            bool made = change();
            who.RefreshSheet();
            return made;
        }

        Dictionary<string, TrackValue> shape = [];
        foreach ((string id, decimal? maximum) in active.OriginalTrackMaximums)
        {
            TrackValue value = who.Creature.Track(id);
            shape[id] = new TrackValue { Current = value.Current, Max = value.Max };
            value.Max = maximum;
        }

        Combatant.SetValues(who.Creature.Values, active.OriginalValues);
        bool changed = change();
        if (who.Character is null)
        {
            Combatant.SetValues(active.OriginalValues, who.Creature.Values);
        }

        foreach ((string id, TrackValue held) in shape)
        {
            TrackValue value = who.Creature.Track(id);
            active.OriginalTrackMaximums[id] = value.Max;
            value.Max = held.Max;
            value.Current = held.Current;
        }

        who.RefreshSheet();
        return changed;
    }

    private void ApplyTransform(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, Combatant who, int before)
    {
        if (who.Defeated)
        {
            return;
        }

        bool revert = operation.TryGetProperty("revert", out JsonElement revertEl) && revertEl.GetBoolean();
        if (revert)
        {
            RevertTransform(who, before, actor);
            return;
        }

        if (!operation.TryGetProperty("monster", out _))
        {
            return;
        }

        Definition monster = _rules.Reference(owner, $"{path}.monster");
        string tracksMode = operation.TryGetProperty("tracks", out JsonElement tracksEl) && tracksEl.ValueKind == JsonValueKind.String
            ? tracksEl.GetString()!
            : "replace";
        bool keepConditions = !operation.TryGetProperty("keep_conditions", out JsonElement keepEl) || keepEl.GetBoolean();

        int? rounds = null;
        if (operation.TryGetProperty("rounds", out _))
        {
            int evaluated = (int)decimal.Truncate(Number(owner, $"{path}.rounds", scope));
            if (evaluated <= 0)
            {
                return;
            }

            rounds = evaluated;
        }

        string? originalMonsterId = who.ActiveTransform is not null
            ? who.ActiveTransform.OriginalMonsterId
            : who.Creature.Monster?.QualifiedId;
        Dictionary<string, decimal> originalValues = who.ActiveTransform is not null
            ? who.ActiveTransform.OriginalValues
            : who.Character is null ? new Dictionary<string, decimal>(who.Creature.Values, StringComparer.Ordinal) : [];
        Dictionary<string, decimal?> originalTrackMaximums = who.ActiveTransform is not null
            ? who.ActiveTransform.OriginalTrackMaximums
            : who.Creature.Tracks.ToDictionary(entry => entry.Key, entry => entry.Value.Max, StringComparer.Ordinal);

        string previousDisplayName = who.DisplayName;

        // Swap monster definition and stats.
        Dictionary<string, decimal> formValues = [];
        if (monster.Json.TryGetProperty("stats", out JsonElement statsEl) && statsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty stat in statsEl.EnumerateObject())
            {
                if (stat.Value.ValueKind == JsonValueKind.Number)
                {
                    formValues[stat.Name] = stat.Value.GetDecimal();
                }
            }
        }

        who.Creature.Monster = monster;
        who.ActiveTransform = new CombatTransformRecord
        {
            TransformedMonsterId = monster.QualifiedId,
            DisplayName = monster.Name,
            OriginalMonsterId = originalMonsterId,
            OriginalValues = originalValues,
            FormValues = formValues,
            OriginalTrackMaximums = originalTrackMaximums,
            TracksMode = tracksMode,
            RemainingRounds = rounds,
            AppliedThisTurn = ReferenceEquals(who, _activeActor),
        };
        who.RefreshSheet();

        // Apply monster tracks per tracksMode ("replace" | "keep" | "scale").
        if (monster.Json.TryGetProperty("tracks", out JsonElement tracksJson) && tracksJson.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in tracksJson.EnumerateObject())
            {
                Definition track = _rules.Reference(monster, $"$.tracks.{entry.Name}");
                decimal oldCurrent = _evaluator.TrackCurrent(who.Creature, track);
                decimal oldMax = _evaluator.TrackMax(who.Creature, track);
                decimal newMax = _evaluator.Evaluate(_rules.Expression(monster, $"$.tracks.{entry.Name}"), who.Creature, null).Number;
                TrackValue trackVal = who.Creature.Track(track.Id);
                trackVal.Max = newMax;
                trackVal.Current = tracksMode switch
                {
                    "keep" => Math.Min(oldCurrent, newMax),
                    "scale" => oldMax > 0 ? Math.Clamp(Math.Round((oldCurrent / oldMax) * newMax, 0, MidpointRounding.AwayFromZero), 0, newMax) : newMax,
                    _ => newMax,
                };
            }
        }

        if (!keepConditions)
        {
            who.ActiveConditions.Clear();
        }

        who.ApplyMonsterUsesAndReactions(_rules, _combat, monster);

        Record(new TransformedFact(previousDisplayName, monster.Name, rounds, Reverted: false), before, actor, [who]);
        CheckDefeated(who);
    }

    private void RevertTransform(Combatant who, int? before = null, Combatant? source = null, bool recordFact = true)
    {
        if (who.ActiveTransform is not CombatTransformRecord active)
        {
            return;
        }

        string formName = active.DisplayName;
        who.ActiveTransform = null;

        Definition? originalMonster = active.OriginalMonsterId is string origId
            ? _rules.Find(DefinitionTypes.Monster, origId, out _)
            : null;
        who.Creature.Monster = originalMonster;

        Combatant.SetValues(who.Creature.Values, active.OriginalValues);
        who.RefreshSheet();

        foreach ((string trackId, decimal? origMax) in active.OriginalTrackMaximums)
        {
            TrackValue trackVal = who.Creature.Track(trackId);
            decimal? currentBefore = trackVal.Current;
            decimal? maxBefore = trackVal.Max;
            trackVal.Max = origMax;
            if (currentBefore is decimal cur && origMax is decimal restoredMax)
            {
                if (active.TracksMode == "scale" && maxBefore is decimal prevMax && prevMax > 0)
                {
                    trackVal.Current = Math.Clamp(Math.Round((cur / prevMax) * restoredMax, 0, MidpointRounding.AwayFromZero), 0, restoredMax);
                }
                else if (cur > restoredMax)
                {
                    trackVal.Current = restoredMax;
                }
            }
        }

        if (originalMonster is not null)
        {
            who.ApplyMonsterUsesAndReactions(_rules, _combat, originalMonster);
        }
        else
        {
            who.RefreshUsesAndReactions(_rules, _combat);
        }

        if (recordFact)
        {
            Record(new TransformedFact(who.DisplayName, formName, null, Reverted: true), before, source ?? who, [who]);
        }
    }

    private void TickTransformAtTurnEnd(Combatant who)
    {
        if (who.ActiveTransform is not { RemainingRounds: int left } active)
        {
            if (who.ActiveTransform is not null)
            {
                who.ActiveTransform.AppliedThisTurn = false;
            }

            return;
        }

        if (active.AppliedThisTurn)
        {
            active.AppliedThisTurn = false;
            return;
        }

        left--;
        if (left > 0)
        {
            active.RemainingRounds = left;
            return;
        }

        RevertTransform(who);
    }

    private void RestoreTransformForCombatant(Combatant member, CombatTransformState saved)
    {
        Definition? monster = _rules.Find(DefinitionTypes.Monster, saved.TransformedMonsterId, out _);
        if (monster is null)
        {
            return;
        }

        member.Creature.Monster = monster;
        member.ActiveTransform = new CombatTransformRecord
        {
            TransformedMonsterId = saved.TransformedMonsterId,
            DisplayName = saved.DisplayName,
            OriginalMonsterId = saved.OriginalMonsterId,
            OriginalValues = new Dictionary<string, decimal>(saved.OriginalValues, StringComparer.Ordinal),
            FormValues = new Dictionary<string, decimal>(saved.FormValues, StringComparer.Ordinal),
            OriginalTrackMaximums = new Dictionary<string, decimal?>(saved.OriginalTrackMaximums, StringComparer.Ordinal),
            TracksMode = saved.TracksMode,
            RemainingRounds = saved.RemainingRounds,
            AppliedThisTurn = saved.AppliedThisTurn,
        };
        member.RefreshSheet();
        member.ApplyMonsterUsesAndReactions(_rules, _combat, monster);
    }

    private void ApplyTimeStop(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, int before)
    {
        bool clear = operation.TryGetProperty("clear", out JsonElement clearEl) && clearEl.GetBoolean();
        if (clear)
        {
            if (_timeStop is not null)
            {
                _timeStop = null;
                Record(new TimeStopFact(actor.DisplayName, null, null, Active: false), before, actor);
            }

            return;
        }

        int rounds = operation.TryGetProperty("rounds", out _)
            ? (int)decimal.Truncate(Number(owner, $"{path}.rounds", scope))
            : 1;
        if (rounds < 1)
        {
            return;
        }

        string affects = operation.TryGetProperty("affects", out JsonElement affectsEl) && affectsEl.ValueKind == JsonValueKind.String
            ? affectsEl.GetString()!
            : "others";

        _timeStop = new CombatTimeStopState(
            actor.Id,
            actor.Side,
            rounds,
            affects,
            AppliedThisTurn: ReferenceEquals(actor, _activeActor));
        Record(new TimeStopFact(actor.DisplayName, rounds, affects, Active: true), before, actor);
    }

    private bool IsFrozenByTimeStop(Combatant actor)
    {
        if (_timeStop is null)
        {
            return false;
        }

        return _timeStop.Affects switch
        {
            "enemies" => actor.Side != _timeStop.ActorSide,
            _ => !string.Equals(actor.Id, _timeStop.ActorId, StringComparison.Ordinal),
        };
    }

    private void TickTimeStopAtTurnEnd(Combatant actor)
    {
        if (_timeStop is null || !string.Equals(actor.Id, _timeStop.ActorId, StringComparison.Ordinal))
        {
            return;
        }

        if (_timeStop.AppliedThisTurn)
        {
            _timeStop = _timeStop with { AppliedThisTurn = false };
            return;
        }

        int left = _timeStop.RemainingRounds - 1;
        if (left > 0)
        {
            _timeStop = _timeStop with { RemainingRounds = left };
            return;
        }

        _timeStop = null;
        Record(new TimeStopFact(actor.DisplayName, null, null, Active: false), subject: actor);
    }

    private void ClearTimeStopIfCasterDefeated()
    {
        if (_timeStop is null)
        {
            return;
        }

        Combatant? caster = Find(_timeStop.ActorId);
        if (caster is null || caster.Defeated)
        {
            _timeStop = null;
            Record(new TimeStopFact(caster?.DisplayName, null, null, Active: false));
        }
    }

    private void ApplyKeyedStateOperation(
        string op,
        Definition owner,
        JsonElement operation,
        string path,
        Scope scope,
        Combatant actor,
        Combatant who)
    {
        string? scopeText = operation.TryGetProperty("scope", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String
            ? scEl.GetString()
            : null;
        string? currentCharId = actor.Character?.Id;

        if (_hookContext is not null)
        {
            List<RustyTales.Kernel.Facts.PlayFact> hookFacts = [];
            RustyTales.Core.Domains.CampaignContext campaign = RustyTales.Core.Domains.CampaignContext.Of(_hookContext(hookFacts));
            switch (op)
            {
                case "map_set":
                {
                    string mapName = operation.GetProperty("map").GetString()!;
                    string key = RustyTales.Core.Domains.KeyedState.NormalizeKey(Evaluate(owner, $"{path}.key", scope));
                    decimal val = Number(owner, $"{path}.value", scope);
                    RustyTales.Core.Domains.KeyedState.SetMapValue(_rules, campaign.Campaign, scopeText, mapName, key, val, currentCharId);
                    break;
                }
                case "map_add":
                {
                    string mapName = operation.GetProperty("map").GetString()!;
                    string key = RustyTales.Core.Domains.KeyedState.NormalizeKey(Evaluate(owner, $"{path}.key", scope));
                    decimal amt = Number(owner, $"{path}.amount", scope);
                    RustyTales.Core.Domains.KeyedState.AddMapValue(_rules, campaign.Campaign, scopeText, mapName, key, amt, currentCharId);
                    break;
                }
                case "map_remove":
                {
                    string mapName = operation.GetProperty("map").GetString()!;
                    string key = RustyTales.Core.Domains.KeyedState.NormalizeKey(Evaluate(owner, $"{path}.key", scope));
                    RustyTales.Core.Domains.KeyedState.RemoveMapKey(_rules, campaign.Campaign, scopeText, mapName, key, currentCharId);
                    break;
                }
                case "bit_set":
                {
                    string bitsetName = operation.GetProperty("bitset").GetString()!;
                    int idx = (int)decimal.Truncate(Number(owner, $"{path}.index", scope));
                    bool val = !operation.TryGetProperty("value", out _)
                        || Evaluate(owner, $"{path}.value", scope).Boolean;
                    if (idx >= 0)
                    {
                        RustyTales.Core.Domains.KeyedState.SetBit(_rules, campaign.Campaign, scopeText, bitsetName, idx, val, currentCharId);
                    }

                    break;
                }
                case "bit_toggle":
                {
                    string bitsetName = operation.GetProperty("bitset").GetString()!;
                    int idx = (int)decimal.Truncate(Number(owner, $"{path}.index", scope));
                    if (idx >= 0)
                    {
                        RustyTales.Core.Domains.KeyedState.ToggleBit(_rules, campaign.Campaign, scopeText, bitsetName, idx, currentCharId);
                    }

                    break;
                }
            }

            return;
        }

        // Standalone non-campaign combat: support character-scoped state on backed Characters without crashing.
        Characters.Character? backed = actor.Character;
        if (backed is null || (scopeText is not null && !scopeText.Equals("character", StringComparison.OrdinalIgnoreCase) && !scopeText.Equals("auto", StringComparison.OrdinalIgnoreCase) && scopeText.Length > 0))
        {
            return;
        }

        switch (op)
        {
            case "map_set":
            {
                string mapName = operation.GetProperty("map").GetString()!;
                string key = RustyTales.Core.Domains.KeyedState.NormalizeKey(Evaluate(owner, $"{path}.key", scope));
                decimal val = Number(owner, $"{path}.value", scope);
                if (!backed.Maps.TryGetValue(mapName, out SortedDictionary<string, decimal>? map))
                {
                    map = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
                    backed.Maps[mapName] = map;
                }

                map[key] = val;
                break;
            }
            case "map_add":
            {
                string mapName = operation.GetProperty("map").GetString()!;
                string key = RustyTales.Core.Domains.KeyedState.NormalizeKey(Evaluate(owner, $"{path}.key", scope));
                decimal amt = Number(owner, $"{path}.amount", scope);
                if (!backed.Maps.TryGetValue(mapName, out SortedDictionary<string, decimal>? map))
                {
                    map = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
                    backed.Maps[mapName] = map;
                }

                map[key] = map.TryGetValue(key, out decimal cur) ? cur + amt : amt;
                break;
            }
            case "map_remove":
            {
                string mapName = operation.GetProperty("map").GetString()!;
                string key = RustyTales.Core.Domains.KeyedState.NormalizeKey(Evaluate(owner, $"{path}.key", scope));
                if (backed.Maps.TryGetValue(mapName, out SortedDictionary<string, decimal>? map))
                {
                    map.Remove(key);
                    if (map.Count == 0)
                    {
                        backed.Maps.Remove(mapName);
                    }
                }

                break;
            }
            case "bit_set":
            {
                string bitsetName = operation.GetProperty("bitset").GetString()!;
                int idx = (int)decimal.Truncate(Number(owner, $"{path}.index", scope));
                bool val = !operation.TryGetProperty("value", out _)
                    || Evaluate(owner, $"{path}.value", scope).Boolean;
                if (idx >= 0)
                {
                    if (val)
                    {
                        if (!backed.Bitsets.TryGetValue(bitsetName, out SortedSet<int>? bits))
                        {
                            bits = [];
                            backed.Bitsets[bitsetName] = bits;
                        }

                        bits.Add(idx);
                    }
                    else if (backed.Bitsets.TryGetValue(bitsetName, out SortedSet<int>? bits))
                    {
                        bits.Remove(idx);
                        if (bits.Count == 0)
                        {
                            backed.Bitsets.Remove(bitsetName);
                        }
                    }
                }

                break;
            }
            case "bit_toggle":
            {
                string bitsetName = operation.GetProperty("bitset").GetString()!;
                int idx = (int)decimal.Truncate(Number(owner, $"{path}.index", scope));
                if (idx >= 0)
                {
                    if (!backed.Bitsets.TryGetValue(bitsetName, out SortedSet<int>? bits))
                    {
                        bits = [];
                        backed.Bitsets[bitsetName] = bits;
                    }

                    if (!bits.Add(idx))
                    {
                        bits.Remove(idx);
                        if (bits.Count == 0)
                        {
                            backed.Bitsets.Remove(bitsetName);
                        }
                    }
                }

                break;
            }
        }
    }

    private void ApplySetCombatLighting(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, int before)
    {
        bool clear = operation.TryGetProperty("clear", out JsonElement clearEl) && clearEl.GetBoolean();
        if (clear)
        {
            if (_combatLighting is CombatLightingState prev)
            {
                _combatLighting = null;
                Record(new CombatLightingFact(prev.Name, Active: false, null), before, actor);
            }

            return;
        }

        string? name = operation.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
            ? nameEl.GetString()
            : null;
        decimal? ambient = operation.TryGetProperty("ambient", out _)
            ? Math.Clamp(Number(owner, $"{path}.ambient", scope), 0m, 1m)
            : null;
        string? tint = operation.TryGetProperty("tint", out JsonElement tintEl) && tintEl.ValueKind == JsonValueKind.String
            ? tintEl.GetString()
            : null;
        bool darkness = operation.TryGetProperty("darkness", out JsonElement darkEl) && darkEl.GetBoolean();
        int? lightRadius = operation.TryGetProperty("light_radius", out _)
            ? Math.Max(0, (int)decimal.Truncate(Number(owner, $"{path}.light_radius", scope)))
            : null;
        decimal? sun = operation.TryGetProperty("sun", out _)
            ? Math.Max(0m, Number(owner, $"{path}.sun", scope))
            : null;
        int? rounds = null;
        if (operation.TryGetProperty("rounds", out _))
        {
            int evaluated = (int)decimal.Truncate(Number(owner, $"{path}.rounds", scope));
            if (evaluated < 1)
            {
                return;
            }

            rounds = evaluated;
        }

        _combatLighting = new CombatLightingState(name, ambient, tint, darkness, lightRadius, sun, rounds, _round);
        Record(new CombatLightingFact(name, Active: true, rounds), before, actor);
    }

    private void TickCombatLightingAtRoundEnd()
    {
        if (_combatLighting is not { RemainingRounds: int left } lighting)
        {
            return;
        }

        if (lighting.AppliedRound >= _round)
        {
            return;
        }

        left--;
        if (left > 0)
        {
            _combatLighting = lighting with { RemainingRounds = left };
            return;
        }

        _combatLighting = null;
        Record(new CombatLightingFact(lighting.Name, Active: false, null));
    }

    internal void RevertPartyTemporaryEffectsOnCombatEnd()
    {
        foreach (Combatant member in _sides[0].Members)
        {
            if (member.ActiveTransform is not null)
            {
                RevertTransform(member, recordFact: false);
            }

            if (member.OriginalSide >= 0 && member.Side != member.OriginalSide)
            {
                member.Side = member.OriginalSide;
                member.SideOverrideRounds = null;
                member.SideOverrideAppliedThisTurn = false;
                if (member.OriginalController is CombatControlMode restored)
                {
                    member.Controller = restored;
                    member.OriginalController = null;
                }
            }
        }
    }
}
