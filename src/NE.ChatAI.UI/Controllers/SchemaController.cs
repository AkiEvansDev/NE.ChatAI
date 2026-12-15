using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

/// <summary>Displays how personas, characters and worlds are bound on a layered graph and opens any card's editor dialog on click.</summary>
internal sealed partial class SchemaController : ShellController
{
    public const string PageId = "chatai-schema-page";
    public const string CanvasId = "chatai-schema-graph";
    public const string CharacterNodePrefix = "character:";
    public const string PersonaNodePrefix = "persona:";
    public const string WorldNodePrefix = "world:";
    public const string ProfileNodePrefix = "profile:";
    public const string BlueprintNodePrefix = "blueprint:";

    private const string CharacterColor = "#006E64";
    private const string PersonaColor = "#503CB4";
    private const string WorldColor = "#2850A0";
    private const string BlueprintColor = "#287828";

    private string _topology = string.Empty;

    [RecursiveMember(false)]
    public RecursiveCollection<UIGraphNode> Nodes { get; } = [];

    [RecursiveMember]
    public partial UIGraphDocument GraphDocument { get; set; } = UIGraphDocument.Empty;

    [RecursiveMember]
    public partial UIVisibility GraphVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility EmptyVisibility { get; set; } = UIVisibility.Visible;

    protected override async Task OnLanguageChangedAsync(string language, CancellationToken cancellationToken)
    {
        await base.OnLanguageChangedAsync(language, cancellationToken).ConfigureAwait(false);
        RebuildGraph();
    }

    protected override void OnCardsLoaded()
        => RebuildGraph();

    protected override Task OnCardChangedAsync(CancellationToken cancellationToken)
    {
        RebuildGraph();
        return Task.CompletedTask;
    }

    protected override Task OnExternalDataChangedAsync(DataChangeKind kind, CancellationToken cancellationToken)
        => (kind & (DataChangeKind.Settings | DataChangeKind.Cards)) != 0
            ? Context.Runtime.InvokeAsync(RebuildGraph, cancellationToken)
            : Task.CompletedTask;

    private void RebuildGraph()
    {
        HashSet<string> worldIds = [with(StringComparer.Ordinal), .. KnownWorlds.Select(static stored => stored.Id)];
        HashSet<string> personaIds = [with(StringComparer.Ordinal), .. KnownPersonas.Select(static stored => stored.Id)];
        var defaultPersonaId = DefaultPersonaId is string fallback && personaIds.Contains(fallback) ? fallback : null;

        StoredDocument<World>[] worlds = [.. KnownWorlds.OrderBy(static item => item.Document.Name, StringComparer.CurrentCultureIgnoreCase)];
        StoredDocument<Persona>[] personas = [.. KnownPersonas.OrderBy(static item => item.Document.Name, StringComparer.CurrentCultureIgnoreCase)];
        StoredDocument<Character>[] characters = [.. KnownCharacters.OrderBy(static item => item.Document.Name, StringComparer.CurrentCultureIgnoreCase)];
        StoredDocument<CharacterProfile>[] profiles = [.. KnownProfiles.OrderBy(static item => item.Document.Name, StringComparer.CurrentCultureIgnoreCase)];
        StoredDocument<Blueprint>[] blueprints = [.. KnownBlueprints.OrderBy(static item => item.Document.Name, StringComparer.CurrentCultureIgnoreCase)];
        HashSet<string> blueprintIds = [with(StringComparer.Ordinal), .. blueprints.Select(static stored => stored.Id)];
        Dictionary<string, string> personaWorlds = [with(StringComparer.Ordinal)];

        foreach (StoredDocument<Persona> stored in personas)
        {
            if (stored.Document.World is string personaWorldId && worldIds.Contains(personaWorldId))
                personaWorlds[stored.Id] = personaWorldId;
        }

        var defaultBlueprintId = blueprints.Length > 0 ? blueprints[0].Id : null;
        var characterLabel = Context.Translate("chatai.schema.kind.character") ?? "Character";
        var personaLabel = Context.Translate("chatai.schema.kind.persona") ?? "Persona";
        var profileLabel = Context.Translate("chatai.schema.kind.profile") ?? "Profile";
        var defaultBadge = Context.Translate("chatai.persona.default") ?? "Default";
        List<UIGraphNode> desired = [with(worlds.Length + personas.Length + characters.Length + profiles.Length + blueprints.Length)];

        foreach (StoredDocument<Character> stored in characters)
        {
            var nodeId = CharacterNodePrefix + stored.Id;
            List<UIGraphLink> links = [];
            var effectivePersonaId = stored.Document.Persona is string ownPersona && personaIds.Contains(ownPersona)
                ? ownPersona
                : defaultPersonaId;
            var effectivePersonaWorldId = effectivePersonaId is not null && personaWorlds.TryGetValue(effectivePersonaId, out var personaWorld)
                ? personaWorld
                : null;

            if (stored.Document.World is string worldId
                && worldIds.Contains(worldId)
                && !string.Equals(worldId, effectivePersonaWorldId, StringComparison.Ordinal))
            {
                links.Add(Link(nodeId, WorldNodePrefix + worldId));
            }

            if (effectivePersonaId is not null)
                links.Add(Link(nodeId, PersonaNodePrefix + effectivePersonaId));

            desired.Add(new UIGraphNode(nodeId)
            {
                Title = stored.Document.Name,
                Description = JoinKindAndTags(characterLabel, stored.Document.Tags),
                Image = Pictures.CharacterThumbnailOf(stored.Id),
                Icon = AppIcons.Outline(AppIcons.Chats),
                Color = CharacterColor,
                Links = [.. links]
            });
        }

        foreach (StoredDocument<CharacterProfile> stored in profiles)
        {
            var nodeId = ProfileNodePrefix + stored.Id;
            List<UIGraphLink> links = [];
            var profileBlueprintId = stored.Document.Blueprint is string bpId && blueprintIds.Contains(bpId)
                ? bpId
                : defaultBlueprintId;
            var effectivePersonaId = stored.Document.Persona is string ownPersona && personaIds.Contains(ownPersona)
                ? ownPersona
                : defaultPersonaId;
            var effectivePersonaWorldId = effectivePersonaId is not null && personaWorlds.TryGetValue(effectivePersonaId, out var personaWorld)
                ? personaWorld
                : null;

            if (profileBlueprintId is not null)
                links.Add(Link(nodeId, BlueprintNodePrefix + profileBlueprintId));

            if (stored.Document.World is string worldId
                && worldIds.Contains(worldId)
                && !string.Equals(worldId, effectivePersonaWorldId, StringComparison.Ordinal))
            {
                links.Add(Link(nodeId, WorldNodePrefix + worldId));
            }

            if (effectivePersonaId is not null)
                links.Add(Link(nodeId, PersonaNodePrefix + effectivePersonaId));

            desired.Add(new UIGraphNode(nodeId)
            {
                Title = stored.Document.Name,
                Description = JoinKindAndTags(profileLabel, stored.Document.Tags),
                Image = Pictures.ProfileThumbnailOf(stored.Id),
                Icon = AppIcons.Outline(AppIcons.Profile),
                Color = BlueprintColor,
                Links = [.. links]
            });
        }

        foreach (StoredDocument<Blueprint> stored in blueprints)
        {
            var nodeId = BlueprintNodePrefix + stored.Id;
            var slotCount = stored.Document.Categories.Count;
            var blueprintKind = Context.Translate(UIPhrase.Of("chatai.schema.kind.blueprint", ("count", slotCount))) ?? $"Blueprint · {slotCount}";

            desired.Add(new UIGraphNode(nodeId)
            {
                Title = stored.Document.Name,
                Description = blueprintKind,
                Icon = AppIcons.Outline(AppIcons.Blueprint),
                Color = BlueprintColor,
                Links = []
            });
        }

        foreach (StoredDocument<Persona> stored in personas)
        {
            var nodeId = PersonaNodePrefix + stored.Id;
            UIGraphLink[] links = stored.Document.World is string worldId && worldIds.Contains(worldId)
                ? [Link(nodeId, WorldNodePrefix + worldId)]
                : [];

            desired.Add(new UIGraphNode(nodeId)
            {
                Title = stored.Document.Name,
                Description = JoinKindAndTags(personaLabel, stored.Document.Tags),
                Image = Pictures.PersonaThumbnailOf(stored.Id),
                Icon = AppIcons.Outline(AppIcons.Persona),
                Color = PersonaColor,
                BadgeTitle = string.Equals(stored.Id, DefaultPersonaId, StringComparison.Ordinal) ? defaultBadge : null,
                Links = links
            });
        }

        foreach (StoredDocument<World> stored in worlds)
        {
            var nodeId = WorldNodePrefix + stored.Id;
            var enabledArticles = stored.Document.Articles.Count(static article => article.Enabled);
            var worldKind = Context.Translate(UIPhrase.Of("chatai.schema.kind.world", ("count", enabledArticles))) ?? $"World · {enabledArticles}";

            desired.Add(new UIGraphNode(nodeId)
            {
                Title = stored.Document.Name,
                Description = JoinKindAndTags(worldKind, stored.Document.Tags),
                Image = Pictures.WorldThumbnailOf(stored.Id),
                Icon = AppIcons.Outline(AppIcons.Worlds),
                Color = WorldColor,
                Links = []
            });
        }

        SyncNodes(desired);
        var topology = string.Join('|', desired.Select(static node => node.Links.Count == 0 ? node.Id : $"{node.Id}->{string.Join(',', node.Links.Select(static link => link.To))}"));

        if (!string.Equals(_topology, topology, StringComparison.Ordinal))
        {
            _topology = topology;
            GraphDocument = UIGraphDocument.Empty.WithKey(topology);
        }

        GraphVisibility = desired.Count > 0 ? UIVisibility.Visible : UIVisibility.Collapsed;
        EmptyVisibility = desired.Count > 0 ? UIVisibility.Collapsed : UIVisibility.Visible;
    }

    private static UIGraphLink Link(string fromNodeId, string toNodeId)
        => new($"{fromNodeId}->{toNodeId}", toNodeId, null);

    private static string JoinKindAndTags(string kind, IReadOnlyList<string> tags)
        => tags.Count == 0 ? kind : $"{kind} · {string.Join(", ", tags)}";

    private void SyncNodes(List<UIGraphNode> desired)
    {
        HashSet<string> kept = [with(StringComparer.Ordinal), .. desired.Select(static node => node.Id)];

        for (var i = Nodes.Count - 1; i >= 0; i--)
        {
            if (!kept.Contains(Nodes[i].Id))
                _ = Nodes.Remove(Nodes[i].Id);
        }

        for (var i = 0; i < desired.Count; i++)
        {
            UIGraphNode next = desired[i];

            if (Nodes.TryGet(next.Id, out _))
            {
                if (!string.Equals(Nodes[i].Id, next.Id, StringComparison.Ordinal))
                    _ = Nodes.Move(next.Id, i);

                Nodes[i] = next;
            }
            else
            {
                Nodes.Insert(i, next);
            }
        }
    }

    [UICommand]
    public async Task<UICommandResult> OpenNodeAsync(string nodeId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return UICommandResult.Ok([]);

        if (nodeId.StartsWith(BlueprintNodePrefix, StringComparison.Ordinal))
        {
            var blueprintId = nodeId[BlueprintNodePrefix.Length..];

            return string.IsNullOrEmpty(blueprintId)
                ? UICommandResult.Ok([])
                : UICommandResult.Ok([new NavigateEffect(AppRoutes.BlueprintOf(blueprintId))]);
        }

        (TagScope scope, var id) = nodeId switch
        {
            _ when nodeId.StartsWith(CharacterNodePrefix, StringComparison.Ordinal) => (TagScope.Character, nodeId[CharacterNodePrefix.Length..]),
            _ when nodeId.StartsWith(PersonaNodePrefix, StringComparison.Ordinal) => (TagScope.Persona, nodeId[PersonaNodePrefix.Length..]),
            _ when nodeId.StartsWith(WorldNodePrefix, StringComparison.Ordinal) => (TagScope.World, nodeId[WorldNodePrefix.Length..]),
            _ when nodeId.StartsWith(ProfileNodePrefix, StringComparison.Ordinal) => (TagScope.Profile, nodeId[ProfileNodePrefix.Length..]),
            _ => default
        };

        if (string.IsNullOrEmpty(id))
            return UICommandResult.Ok([]);

        return await OpenCardEditorAsync(scope, id, cancellationToken).ConfigureAwait(false) is string dialogKey
            ? UICommandResult.Ok([new OpenDialogEffect(dialogKey)])
            : UICommandResult.Ok([]);
    }
}
