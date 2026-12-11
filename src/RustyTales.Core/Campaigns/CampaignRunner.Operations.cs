using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>The scene operations (<see cref="SceneOperations"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private SceneOperations? _operations;

    /// <summary>Runs operations on a member or creature, and the scope their expressions read.</summary>
    internal SceneOperations Operations => _operations ??= new(this);

    // The kernel-track files (Tactics.cs, OnMapCombat.cs; 11560) reach the operations through these.
    private Scope SceneScope(Creature? creature = null, Creature? target = null, Definition? area = null) => Operations.Scope(creature, target, area);

    private void ApplySceneOperations(Definition owner, string operationsPath, JsonElement operations, Character character, int member, DiceRoller dice, List<PlayFact> facts, decimal? durationDays, HeldItem? item = null)
    {
        Operations.Apply(owner, operationsPath, operations, character, member, dice, facts, durationDays, item: item);
    }

    private void ApplyCreatureOperations(Definition owner, string operationsPath, JsonElement operations, Creature creature, DiceRoller dice, List<PlayFact> facts)
    {
        Operations.ApplyToCreature(owner, operationsPath, operations, creature, dice, facts);
    }

    private static void SyncCharacter(Character character, Creature creature) => SceneOperations.Sync(character, creature);
}
