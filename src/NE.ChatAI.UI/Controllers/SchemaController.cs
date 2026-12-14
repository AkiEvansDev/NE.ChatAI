using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Settings;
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

    protected override async Task OnAttachedAsync(UINavigationRequest navigation, CancellationToken cancellationToken)
    {
        await ResolveLastChatActorsAsync(cancellationToken).ConfigureAwait(false);
        await base.OnAttachedAsync(navigation, cancellationToken).ConfigureAwait(false);
    }

    private async Task ResolveLastChatActorsAsync(CancellationToken cancellationToken)
    {
        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        Chat? chat = settings.LastChat is string lastId && Slug.IsValidId(lastId) ? await Data.Chats.ReadAsync(lastId, cancellationToken).ConfigureAwait(false) : null;

        if (chat is null)
        {
            OpenCharacterId = null;
            ActivePersonaId = null;
            ActiveWorldId = null;
            ActiveProfileId = null;
            ActiveBlueprintId = null;
            return;
        }

        OpenCharacterId = chat.Character;
        Character? rawCharacter = chat.Character is string charId && Slug.IsValidId(charId) ? await Data.Characters.ReadAsync(charId, cancellationToken).ConfigureAwait(false) : null;
        ResolvedChatBlueprint resolved = await BlueprintEngine.ResolveChatAsync(Data, chat, rawCharacter, AppName, cancellationToken).ConfigureAwait(false);
        ActiveProfileId = resolved.ProfileId;
        ActiveBlueprintId = resolved.BlueprintId;
        ActivePersonaId = ChatLibrary.ResolvePersonaId(Data, chat, resolved.Character, settings.Persona);
        Persona? persona = ActivePersonaId is string personaId ? await Data.Personas.ReadAsync(personaId, cancellationToken).ConfigureAwait(false) : null;
        var candidateWorld = resolved.Character?.World ?? persona?.World;
        ActiveWorldId = candidateWorld is not null && Slug.IsValidId(candidateWorld) && Data.Worlds.Exists(candidateWorld) ? candidateWorld : null;
    }

    protected override async Task OnLanguageChangedAsync(string language, CancellationToken cancellationToken)
    {
        await base.OnLanguageChangedAsync(language, cancellationToken).ConfigureAwait(false);
        RebuildGraph();
    }

    protected override void OnCardsLoaded()
        => RebuildGraph();

    protected override async Task OnCardChangedAsync(CancellationToken cancellationToken)
    {
        await ResolveLastChatActorsAsync(cancellationToken).ConfigureAwait(false);
        RebuildGraph();
    }

    protected override async Task OnExternalDataChangedAsync(DataChangeKind kind, CancellationToken cancellationToken)
    {
        if ((kind & (DataChangeKind.Settings | DataChangeKind.Cards | DataChangeKind.Chats)) != 0)
        {
            await ResolveLastChatActorsAsync(cancellationToken).ConfigureAwait(false);
            await Context.Runtime.InvokeAsync(RebuildGraph, cancellationToken).ConfigureAwait(false);
        }
    }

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
        var defaultBlueprintId = blueprints.Length > 0 ? blueprints[0].Id : null;

        Dictionary<string, List<UIGraphLink>> worldLinks = [with(StringComparer.Ordinal)];
        Dictionary<string, List<UIGraphLink>> personaLinks = [with(StringComparer.Ordinal)];
        Dictionary<string, List<UIGraphLink>> blueprintLinks = [with(StringComparer.Ordinal)];

        foreach (StoredDocument<Persona> stored in personas)
        {
            if (stored.Document.World is string worldId && worldIds.Contains(worldId))
                AddLink(worldLinks, worldId, WorldNodePrefix + worldId, PersonaNodePrefix + stored.Id);
        }

        foreach (StoredDocument<Character> stored in characters)
        {
            var characterNodeId = CharacterNodePrefix + stored.Id;

            if (stored.Document.World is string worldId && worldIds.Contains(worldId))
                AddLink(worldLinks, worldId, WorldNodePrefix + worldId, characterNodeId);

            var effectivePersonaId = stored.Document.Persona is string ownPersona && personaIds.Contains(ownPersona)
                ? ownPersona
                : defaultPersonaId;

            if (effectivePersonaId is not null)
                AddLink(personaLinks, effectivePersonaId, PersonaNodePrefix + effectivePersonaId, characterNodeId);
        }

        foreach (StoredDocument<CharacterProfile> stored in profiles)
        {
            var profileNodeId = ProfileNodePrefix + stored.Id;
            var profileBlueprintId = stored.Document.Blueprint is string bpId && blueprintIds.Contains(bpId)
                ? bpId
                : defaultBlueprintId;

            if (profileBlueprintId is not null)
                AddLink(blueprintLinks, profileBlueprintId, BlueprintNodePrefix + profileBlueprintId, profileNodeId);

            if (stored.Document.World is string worldId && worldIds.Contains(worldId))
                AddLink(worldLinks, worldId, WorldNodePrefix + worldId, profileNodeId);

            var effectivePersonaId = stored.Document.Persona is string ownPersona && personaIds.Contains(ownPersona)
                ? ownPersona
                : defaultPersonaId;

            if (effectivePersonaId is not null)
                AddLink(personaLinks, effectivePersonaId, PersonaNodePrefix + effectivePersonaId, profileNodeId);
        }

        var characterLabel = Context.Translate("chatai.schema.kind.character") ?? "Character";
        var personaLabel = Context.Translate("chatai.schema.kind.persona") ?? "Persona";
        var profileLabel = Context.Translate("chatai.schema.kind.profile") ?? "Profile";
        var activeBadge = Context.Translate("chatai.chats.active") ?? "Active";
        var defaultBadge = Context.Translate("chatai.persona.default") ?? "Default";
        List<UIGraphNode> desired = [with(worlds.Length + personas.Length + characters.Length + profiles.Length + blueprints.Length)];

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
                BadgeTitle = string.Equals(stored.Id, ActiveBlueprintId, StringComparison.Ordinal) ? activeBadge : null,
                Links = blueprintLinks.TryGetValue(stored.Id, out List<UIGraphLink>? links) ? [.. links] : []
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
                Image = Pictures.WorldAvatarOf(stored.Id),
                Icon = AppIcons.Outline(AppIcons.Worlds),
                Color = WorldColor,
                BadgeTitle = string.Equals(stored.Id, ActiveWorldId, StringComparison.Ordinal) ? activeBadge : null,
                Links = worldLinks.TryGetValue(stored.Id, out List<UIGraphLink>? links) ? [.. links] : []
            });
        }

        foreach (StoredDocument<Persona> stored in personas)
        {
            var nodeId = PersonaNodePrefix + stored.Id;
            var badge = string.Equals(stored.Id, ActivePersonaId, StringComparison.Ordinal)
                ? activeBadge
                : string.Equals(stored.Id, DefaultPersonaId, StringComparison.Ordinal)
                    ? defaultBadge
                    : null;

            desired.Add(new UIGraphNode(nodeId)
            {
                Title = stored.Document.Name,
                Description = JoinKindAndTags(personaLabel, stored.Document.Tags),
                Image = Pictures.PersonaAvatarOf(stored.Id),
                Icon = AppIcons.Outline(AppIcons.Persona),
                Color = PersonaColor,
                BadgeTitle = badge,
                Links = personaLinks.TryGetValue(stored.Id, out List<UIGraphLink>? links) ? [.. links] : []
            });
        }

        foreach (StoredDocument<Character> stored in characters)
        {
            var nodeId = CharacterNodePrefix + stored.Id;

            desired.Add(new UIGraphNode(nodeId)
            {
                Title = stored.Document.Name,
                Description = JoinKindAndTags(characterLabel, stored.Document.Tags),
                Image = Pictures.CharacterAvatarOf(stored.Id),
                Icon = AppIcons.Outline(AppIcons.Chats),
                Color = CharacterColor,
                BadgeTitle = string.Equals(stored.Id, OpenCharacterId, StringComparison.Ordinal) ? activeBadge : null,
                Links = []
            });
        }

        foreach (StoredDocument<CharacterProfile> stored in profiles)
        {
            var nodeId = ProfileNodePrefix + stored.Id;

            desired.Add(new UIGraphNode(nodeId)
            {
                Title = stored.Document.Name,
                Description = JoinKindAndTags(profileLabel, stored.Document.Tags),
                Image = Pictures.ProfileAvatarOf(stored.Id),
                Icon = AppIcons.Outline(AppIcons.Profile),
                Color = BlueprintColor,
                BadgeTitle = string.Equals(stored.Id, ActiveProfileId, StringComparison.Ordinal) ? activeBadge : null,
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

    private static void AddLink(Dictionary<string, List<UIGraphLink>> map, string ownerId, string fromNodeId, string toNodeId)
    {
        if (!map.TryGetValue(ownerId, out List<UIGraphLink>? list))
        {
            list = [];
            map[ownerId] = list;
        }

        list.Add(new UIGraphLink($"{fromNodeId}->{toNodeId}", toNodeId, null));
    }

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
