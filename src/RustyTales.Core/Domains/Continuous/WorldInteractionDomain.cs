using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Built-in 3D world-space reticle interaction domain for continuous areas:
/// elevation-tolerant forward cone + <c>CastSegment</c> LOS + configurable reach
/// over clickable world surfaces/fixtures, 3D doors, locked/trapped containers/chests,
/// perception-gated secrets, corpses, and 3D characters, with full CLI equivalents
/// (<c>targets</c>, <c>focus</c>, <c>use</c>, <c>open</c>, <c>pick</c>, <c>disarm</c>,
/// <c>talk</c>, <c>search</c>).
/// </summary>
public sealed class WorldInteractionDomain : ITalesDomain
{
    public static WorldInteractionSection Section { get; } = new();

    public static IReadOnlyList<string> Kinds { get; } =
    [
        "fixture", "surface", "door", "chest", "container", "secret",
        "character", "shrine", "lever", "well", "fountain", "sign", "pickup",
    ];

    public static ObjectKind ReticleFieldKind { get; } = new(
    [
        new("reach", new NumberKind(), false, "Default 3D interaction reach in world units (> 0; default 3.5)."),
        new("cone_angle", new NumberKind(), false, "Horizontal reticle half-cone angle in degrees (default 40)."),
        new("elevation_tolerance", new NumberKind(), false, "Vertical pitch elevation tolerance in degrees (default 50)."),
        new("scan_radius", new NumberKind(), false, "Maximum distance in world units for contextual targets readout (default 12)."),
    ]);

    private static readonly ObjectKind TrapFieldKind = new(
    [
        new("disarm_check", new ReferenceKind("check"), false, "Ruleset check rolled by `disarm <id>` to disarm this trap."),
        new("text", new TextKind(), false, "Narration emitted when the trap springs."),
        new("event", new ReferenceKind("event"), false, "Optional event run when the trap springs."),
        new("operations", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area, ["damage", "heal", "kill", "revive", "set_attitude", "apply_condition", "remove_condition", "alter_stat", "check", "if"])), false, "Optional inline operations applied when the trap springs."),
        new("member", new EnumKind(["leader", "party", "random"]), false, "Which living party member(s) take inline trap operations: \"leader\" (default), \"party\", or \"random\"."),
    ]);

    private static readonly ObjectKind PerceptionFieldKind = new(
    [
        new("check", new ReferenceKind("check"), false, "Ruleset perception/search check rolled on `search` to discover this secret."),
        new("min_stat", new TextKind(), false, "Optional attribute, skill, or derived stat ID tested passively against threshold."),
        new("threshold", new NumberKind(), false, "Minimum min_stat value required for passive discovery."),
        new("auto_range", new NumberKind(), false, "Optional passive discovery radius in world units checked automatically on movement/arrival."),
        new("search_range", new NumberKind(), false, "Optional maximum discovery range in world units for active `search`."),
        new("discover_text", new TextKind(), false, "Optional narration emitted when discovered."),
        new("on_discover", new ReferenceKind("event"), false, "Optional event run when discovered."),
    ]);

    public static ListKind AreaInteractablesFieldKind { get; } = new(new ObjectKind(
    [
        new("id", new TextKind(), true, "Unique local interactable ID within this area."),
        new("name", new TextKind(), true, "Player-facing name."),
        new("aliases", new ListKind(new TextKind()), false, "Optional noun aliases matched by 3D target commands (for example `inspect`, `focus`, `use`, `open`)."),
        DefinitionTypes.Shared.Tags,
        new("conditions", new ListKind(new ReferenceKind("condition")), false, "Optional initial active conditions on this 3D interactable."),
        new("kind", new EnumKind(Kinds), false, "Interactable kind: fixture (default), surface, door, chest, container, secret, character, shrine, lever, well, fountain, or sign."),
        new("pos", new ListKind(new NumberKind(), 3), true, "3D world center [x, y, z] in Tales coordinates (X east, Y south, Z up)."),
        new("radius", new NumberKind(), false, "Surface/cluster half-extent radius in world units (> 0; default 0.5)."),
        new("reach", new NumberKind(), false, "Optional reach override in world units (> 0; defaults to continuous.reticle.reach)."),
        new("sight", new BooleanKind(), false, "Whether CastSegment LOS is required (default true)."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional boolean guard (self is the active party leader); active or auto-collectible only while true."),
        new("auto_collect", new BooleanKind(), false, "If true, automatically collects on proximity overlap within collect_radius whenever when holds (for example medikits, armor bonuses, ammo, or weapon pickups)."),
        new("collect_radius", new NumberKind(), false, "Proximity radius in world units for auto_collect pickups (default 1.2)."),
        new("prompt", new BooleanKind(), false, "Whether reticle focus and [E] interaction prompts target this interactable (defaults to false for auto_collect: true pickups, true otherwise)."),
        new("sprite", new ReferenceKind("asset", "picture"), false, "Optional 2D image or sprite-sheet asset rendered as an upright 3D billboard at pos while this interactable is active (automatically hidden once collected/opened)."),
        new("mesh", new ReferenceKind("asset", "mesh"), false, "Optional static 3D binary glTF (.glb) mesh asset rendered at pos while this interactable is active (hidden once collected/opened), respecting scale, yaw, spin_speed, and bob."),
        new("model", new ReferenceKind("asset", "figure"), false, "Optional animated 3D model asset (media: \"model\" with a figure block, such as rigged_glb) rendered at pos while this interactable is active (plays looping \"idle\" when available), respecting scale, height, yaw, spin_speed, and bob."),
        new("cube_object", new ReferenceKind("asset", "cube_object"), false, "Optional small-cube 3D voxel object (.cubeobject) rendered at pos while this interactable is active (hidden once collected/opened), respecting scale, yaw, spin_speed, bob, and optional materials remap."),
        new("surfaces", new ReferenceKind("surface_set"), false, "With cube_object: optional surface_set supplying materials when the area is not a voxels area or uses another surface set."),
        new("materials", new MapKind(new TextKind(), new TextKind()), false, "With cube_object: optional remap from the .cubeobject's surface names to surface names in the area's (or interactable's) surface_set."),
        new("height", new NumberKind(), false, "Optional world height in metres/cells for a sprite billboard or 3D model (> 0; defaults to the asset's authored height when present, else 0.75 for sprites)."),
        new("scale", new NumberKind(), false, "Optional uniform scale multiplier applied to the sprite, mesh, or model visual (> 0; defaults to 1.0)."),
        new("yaw", new NumberKind(), false, "Optional base clockwise yaw in degrees around up for 3D mesh/model interactables (default 0; wall-mounted generator interactables default to facing outward from the wall)."),
        new("spin_speed", new NumberKind(), false, "Optional continuous rotation speed in degrees per second for 3D mesh/model interactables (default 0)."),
        new("bob", new NumberKind(), false, "Optional vertical sinusoidal bob amplitude in world units for 3D interactables (>= 0; default 0)."),
        new("operations", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area, ["damage", "heal", "kill", "revive", "set_attitude", "apply_condition", "remove_condition", "alter_stat", "check", "if"])), false, "Optional inline operations run when collected or activated."),
        new("member", new EnumKind(["leader", "party", "random"]), false, "Which active party member(s) receive inline operations: \"leader\" (default), \"party\", or \"random\"."),
        new("once", new BooleanKind(), false, "If true, can only be used once per campaign."),
        new("label", new TextKind(), false, "Optional short reticle action label (for example \"Drink from Well\" or \"Open Chest\")."),
        new("description", new TextKind(), false, "Optional descriptive narration."),
        new("door", new TextKind(), false, "Optional place_mesh.doors ID driven when opened or used."),
        new("switch", new TextKind(), false, "Optional place_mesh.switches ID toggled when used."),
        new("locked", new BooleanKind(), false, "Whether this 3D door or container starts locked (default false)."),
        new("key", new ReferenceKind("item"), false, "Optional item that unlocks this door or container."),
        new("consume_key", new BooleanKind(), false, "If true, consumes one copy of key when unlocking."),
        new("lock_check", new ReferenceKind("check"), false, "Optional ruleset check rolled by `pick <id>` to unlock."),
        new("trap", TrapFieldKind, false, "Optional armed trap triggered on open/use unless disarmed via `disarm <id>`."),
        new("loot_table", new ReferenceKind("loot-table"), false, "Optional loot-table rolled into the party when opened."),
        new("currency", new ReferenceKind("currency"), false, "Optional currency granted when opened."),
        new("amount", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Currency amount expression granted when opened."),
        new("items", new ListKind(new ReferenceKind("item")), false, "Optional static item list granted when opened."),
        new("perception", PerceptionFieldKind, false, "Optional perception gate: hidden until discovered by passive perception or `search`."),
        new("text", new TextKind(), false, "Optional narration emitted when activated."),
        new("set", new MapKind(new ReferenceKind("variable"), new ExpressionKind(null, Roots.Campaign | Roots.Area)), false, "Optional campaign or area variables set when activated."),
        new("event", new ReferenceKind("event"), false, "Optional event run when activated or talked to."),
        new("scene", new ReferenceKind("event"), false, "Optional lowered scene run when activated or talked to."),
        new("automap_landmark", new BooleanKind(), false, "Whether this interactable appears as a landmark on the continuous automap once explored (default true for non-secrets)."),
        new("wall_mount", VoxelDomain.WallMountFieldKind, false, "Optional wall-support metadata ({ at, wall_cell, face }) recorded for wall-mounted props/switches so removing the backing wall raises voxel.support_lost."),
        new("material", new TextKind(), false, "Optional primary physical material name or tag (for example \"water\", \"wood\", \"glass\", \"iron\") exposed to systemic interactions and Osiris."),
        new("sealed", new BooleanKind(), false, "Optional physical exposure flag: true when contents are sealed off from external ignition/pouring until opened or broken."),
        new("contents", new ListKind(new TextKind()), false, "Optional contained substance or item identifiers (exposed to systemic interactions when not sealed)."),
        new("world_exceptions", new ListKind(new TextKind()), false, "Optional module/fantasy physics exception tags (for example \"volatile_spirit\") that override everyday material expectations."),
    ]));

    public string Id => "world_interaction";

    public string Description => "3D world-space reticle targeting and interaction over surfaces, fixtures, 3D doors, locked/trapped chests, perception secrets, corpses, and characters.";

    public static WorldInteractionState StateOf(DomainState state) => state.Get(Section);

    public static WorldInteractionState? Find(DomainState state) => state.Find(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.TargetProvider(new WorldInteractionTargetProvider());
        domain.SetCheck("area.interactables", CheckInteractables);

        domain.Command(new WorldTargetsCommand());
        domain.Command(new FocusCommand());
        domain.Command(new WorldUseCommand());
        domain.Command(new WorldOpenCommand());
        domain.Command(new WorldPickCommand());
        domain.Command(new WorldDisarmCommand());
        domain.Command(new WorldTalkCommand());
        domain.Command(new WorldSearchCommand());

        domain.Fact("world_targets", "3D reticle candidates around the party's pose, with focus, reach, LOS, and lock/trap state.");
        domain.Fact("world_interaction", "Outcome of interacting with a 3D world surface, fixture, door, container, or character.");
        domain.Fact("world_secret_found", "A perception-gated 3D secret discovered by passive perception or searching.");
        domain.Fact("world_trap", "An armed trap on a 3D container or fixture was disarmed or triggered.");

        domain.ProjectionSlice(new ProjectionSlice("world_interaction", Project));
    }

    private static JsonNode? Project(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (!ContinuousWorldDomain.IsActive(campaign.Campaign))
        {
            return null;
        }

        WorldInteraction.Evaluation eval = WorldInteraction.Evaluate(campaign.Runner);
        JsonObject root = new()
        {
            ["focused"] = eval.Focused is null ? null : SummaryJson(campaign.Runner, eval.Focused),
            ["context"] = eval.Context is null ? null : SummaryJson(campaign.Runner, eval.Context),
            ["reason"] = eval.ContextReason,
            ["candidates"] = new JsonArray(eval.Candidates.Select(c => (JsonNode)SummaryJson(campaign.Runner, c)).ToArray()),
        };
        if (Flows.FlowsDomain.In(campaign.Runner, campaign.Runner.State.Area) is IAreaFlows areaFlows)
        {
            FlowSummary flowSum = areaFlows.Summary();
            root["flows_summary"] = new JsonObject
            {
                ["burning_voxels"] = flowSum.BurningVoxels,
                ["burning_kw"] = Math.Round(flowSum.BurningKilowatts, 2),
                ["smoke_grams"] = Math.Round(flowSum.SmokeGrams, 2),
                ["water_m3"] = Math.Round(flowSum.WaterCubicMetres, 3),
                ["water_moving_cells"] = flowSum.WaterMovingCells,
            };
        }

        return root;
    }

    private static JsonObject SummaryJson(CampaignRunner runner, WorldTargetSummary s)
    {
        JsonObject obj = new()
        {
            ["id"] = s.Id,
            ["name"] = s.Name,
            ["kind"] = s.Kind,
            ["pos"] = new JsonArray(s.X, s.Y, s.Z),
            ["distance"] = Math.Round(s.Distance, 3),
            ["reach"] = s.Reach,
            ["yaw_delta"] = Math.Round(s.YawDelta, 2),
            ["pitch_delta"] = Math.Round(s.PitchDelta, 2),
            ["in_cone"] = s.InCone,
            ["in_reach"] = s.InReach,
            ["in_sight"] = s.InSight,
            ["acquirable"] = s.Acquirable,
            ["focused"] = s.Focused,
            ["locked"] = s.Locked,
            ["trapped"] = s.Trapped,
            ["opened"] = s.Opened,
            ["label"] = s.Label,
        };
        if (!string.IsNullOrWhiteSpace(s.Place))
        {
            obj["place"] = s.Place;
            if (Systemic.StimulusEngine.Resolve(runner, s.Place, allowDice: false) is Systemic.ResolvedEntity ent)
            {
                if (ent.Tags.Count > 0)
                {
                    obj["tags"] = new JsonArray(ent.Tags.OrderBy(t => t, StringComparer.Ordinal).Select(t => (JsonNode)t).ToArray());
                }

                if (ent.Conditions.Count > 0)
                {
                    JsonArray condArr = new();
                    foreach (Conditions.ActiveCondition c in ent.Conditions.Entries)
                    {
                        condArr.Add(c.Condition.QualifiedId);
                    }

                    obj["conditions"] = condArr;
                }

                if (ent.ObjectState is { Values.Count: > 0 } os)
                {
                    JsonObject stObj = new();
                    foreach ((string k, string v) in os.Values.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        stObj[k] = v;
                    }

                    obj["state"] = stObj;
                }

                if (Systemic.OsirisSystemicBridge.ReadMaterial(ent) is string mat)
                {
                    obj["material"] = mat;
                }

                if (Systemic.OsirisSystemicBridge.ReadSealed(ent) is bool sealedFlag)
                {
                    obj["sealed"] = sealedFlag;
                }
            }
        }

        return obj;
    }

    private static void CheckInteractables(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition area in rules.OfType(DefinitionTypes.Area))
        {
            if (area.Json.TryGetProperty("continuous", out JsonElement contEl)
                && contEl.TryGetProperty("reticle", out JsonElement retEl))
            {
                foreach (string f in new[] { "reach", "cone_angle", "elevation_tolerance", "scan_radius" })
                {
                    if (retEl.TryGetProperty(f, out JsonElement val) && val.GetDouble() <= 0)
                    {
                        (string mod, string file, string path) = area.DiagnosticLocation($"$.continuous.reticle.{f}");
                        report(new ModuleDiagnostic("area.interactables", $"continuous.reticle.{f} must be > 0.", mod, file, path));
                    }
                }
            }

            if (!area.Json.TryGetProperty("interactables", out JsonElement listEl))
            {
                continue;
            }

            HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> pmDoors = [];
            HashSet<string> pmSwitches = [];
            if (area.Json.TryGetProperty("place_mesh", out JsonElement pmEl))
            {
                if (pmEl.TryGetProperty("doors", out JsonElement dEl))
                {
                    foreach (JsonElement d in dEl.EnumerateArray())
                    {
                        pmDoors.Add(d.GetProperty("id").GetString()!);
                    }
                }

                if (pmEl.TryGetProperty("switches", out JsonElement swEl))
                {
                    foreach (JsonElement s in swEl.EnumerateArray())
                    {
                        pmSwitches.Add(s.GetProperty("id").GetString()!);
                    }
                }
            }

            int idx = 0;
            foreach (JsonElement item in listEl.EnumerateArray())
            {
                string itemPath = $"$.interactables[{idx}]";
                idx++;

                void Error(string subPath, string message)
                {
                    (string mod, string file, string full) = area.DiagnosticLocation(subPath);
                    report(new ModuleDiagnostic("area.interactables", message, mod, file, full));
                }

                string id = item.GetProperty("id").GetString()!.Trim();
                if (id.Length == 0)
                {
                    Error($"{itemPath}.id", "Interactable id must not be blank.");
                }
                else if (!ids.Add(id))
                {
                    Error($"{itemPath}.id", $"Duplicate interactable id '{id}' in area '{area.Id}'.");
                }

                if (item.TryGetProperty("radius", out JsonElement rEl) && rEl.GetDouble() <= 0)
                {
                    Error($"{itemPath}.radius", "Interactable radius must be > 0.");
                }

                if (item.TryGetProperty("reach", out JsonElement reachEl) && reachEl.GetDouble() <= 0)
                {
                    Error($"{itemPath}.reach", "Interactable reach must be > 0.");
                }

                if (item.TryGetProperty("height", out JsonElement heightEl) && heightEl.GetDouble() <= 0)
                {
                    Error($"{itemPath}.height", "Interactable height must be > 0.");
                }

                if (item.TryGetProperty("scale", out JsonElement scaleEl) && scaleEl.GetDouble() <= 0)
                {
                    Error($"{itemPath}.scale", "Interactable scale must be > 0.");
                }

                if (item.TryGetProperty("bob", out JsonElement bobEl) && bobEl.GetDouble() < 0)
                {
                    Error($"{itemPath}.bob", "Interactable bob must be >= 0.");
                }

                bool hasSprite = item.TryGetProperty("sprite", out _);
                bool hasMesh = item.TryGetProperty("mesh", out _);
                bool hasModel = item.TryGetProperty("model", out _);
                bool hasCubeObject = item.TryGetProperty("cube_object", out _);
                int visualKinds = (hasSprite ? 1 : 0) + (hasMesh ? 1 : 0) + (hasModel ? 1 : 0) + (hasCubeObject ? 1 : 0);
                if (visualKinds > 1)
                {
                    Error(itemPath, $"Interactable '{id}' may declare at most one of sprite, mesh, model, or cube_object.");
                }

                if (!hasCubeObject)
                {
                    if (item.TryGetProperty("surfaces", out _))
                    {
                        Error($"{itemPath}.surfaces", $"Interactable '{id}' may only declare \"surfaces\" with \"cube_object\".");
                    }

                    if (item.TryGetProperty("materials", out _))
                    {
                        Error($"{itemPath}.materials", $"Interactable '{id}' may only declare \"materials\" with \"cube_object\".");
                    }
                }
                else if (item.TryGetProperty("materials", out JsonElement matsEl))
                {
                    Definition? surfaceSet = rules.TryReference(area, $"{itemPath}.surfaces")
                        ?? (area.Json.TryGetProperty("voxels", out _) ? VoxelAreaResolver.SurfaceSetOf(rules, area) : null);
                    if (surfaceSet is not null && surfaceSet.Json.TryGetProperty("surfaces", out JsonElement surfMap))
                    {
                        foreach (JsonProperty mat in matsEl.EnumerateObject())
                        {
                            string target = mat.Value.GetString()!;
                            if (!surfMap.TryGetProperty(target, out _))
                            {
                                Error($"{itemPath}.materials.{mat.Name}", $"'{target}' is not a surface of {surfaceSet.QualifiedId}.");
                            }
                        }
                    }
                }

                if (hasSprite)
                {
                    Definition spriteAsset = rules.Reference(area, $"{itemPath}.sprite");
                    string media = Media.MediaOf(spriteAsset);
                    if (media is not ("image" or "sheet") || Media.IsSvg(spriteAsset))
                    {
                        Error($"{itemPath}.sprite", $"Interactable '{id}' sprite '{spriteAsset.QualifiedId}' must be an 8-bit RGBA PNG image or sheet asset.");
                    }
                }

                if (hasModel)
                {
                    Definition modelAsset = rules.Reference(area, $"{itemPath}.model");
                    if (!string.Equals(Media.MediaOf(modelAsset), "model", StringComparison.Ordinal))
                    {
                        Error($"{itemPath}.model", $"Interactable '{id}' model '{modelAsset.QualifiedId}' must be a 3D model asset (media: \"model\" with a figure block).");
                    }
                }

                if (item.TryGetProperty("door", out JsonElement doorEl) && doorEl.GetString() is string doorId)
                {
                    if (pmDoors.Count > 0 && !pmDoors.Contains(doorId))
                    {
                        Error($"{itemPath}.door", $"Interactable '{id}' references unknown place_mesh door '{doorId}'.");
                    }
                }

                if (item.TryGetProperty("switch", out JsonElement switchEl) && switchEl.GetString() is string switchId)
                {
                    if (pmSwitches.Count > 0 && !pmSwitches.Contains(switchId))
                    {
                        Error($"{itemPath}.switch", $"Interactable '{id}' references unknown place_mesh switch '{switchId}'.");
                    }
                }

                if (item.TryGetProperty("currency", out _) != item.TryGetProperty("amount", out _))
                {
                    Error(itemPath, "Interactable currency and amount must be provided together.");
                }
            }
        }
    }

    private static bool IsContinuousActive(DomainContext context) =>
        ContinuousWorldDomain.IsActive(CampaignContext.Of(context).Campaign);

    private sealed class WorldTargetsCommand : Command<bool>
    {
        public override string Verb => "targets";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["targets", "targets world"];

        public override string Description => "In a continuous 3D area, lists world reticle targets (fixtures, doors, chests, secrets, corpses, characters) with distance, LOS, reach, and focus.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            if (!IsContinuousActive(context))
            {
                return false;
            }

            return words.Count == 1
                || (words.Count == 2 && words[1].ToLowerInvariant() is "world" or "interact" or "reticle");
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            WorldInteraction.Evaluation eval = WorldInteraction.Evaluate(campaign.Runner);
            context.Emit(new WorldTargetsFact(eval.Focused?.Id, eval.Context?.Id, eval.ContextReason, eval.Candidates));
        }
    }

    private sealed class FocusCommand : Command<string?>
    {
        public override string Verb => "focus";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["focus", "focus next", "focus prev", "focus <id>"];

        public override string Description => "In a continuous 3D area, inspects or cycles the active 3D reticle focus target.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string? payload)
        {
            payload = words.Count >= 2 ? string.Join(" ", words.Skip(1)) : null;
            return IsContinuousActive(context) && words.Count >= 1;
        }

        public override void Run(DomainContext context, string? payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            WorldInteraction.CycleFocus(campaign.Runner, payload, campaign.FactSink);
        }
    }

    private sealed class WorldUseCommand : Command<(string? Target, string? Item, int? Member, string? RawArgs)>
    {
        private static readonly string[] Aims = ["on", "with", "at"];

        public override string Verb => "use";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["use", "use <id>", "use <item> on <id>"];

        public override string Description => "In a continuous 3D area, uses the reticle-focused or named 3D surface, fixture, door, chest, corpse, or character.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string? Target, string? Item, int? Member, string? RawArgs) payload)
        {
            payload = default;
            if (!IsContinuousActive(context))
            {
                return false;
            }

            if (words.Count == 1)
            {
                payload = (null, null, null, null);
                return true;
            }

            int aimIdx = -1;
            for (int i = 1; i < words.Count; i++)
            {
                if (Aims.Contains(words[i], StringComparer.OrdinalIgnoreCase))
                {
                    aimIdx = i;
                    break;
                }
            }

            if (aimIdx >= 2 && aimIdx < words.Count - 1)
            {
                CampaignContext campaign = CampaignContext.Of(context);
                int? member = null;
                int itemStart = 1;
                if (aimIdx >= 3 && CampaignRunner.TryResolveMemberToken(campaign.Campaign.Party, words[1], out int m))
                {
                    member = m;
                    itemStart = 2;
                }

                string itemToken = string.Join(" ", words.Skip(itemStart).Take(aimIdx - itemStart));
                string targetToken = string.Join(" ", words.Skip(aimIdx + 1));
                string rawArgs = string.Join(" ", words.Skip(itemStart));
                payload = (targetToken, itemToken, member, rawArgs);
                return true;
            }

            // Leave `use <member> <item> [member]` to EquipmentDomain!
            if (words.Count >= 3 && CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out _))
            {
                return false;
            }

            string raw = string.Join(" ", words.Skip(1));
            payload = (raw, null, null, raw);
            return true;
        }

        public override void Run(DomainContext context, (string? Target, string? Item, int? Member, string? RawArgs) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            WorldInteraction.Execute(campaign.Runner, "use", payload.Target, payload.Item, payload.Member, campaign.Dice, campaign.FactSink, payload.RawArgs);
        }
    }

    private sealed class WorldOpenCommand : Command<string?>
    {
        public override string Verb => "open";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["open", "open <id>"];

        public override string Description => "In a continuous 3D area, opens the reticle-focused or named 3D door, chest/container, or corpse.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string? payload)
        {
            payload = words.Count >= 2 ? string.Join(" ", words.Skip(1)) : null;
            return IsContinuousActive(context) && words.Count >= 1;
        }

        public override void Run(DomainContext context, string? payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            WorldInteraction.Execute(campaign.Runner, "open", payload, null, null, campaign.Dice, campaign.FactSink);
        }
    }

    private sealed class WorldPickCommand : Command<(int? Member, string? Target)>
    {
        public override string Verb => "pick";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["pick", "pick <id>", "pick <member> <id>"];

        public override string Description => "In a continuous 3D area, attempts to pick the lock on a focused or named 3D door or container.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int? Member, string? Target) payload)
        {
            payload = default;
            if (!IsContinuousActive(context))
            {
                return false;
            }

            if (words.Count == 1)
            {
                payload = (null, null);
                return true;
            }

            if (words.Count >= 3 && CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out int m))
            {
                payload = (m, string.Join(" ", words.Skip(2)));
                return true;
            }

            payload = (null, string.Join(" ", words.Skip(1)));
            return true;
        }

        public override void Run(DomainContext context, (int? Member, string? Target) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            WorldInteraction.Execute(campaign.Runner, "pick", payload.Target, null, payload.Member, campaign.Dice, campaign.FactSink);
        }
    }

    private sealed class WorldDisarmCommand : Command<(int? Member, string? Target)>
    {
        public override string Verb => "disarm";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["disarm", "disarm <id>", "disarm <member> <id>"];

        public override string Description => "In a continuous 3D area, attempts to disarm an armed trap on a focused or named 3D container or fixture.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int? Member, string? Target) payload)
        {
            payload = default;
            if (!IsContinuousActive(context))
            {
                return false;
            }

            if (words.Count == 1)
            {
                payload = (null, null);
                return true;
            }

            if (words.Count >= 3 && CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out int m))
            {
                payload = (m, string.Join(" ", words.Skip(2)));
                return true;
            }

            payload = (null, string.Join(" ", words.Skip(1)));
            return true;
        }

        public override void Run(DomainContext context, (int? Member, string? Target) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            WorldInteraction.Execute(campaign.Runner, "disarm", payload.Target, null, payload.Member, campaign.Dice, campaign.FactSink);
        }
    }

    private sealed class WorldTalkCommand : Command<string?>
    {
        public override string Verb => "talk";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["talk", "talk <id>"];

        public override string Description => "In a continuous 3D area, talks to the reticle-focused or named 3D world character.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string? payload)
        {
            payload = words.Count >= 2 ? string.Join(" ", words.Skip(1)) : null;
            return IsContinuousActive(context) && words.Count >= 1;
        }

        public override void Run(DomainContext context, string? payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            WorldInteraction.Execute(campaign.Runner, "talk", payload, null, null, campaign.Dice, campaign.FactSink);
        }
    }

    private sealed class WorldSearchCommand : Command<bool>
    {
        public override string Verb => "search";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["search"];

        public override string Description => "In a continuous 3D area, scans for perception-gated secrets within sight and search range.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return IsContinuousActive(context) && words.Count == 1;
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            WorldInteraction.SearchSecrets(campaign.Runner, campaign.Dice, campaign.FactSink);
        }
    }
}
