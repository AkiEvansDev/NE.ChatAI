using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace NE.ChatAI.Scenarios;

/// <summary>The node catalogue shared by the <c>/scenarios</c> canvas and headless scenario runs from a chat.</summary>
internal static class ScenarioCatalog
{
    public const string ChatCategory = "Chat";
    public const string InputColor = "var(--ui-color-primary)";
    public const string PromptColor = "var(--ui-color-accent)";
    public const string WriteColor = "var(--ui-color-series-2)";
    public const string CueColor = "var(--ui-color-series-3)";

    public static IReadOnlyList<Type> BuiltInTypes { get; } =
    [
        .. UINodeKinds.Common,
        typeof(PromptNode),
        typeof(PersonaNode),
        typeof(CharacterNode),
        typeof(ProfileNode),
        typeof(WorldNode),
        typeof(MessagesNode),
        typeof(RecordNode),
        typeof(ReadDraftNode),
        typeof(VisualNode),
        typeof(GalleryNode),
        typeof(ChatStateNode),
        typeof(ContextNode),
        typeof(TriggerMatchNode),
        typeof(CueNode),
        typeof(CueMenuNode),
        typeof(CuePickNode),
        typeof(MacrosNode),
        typeof(CollectorNode),
        typeof(ModelCallNode),
        typeof(ReplaceRecordNode),
        typeof(InsertRecordNode),
        typeof(WriteDraftNode),
        typeof(SetVisualNode)
    ];

    public static UINodeCatalog BuiltIn { get; } = UINodeCatalog.FromTypes([.. BuiltInTypes]);

    public static FrozenSet<string> BuiltInKeys { get; } = BuildBuiltInKeys();

    public static UINodeCatalog Instance => BuiltIn;

    public static UINodeCatalog Resolve(IServiceProvider? services)
        => services?.GetService(typeof(Plugins.PluginManager)) is Plugins.PluginManager plugins ? plugins.Catalog : BuiltIn;

    private static FrozenSet<string> BuildBuiltInKeys()
    {
        HashSet<string> keys = [with(StringComparer.Ordinal)];

        for (var i = 0; i < BuiltIn.Types.Count; i++)
            _ = keys.Add(BuiltIn.Types[i].Key);

        return keys.ToFrozenSet(StringComparer.Ordinal);
    }
}
