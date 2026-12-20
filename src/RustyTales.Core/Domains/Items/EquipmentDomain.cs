using RustyTales.Core.Campaigns;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The party's items in hand: equip, unequip, move between places, discard
/// and identify, over <see cref="Equipment"/>, and use, over
/// <see cref="ItemUse"/>. What a character wears is saved with the character.
/// </summary>
public sealed class EquipmentDomain : ITalesDomain
{
    public string Id => "equipment";

    public string Description => "Equipping, moving, discarding, identifying and using the party's items.";

    public void Register(DomainRegistration domain)
    {
        domain.TargetProvider(new Systemic.WornItemTargetProvider());
        domain.Command(new EquipCommand(equip: true));
        domain.Command(new EquipCommand(equip: false));
        domain.Command(new MoveCommand());
        domain.Command(new StowCommand());
        domain.Command(new UnpackCommand());
        domain.Command(new ContentsCommand());
        domain.Command(new DiscardCommand());
        domain.Command(new IdentifyCommand());
        domain.Command(new UseCommand());
        domain.Fact("equipped", "A member puts on an item copy.");
        domain.Fact("unequipped", "A member takes off an item copy.");
        domain.Fact("stowed", "An item moved to another pack cell or slot.");
        domain.Fact("discarded", "An item taken out of the game to free its space.");
        domain.MovementStep(new MovementStep(MovementPhase.Presence, "equipment.antimagic", static (context, move) =>
        {
            if (!move.IsParty || (move.Continuous && !move.EnteredNewCell))
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            CampaignState state = campaign.Campaign;
            if (campaign.Runner.Grid.CellFlag(state.Area, state.X, state.Y, "antimagic"))
            {
                campaign.Runner.Upkeep.DispelAntiMagicConditions(campaign.FactSink);
            }

            return MovementOutcome.Continue;
        }));
        domain.MovementStep(new MovementStep(MovementPhase.Upkeep, "equipment.upkeep", static (context, move) =>
        {
            if (!move.IsParty || !move.HasTravelStep)
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Upkeep.AdvanceStep(context.Dice, campaign.FactSink);
            return campaign.Campaign.Ended ? MovementOutcome.Stop : MovementOutcome.Continue;
        }));
    }

    private sealed class EquipCommand(bool equip) : Command<(int Member, string Item)>
    {
        public override string Verb => equip ? "equip" : "unequip";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => [equip ? "equip <member> <item-or-place>" : "unequip <member> <item-or-slot>"];

        public override string Description => equip
            ? "Puts a carried item on the member, by its id or its place."
            : "Takes an item off the member into a pack, by its id or its slot.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string Item) payload)
        {
            payload = default;
            if (words.Count < 3 || !CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out int member))
            {
                return false;
            }

            payload = (member, words.Count == 3 ? words[2] : string.Join(" ", words.Skip(2)));
            return true;
        }

        public override void Run(DomainContext context, (int Member, string Item) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (equip)
            {
                campaign.Runner.Equipment.Equip(payload.Member, payload.Item, campaign.FactSink);
            }
            else
            {
                campaign.Runner.Equipment.Unequip(payload.Member, payload.Item, campaign.FactSink);
            }
        }
    }

    private sealed class MoveCommand : Command<(string From, string To)?>
    {
        public override string Verb => "move";

        public override IReadOnlyList<string> Syntax => ["move <from> <to>"];

        public override string Description => "Moves an item between pack cells and members' slots; one moved onto another swaps with it.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string From, string To)? payload)
        {
            payload = null;
            if (words.Count >= 2 && (words[1].Contains(',') || int.TryParse(words[1], out _)))
            {
                return true;
            }

            if (words.Count != 3)
            {
                return false;
            }

            if (ContinuousWorldDomain.IsActive(CampaignContext.Of(context).Campaign)
                && ContinuousWorldDomain.IsMoveDirection(words[1]))
            {
                return false;
            }

            payload = (words[1], words[2]);
            return true;
        }

        public override string? Refusal(DomainContext context, (string From, string To)? payload) => payload is null
            ? "Use north, south, east, or west (or forward/back/left/right) to walk on the map; 'move <from> <to>' rearranges inventory items."
            : null;

        public override void Run(DomainContext context, (string From, string To)? payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.MoveItem(payload!.Value.From, payload.Value.To, campaign.FactSink);
        }
    }

    private sealed class StowCommand : Command<(string From, string Container)>
    {
        public override string Verb => "stow";

        public override IReadOnlyList<string> Syntax => ["stow <from> <container>"];

        public override string Description => "Stows an item from a pack or container cell inside a container (supports nested paths like pack/1:1).";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string From, string Container) payload)
        {
            payload = default;
            if (words.Count != 3 || !words[0].Equals("stow", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            payload = (words[1], words[2]);
            return true;
        }

        public override void Run(DomainContext context, (string From, string Container) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.StowInContainer(payload.From, payload.Container, campaign.FactSink);
        }
    }

    private sealed class UnpackCommand : Command<(string Container, int Slot, string? To)>
    {
        public override string Verb => "unpack";

        public override IReadOnlyList<string> Syntax => ["unpack <container> <slot> [to]", "unpack <place> [to]"];

        public override string Description => "Takes an item out of a container slot (1-based) or nested EntityPlace handle into a pack cell or the pack's first free space.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string Container, int Slot, string? To) payload)
        {
            payload = default;
            if (!words[0].Equals("unpack", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (words.Count is 2 or 3
                && Conditions.EntityPlace.TryParse(words[1], out Conditions.EntityPlace? parsed)
                && parsed is not null
                && parsed.ContainerPath.Count > 0)
            {
                int slot = parsed.ContainerPath[^1] + 1;
                int slash = parsed.Key.LastIndexOf('/');
                string parentKey = slash > 0 ? parsed.Key[..slash] : parsed.Key;
                payload = (parentKey, slot, words.Count == 3 ? words[2] : null);
                return true;
            }

            if (words.Count is < 3 or > 4 || !int.TryParse(words[2], out int parsedSlot))
            {
                return false;
            }

            payload = (words[1], parsedSlot, words.Count == 4 ? words[3] : null);
            return true;
        }

        public override void Run(DomainContext context, (string Container, int Slot, string? To) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.UnpackFromContainer(payload.Container, payload.Slot, payload.To, campaign.FactSink);
        }
    }

    private sealed class ContentsCommand : Command<string>
    {
        public override string Verb => "contents";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["contents <container>"];

        public override string Description => "Lists the items, nested containers and weight inside a container.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = words.Count == 2 ? words[1] : "";
            return words.Count == 2 && words[0].Equals("contents", StringComparison.OrdinalIgnoreCase);
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.ShowContents(payload, campaign.FactSink);
        }
    }

    private sealed class DiscardCommand : Command<string>
    {
        public override string Verb => "discard";

        public override IReadOnlyList<string> Syntax => ["discard <place>"];

        public override string Description => "Takes the item at a place out of the game to free its space.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = words.Count == 2 ? words[1] : "";
            return words.Count == 2;
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.Discard(payload, campaign.FactSink);
        }
    }

    private sealed class IdentifyCommand : Command<(int Member, string? Place)>
    {
        public override string Verb => "identify";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["identify <member>", "identify <member> <place>"];

        public override string Description => "The member tries to identify an unidentified item they carry, or the one at a place. In an open shop, identify <n> pays the shop instead.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string? Place) payload)
        {
            payload = default;
            CampaignContext campaign = CampaignContext.Of(context);
            if ((campaign.Rules.Domains.OpenGate(context.State) is ({ } gate, _) && gate.Verbs.Contains(Verb))
                || words.Count is not (2 or 3)
                || !CampaignRunner.TryResolveMemberToken(campaign.Campaign.Party, words[1], out int member))
            {
                return false;
            }

            payload = (member, words.Count == 3 ? words[2] : null);
            return true;
        }

        public override void Run(DomainContext context, (int Member, string? Place) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.Identify(payload.Member, payload.Place, context.Dice, campaign.FactSink);
        }
    }

    private sealed class UseCommand : Command<(int Member, string Item, int? Target)>
    {
        private static readonly string[] Aims = ["on", "with", "at"];

        public override string Verb => "use";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["use <member> <item>", "use <member> <item> <member>"];

        public override string Description => "The member uses a carried item, on themselves or on another member. use <item> on <target> uses it on something in the world instead.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string Item, int? Target) payload)
        {
            payload = default;
            IReadOnlyList<Characters.Character> party = CampaignContext.Of(context).Campaign.Party;
            if (words.Skip(1).Any(word => Aims.Contains(word, StringComparer.OrdinalIgnoreCase))
                || words.Count is not (3 or 4)
                || !CampaignRunner.TryResolveMemberToken(party, words[1], out int member))
            {
                return false;
            }

            if (words.Count == 3)
            {
                payload = (member, words[2], null);
                return true;
            }

            if (!CampaignRunner.TryResolveMemberToken(party, words[3], out int target))
            {
                return false;
            }

            payload = (member, words[2], target);
            return true;
        }

        public override void Run(DomainContext context, (int Member, string Item, int? Target) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.ItemUse.Use(payload.Member, payload.Item, payload.Target, context.Dice, campaign.FactSink);
        }
    }
}
