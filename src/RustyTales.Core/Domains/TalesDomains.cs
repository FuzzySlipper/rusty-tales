using RustyTales.Core.Definitions;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Domains;

/// <summary>
/// The domains every Tales build registers, in order. Baked native module
/// domains are appended after these by the build's generated list; nothing
/// is discovered at run time.
/// </summary>
public static class TalesDomains
{
    /// <summary>The ID of the built-in spatial world, which a baked non-grid world replaces.</summary>
    public const string DefaultWorld = GridWorldDomain.WorldId;

    /// <summary>The built-in domains: what <c>tales</c> and the Game register.</summary>
    public static IReadOnlyList<ITalesDomain> BuiltIn { get; } =
    [
        new GenerationDomain(),
        new VaultDomain(),
        new ModifiersDomain(),
        new ActorsDomain(),
        new WorldInteractionDomain(),
        new AutomapDomain(),
        new FeaturesDomain(),
        new EventsDomain(),
        new ClockDomain(),
        new VariablesDomain(),
        new ChoicesDomain(),
        new Systemic.SystemicDomain(),
        new InteractionDomain(),
        new ScenesDomain(),
        new ShopDomain(),
        new TempleDomain(),
        new TrainingDomain(),
        new TavernDomain(),
        new TravelServiceDomain(),
        new CraftingDomain(),
        new RestDomain(),
        new PartyDomain(),
        new SkillsDomain(),
        new PackDomain(),
        new EquipmentDomain(),
        new HotbarDomain(),
        new LootDomain(),
        new SpellsDomain(),
        new CombatDomain(),
        new VoxelDomain(),
        new VoxelKitDomain(),
        new Flows.FlowsDomain(),
        new TerrainDomain(),
        new MeshKitDomain(),
        new Tactics.TacticsDomain(),

        // After tactics, whose plain movement verbs take the words in a tactical area.
        // PlaceMeshDomain registers before ContinuousWorldDomain so sliding doors advance
        // and update moving collision before continuous character steps run.
        new PlaceMeshDomain(),
        new ContinuousWorldDomain(),
        new GridWorldDomain(),
        new WorldCameraDomain(),
        new ScriptsDomain(),

        // After scripts, whose timers run before the groups due at the same moment.
        new SimulationsDomain(),
        new PanelsDomain(),
        new RpgScriptsDomain(),
    ];

    /// <summary>The registry of <see cref="BuiltIn"/>.</summary>
    public static DomainRegistry Default { get; } = Build([]);

    /// <summary>The built-in domains followed by <paramref name="added"/>, for a build or test that bakes more.</summary>
    /// <exception cref="InvalidOperationException">Two domains claim one name, or a domain declares a renderer kind Tales draws itself.</exception>
    public static DomainRegistry Build(IEnumerable<ITalesDomain> added)
    {
        DomainRegistry registry = DomainRegistry.Build([.. BuiltIn, .. added], DefaultWorld);
        foreach (RendererKind kind in registry.RendererKinds)
        {
            if (RendererKinds.BuiltIn.Any(builtIn => builtIn.Subject == kind.Subject && builtIn.Name == kind.Name))
            {
                throw new InvalidOperationException($"The {kind.Subject.ToString().ToLowerInvariant()} renderer kind '{kind.Name}' is built in; a domain names its own kinds.");
            }
        }

        return registry;
    }
}
