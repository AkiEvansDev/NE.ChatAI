using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NE.ChatAI.Backends;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Connections;
using NE.ChatAI.Hosting;
using NE.ChatAI.Prompts;
using NE.ChatAI.Samplers;
using NE.ChatAI.Scenarios;
using NE.ChatAI.Settings;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

/// <summary>One message row in the chat feed: author, avatar, folded thought, Markdown text, inline editor, variants, and records.</summary>
internal sealed partial class ChatMessageItem : RecursiveObservable, IBindableItem, IContentItem
{
    private bool _thinking;
    private bool _hasVariants;

    [RecursiveMember(false)]
    public required string Id { get; init; }

    public bool IsContent => true;

    [RecursiveMember(false)]
    public MessageRole Role { get; set; }

    [RecursiveMember(false)]
    public bool Npc { get; set; }

    [RecursiveMember(false)]
    public string? Speaker { get; set; }

    [RecursiveMember]
    public partial string Author { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string? Avatar { get; set; }

    [RecursiveMember]
    public partial UIVisibility ActorAvatarVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember]
    public partial UIVisibility SceneAvatarVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility NpcAvatarVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial bool CanOpenAuthor { get; set; }

    [RecursiveMember]
    public partial string Text { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility LoadingVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility TextVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember]
    public partial string EditDraft { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility EditorVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility ToolsVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember(false)]
    public RecursiveCollection<MenuItem> Actions { get; } = [];

    [RecursiveMember]
    public partial string? Thought { get; set; }

    [RecursiveMember]
    public partial UIVisibility ThoughtVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIPhrase ThoughtTitle { get; set; } = new("chatai.chat.thought");

    [RecursiveMember]
    public partial string TokenCount { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIPhrase? TokenCountTooltip { get; set; }

    [RecursiveMember]
    public partial UIVisibility TokenCountVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial string VariantLabel { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility SwipeVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility FooterVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial bool HasPrevious { get; set; }

    [RecursiveMember]
    public partial bool HasNext { get; set; }

    [RecursiveMember(false)]
    public RecursiveCollection<ChatRecordItem> Records { get; } = [];

    public void ShowLoading(bool loading)
    {
        LoadingVisibility = loading ? UIVisibility.Visible : UIVisibility.Collapsed;
        TextVisibility = loading || EditorVisibility == UIVisibility.Visible ? UIVisibility.Collapsed : UIVisibility.Visible;
    }

    public void ShowEditor(string? draft)
    {
        EditDraft = draft ?? string.Empty;
        LoadingVisibility = UIVisibility.Collapsed;
        TextVisibility = draft is null ? UIVisibility.Visible : UIVisibility.Collapsed;
        EditorVisibility = draft is null ? UIVisibility.Collapsed : UIVisibility.Visible;
        ToolsVisibility = TextVisibility;
        SwipeVisibility = _hasVariants && draft is null ? UIVisibility.Visible : UIVisibility.Collapsed;
    }

    public void ShowVariants(string label, bool hasVariants, bool hasPrevious, bool hasNext)
    {
        _hasVariants = hasVariants;
        VariantLabel = label;
        SwipeVisibility = hasVariants && EditorVisibility == UIVisibility.Collapsed ? UIVisibility.Visible : UIVisibility.Collapsed;
        HasPrevious = hasPrevious;
        HasNext = hasNext;
    }

    public void ShowThought(string? thought, bool hidden, bool thinking)
    {
        Thought = string.IsNullOrEmpty(thought) ? null : thought;
        ThoughtVisibility = Thought is null || hidden ? UIVisibility.Collapsed : UIVisibility.Visible;

        if (thinking != _thinking)
        {
            _thinking = thinking;
            ThoughtTitle = new UIPhrase(thinking ? "chatai.chat.thinking" : "chatai.chat.thought");
        }
    }

    public void RefreshThought(bool hidden)
        => ShowThought(Thought, hidden, _thinking);

    public void SyncFooterVisibility()
        => FooterVisibility = Records.Count > 0 ? UIVisibility.Visible : UIVisibility.Collapsed;
}

/// <summary>Home chat controller (<c>/</c>): manages the open chat, streams model replies, and coordinates triggered scenarios.</summary>
internal sealed partial class ChatController : ShellController
{
    public const string FeedId = "chatai-feed";
    public const string ComposerId = "chatai-composer";
    public const string ComposerFormId = "chatai-composer-form";
    public const string StopButtonId = "chatai-stop";
    public const string StageSplitId = "chatai-stage-split";
    public const string StageSplitterId = "chatai-stage-splitter";
    public const int WindowSize = 30;
    public const int MaxWindowSize = WindowSize * 2;

    public static readonly UIResponsive<UIGridPlacement> FullChatPlacement = UIResponsive<UIGridPlacement>.Create(new UIGridPlacement(1, 1, 24, 3), xl: new UIGridPlacement(1, 1, 24, 1));
    public static readonly UIResponsive<UIGridPlacement> SplitChatPlacement = UIResponsive<UIGridPlacement>.Create(new UIGridPlacement(1, 3, 24, 1), xl: new UIGridPlacement(12, 1, 13, 1));

    private readonly ActiveGenerations _activeGenerations = new();
    private bool _generating;
    private ReplyKind? _liveKind;
    private CancellationTokenSource? _generation;
    private long _openVersion;
    private CancellationTokenSource? _openCts;
    private Task _pendingOpen = Task.CompletedTask;

    private Chat? _chat;
    private (long ClearEpoch, long ItemEpoch) _chatEpoch;
    private Character? _character;
    private string? _profileId;
    private IReadOnlyDictionary<string, string> _blueprintMacros = FrozenDictionary<string, string>.Empty;
    private IReadOnlyDictionary<string, string>? _globalImageTags;
    private Persona? _persona;
    private string? _personaId;
    private bool _hideThoughts;
    private bool _stageHiddenByUser;
    private bool _hasActiveStage;

    [RecursiveMember(false)]
    public MessageSource Messages { get; } = new();

    [RecursiveMember(false)]
    public RecursiveCollection<MenuItem> Extras { get; } =
    [
        Entry(RefreshAction, AppIcons.Regenerate, "chatai.chat.regenerate"),
        Entry(ContinueAction, AppIcons.Continue, "chatai.chat.continue"),
        Entry(VariantAction, AppIcons.Variant, "chatai.chat.variant"),
        Entry(ImpersonateAction, AppIcons.Impersonate, "chatai.chat.extras.impersonate"),
        new MenuItem { Id = "chat-separator", Kind = UIMenuItemKind.Separator },
        Entry(ScenariosAction, AppIcons.Scenarios, "chatai.chat.extras.scenarios"),
        new MenuItem { Id = StageAction, Title = "chatai.chat.extras.stage", Icon = AppIcons.Outline(AppIcons.Stage), Kind = UIMenuItemKind.Check, Enabled = false },
        new MenuItem { Id = PersonaAction, Title = "chatai.chat.extras.persona", Icon = AppIcons.Outline(AppIcons.Persona), Kind = UIMenuItemKind.Select },
        new MenuItem { Id = ProfileAction, Title = "chatai.chat.extras.profile", Icon = AppIcons.Outline(AppIcons.Profile) },
        Entry(NoteAction, AppIcons.AuthorNotes, "chatai.chat.extras.author-notes"),
        new MenuItem { Id = "chat-context-separator", Kind = UIMenuItemKind.Separator },
        Entry(StatisticsAction, AppIcons.Statistics, "chatai.chat.extras.statistics"),
        Entry(PromptAction, AppIcons.Prompt, "chatai.chat.extras.prompt")
    ];

    private static MenuItem Entry(string id, string icon, string title)
        => new() { Id = id, Title = title, Icon = AppIcons.Outline(icon) };

    [RecursiveMember]
    public partial string Draft { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string SendIcon { get; set; } = UIStandardAction.Send.Icon;

    [RecursiveMember]
    public partial UIPhrase SendTooltip { get; set; } = new(UIStandardAction.Send.Title);

    [RecursiveMember]
    public partial UIVisibility SendDraftVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember]
    public partial UIVisibility SendEmptyVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility StopVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial bool MessageToolsEnabled { get; set; } = true;

    [RecursiveMember]
    public partial UIVisibility RecordActionsVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember]
    public partial UIVisibility FeedVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember]
    public partial UIVisibility ChatLoadingVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIPhrase? EmptyFeed { get; set; } = new UIPhrase("chatai.chat.none");

    [RecursiveMember]
    public partial string? Background { get; set; }

    [RecursiveMember]
    public partial string? StageImage { get; set; }

    [RecursiveMember]
    public partial UIVisibility StageVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIResponsive<UIGridPlacement> ChatPlacement { get; set; } = FullChatPlacement;

    [RecursiveMember]
    public partial decimal? ChatSeed { get; set; }

    protected override bool IsGenerating => _generating;

    [RecursiveMember(false)]
    private string CharacterName { get; set; } = AppName;

    private string UserName => string.IsNullOrWhiteSpace(_persona?.Name) ? DefaultUserName : _persona.Name;

    protected override async Task OnProfileLoadedAsync(ActiveProfile? profile, bool runtimeActive, CancellationToken cancellationToken)
    {
        var hide = profile?.Prompt.Thoughts.Show == ThoughtDisplay.Hidden;

        if (!runtimeActive)
        {
            _hideThoughts = hide;
            return;
        }

        await Context.Runtime.InvokeAsync(() =>
        {
            _hideThoughts = hide;

            foreach (ChatMessageItem item in Messages.Items)
                item.RefreshThought(_hideThoughts);
        }, cancellationToken).ConfigureAwait(false);
    }

    protected override async Task OnLanguageChangedAsync(string language, CancellationToken cancellationToken)
    {
        await base.OnLanguageChangedAsync(language, cancellationToken).ConfigureAwait(false);
        RefreshMessageAuthors();
        RebuildSlashItems();
    }

    protected override async Task OnNavigatedAsync(UINavigationRequest navigation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(navigation);

        if (_generating)
            return;

        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        _globalImageTags = settings.ImageTags;
        var rawChatId = navigation.TryGetParameter(AppRoutes.ChatParameter, out var named) ? named : OpenChatId ?? settings.LastChat;
        var chatId = rawChatId is not null && Slug.IsValidId(rawChatId) ? rawChatId : null;

        if (chatId is not null && chatId == OpenChatId && _chat is not null)
            return;

        if (chatId is not null && await OpenAsync(chatId, cancellationToken).ConfigureAwait(false))
            return;

        if (_chat is not null)
            await ClearOpenChatAsync(cancellationToken).ConfigureAwait(false);
        else
            RefreshVisuals();
    }

    private void RefreshVisuals()
    {
        if (_chat is null)
        {
            Background = Pictures.BackgroundOf(null);
            _hasActiveStage = false;
            StageImage = null;
            StageVisibility = UIVisibility.Collapsed;
            ChatPlacement = FullChatPlacement;
            SyncStageMenuItem();
            return;
        }

        var ownerScopeId = _chat.Character ?? ActiveBlueprintId;
        var scenarioBg = ChatVisuals.ResolveActive(_chat.Messages, _chat.Visuals, ChatVisualTarget.Background);
        Background = (scenarioBg is null ? null : Pictures.VisualAddressOf(scenarioBg, ownerScopeId, _character?.ImageTags, _globalImageTags))
            ?? Pictures.BackgroundOf(_chat.Character, OpenChatId, ActiveBlueprintId);

        var scenarioStage = ChatVisuals.ResolveActive(_chat.Messages, _chat.Visuals, ChatVisualTarget.Stage);
        var stageAddress = scenarioStage is null ? null : Pictures.VisualAddressOf(scenarioStage, ownerScopeId, _character?.ImageTags, _globalImageTags);
        _hasActiveStage = stageAddress is not null;

        if (!_hasActiveStage)
            _stageHiddenByUser = false;

        var showStage = _hasActiveStage && !_stageHiddenByUser;
        StageImage = showStage ? stageAddress : null;
        StageVisibility = showStage ? UIVisibility.Visible : UIVisibility.Collapsed;
        ChatPlacement = showStage ? SplitChatPlacement : FullChatPlacement;
        SyncStageMenuItem();
    }

    private void SyncStageMenuItem()
    {
        if (!Extras.TryGet(StageAction, out MenuItem? item))
            return;

        item.Enabled = _hasActiveStage;
        item.Checked = _hasActiveStage && !_stageHiddenByUser;
    }

    internal Task WaitForOpenAsync()
        => _pendingOpen;

    protected override Task<UICommandResult> ShowChatAsync(string chatId, CancellationToken cancellationToken)
    {
        if (!Slug.IsValidId(chatId))
            return Task.FromResult(UICommandResult.Ok());

        if (chatId == OpenChatId && _chat is not null && ChatLoadingVisibility == UIVisibility.Collapsed)
            return Task.FromResult(UICommandResult.Ok());

        if (_generating)
            return Task.FromResult(Notify("chatai.chat.busy", UIColorStyle.Info));

        var version = CancelPendingOpen();

        OpenChatId = chatId;
        _chat = null;
        _chatEpoch = default;
        _editingId = null;
        _editingNew = false;
        _liveKind = null;
        _askedId = null;
        _editingRecordId = null;
        _refreshingRecordId = null;
        _streamingRecords.Clear();
        _infoMessageId = null;
        _draftGenerationId = null;
        _draftContinuations.Clear();
        FeedVisibility = UIVisibility.Collapsed;
        ChatLoadingVisibility = UIVisibility.Visible;

        var targetCharacterId = CharacterOfChat(chatId);
        var targetProfileId = ProfileOfChat(chatId);

        if (targetCharacterId is not null || targetProfileId is not null)
            FollowChatImmediate(targetCharacterId, targetProfileId);
        else
            ShowCards();

        ShowLastActions();

        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingOpen = done.Task;
        Context.Runtime.Start(lifetime => LoadOpenedChatAsync(chatId, version, done, lifetime));

        return Task.FromResult(UICommandResult.Ok([new PushAddressEffect(new Dictionary<string, object?> { [AppRoutes.ChatParameter] = chatId })]));
    }

    private long CancelPendingOpen()
    {
        _openVersion++;
        CancellationTokenSource? pending = _openCts;
        _openCts = null;

        if (pending is not null)
        {
            try
            {
                pending.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        return _openVersion;
    }

    private async Task LoadOpenedChatAsync(string chatId, long version, TaskCompletionSource done, CancellationToken lifetime)
    {
        using IDisposable originScope = TrackWriteOrigin();
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        CancellationToken token = cts.Token;

        try
        {
            var superseded = false;

            await Context.Runtime.InvokeAsync(() =>
            {
                if (_openVersion != version || _generating)
                {
                    superseded = true;
                    return;
                }

                _openCts = cts;
            }, token).ConfigureAwait(false);

            if (superseded)
                return;

            Chat? chat = await Chats.ReadAsync(chatId, token).ConfigureAwait(false);
            (long ClearEpoch, long ItemEpoch) readEpoch = Data.Chats.EpochOf(chatId);

            if (chat is null)
            {
                var notifyMissing = false;

                await Context.Runtime.InvokeAsync(() =>
                {
                    if (_openVersion != version || _generating)
                        return;

                    ResetOpenChatState();
                    notifyMissing = true;
                }, CancellationToken.None).ConfigureAwait(false);

                if (notifyMissing)
                {
                    await Messages.LoadWindowAsync(new UIItemWindowRequest(UIItemAnchor.End, WindowSize), CancellationToken.None).ConfigureAwait(false);
                    await ReloadChatsPanelAsync(CancellationToken.None).ConfigureAwait(false);
                    await Context.SendEffectsToAllAsync([new ReplaceAddressEffect(new Dictionary<string, object?>()), new ShowNotificationEffect("chatai.chats.chat-gone", UIColorStyle.Warning)], CancellationToken.None).ConfigureAwait(false);
                }

                return;
            }

            AppSettings settings = await Data.ReadSettingsAsync(token).ConfigureAwait(false);
            Character? rawCharacter = chat.Character is string characterId && Slug.IsValidId(characterId) ? await Data.Characters.ReadAsync(characterId, token).ConfigureAwait(false) : null;
            ResolvedChatBlueprint resolvedBlueprint = await BlueprintEngine.ResolveChatAsync(Data, chat, rawCharacter, AppName, token).ConfigureAwait(false);
            Character? character = resolvedBlueprint.Character;
            var personaId = ChatLibrary.ResolvePersonaId(Data, chat, character, DefaultPersonaId);
            Persona? persona = personaId is null ? null : await Data.Personas.ReadAsync(personaId, token).ConfigureAwait(false);
            List<StoredDocument<Scenario>> orderedScenarios = ScenarioExecutor.Order((await Data.Scenarios.ListAsync(token).ConfigureAwait(false)).Items);

            var stale = false;
            var needsChatReload = false;

            await Context.Runtime.InvokeAsync(() =>
            {
                if (_openVersion != version || _generating)
                {
                    stale = true;
                    return;
                }

                _chat = chat;
                _chatEpoch = readEpoch;
                _stageHiddenByUser = false;
                ChatSeed = chat.Seed;
                _globalImageTags = settings.ImageTags;
                _character = character;
                CharacterName = resolvedBlueprint.CharacterName;
                _profileId = resolvedBlueprint.ProfileId;
                _blueprintMacros = resolvedBlueprint.Macros;
                _personaId = personaId;
                _persona = persona;
                OpenChatId = chatId;
                OpenCharacterId = chat.Character;
                ActivePersonaId = _personaId;
                ActiveProfileId = _profileId;
                ActiveBlueprintId = resolvedBlueprint.BlueprintId;
                ActiveWorldId = ResolveActiveWorldId();
                ChatBackground.Show(Pictures.ChatBackgroundOf(chatId));
                RefreshVisuals();
                EmptyFeed = new UIPhrase("chatai.chat.empty");
                needsChatReload = !HasChatSummary(chatId);

                if (!needsChatReload)
                    FollowChatImmediate(chat.Character, _profileId);

                Messages.Attach(() => _chat?.Messages ?? [], ItemOf, PrepareWindowIndexMap);
                ShowLastActions();
                RefreshLoadedStatistics();
                ApplyChatLists(orderedScenarios);
            }, token).ConfigureAwait(false);

            if (stale)
                return;

            if (needsChatReload)
                await ReloadChatsPanelAsync(token).ConfigureAwait(false);

            await Messages.LoadWindowAsync(new UIItemWindowRequest(UIItemAnchor.End, WindowSize), token).ConfigureAwait(false);

            var stillCurrent = false;

            await Context.Runtime.InvokeAsync(() =>
            {
                if (_openVersion != version)
                    return;

                stillCurrent = true;
                ChatLoadingVisibility = UIVisibility.Collapsed;
                FeedVisibility = UIVisibility.Visible;
            }, CancellationToken.None).ConfigureAwait(false);

            if (stillCurrent && settings.LastChat != chatId)
                await Data.WriteSettingsAsync(settings with { LastChat = chatId }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            try
            {
                await Context.Runtime.InvokeAsync(() =>
                {
                    if (ReferenceEquals(_openCts, cts))
                        _openCts = null;
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }

            _ = done.TrySetResult();
        }
    }

    protected override async Task OnCardChangedAsync(CancellationToken cancellationToken)
    {
        await RefreshOpenChatPresentationAsync(cancellationToken).ConfigureAwait(false);

        if (_knownScenarios.Count == 0)
            await ShowChatListsAsync(cancellationToken).ConfigureAwait(false);
        else
            await Context.Runtime.InvokeAsync(RefreshActorMenus, cancellationToken).ConfigureAwait(false);
    }

    protected override async Task OnExternalDataChangedAsync(DataChangeKind kind, CancellationToken cancellationToken)
    {
        if ((kind & (DataChangeKind.Settings | DataChangeKind.Cards | DataChangeKind.Chats)) != 0)
            await RefreshOpenChatPresentationAsync(cancellationToken).ConfigureAwait(false);

        if ((kind & (DataChangeKind.Settings | DataChangeKind.Cards | DataChangeKind.Scenarios)) != 0)
            await ShowChatListsAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshOpenChatPresentationAsync(CancellationToken cancellationToken)
    {
        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        Chat? snapshotChat = null;
        string? snapshotChatId = null;
        (long ClearEpoch, long ItemEpoch) snapshotEpoch = default;
        var generating = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            snapshotChat = _chat;
            snapshotChatId = OpenChatId;
            snapshotEpoch = _chatEpoch;
            generating = _generating;
        }, cancellationToken).ConfigureAwait(false);

        if (snapshotChat is not null && snapshotChatId is not null && (!Slug.IsValidId(snapshotChatId) || !Data.Chats.Exists(snapshotChatId)) && !generating)
        {
            await Context.Runtime.InvokeAsync(ResetOpenChatState, cancellationToken).ConfigureAwait(false);
            await Messages.LoadWindowAsync(new UIItemWindowRequest(UIItemAnchor.End, WindowSize), cancellationToken).ConfigureAwait(false);
            return;
        }

        (long ClearEpoch, long ItemEpoch) currentEpoch = snapshotChatId is not null && Slug.IsValidId(snapshotChatId) ? Data.Chats.EpochOf(snapshotChatId) : default;
        Chat? persisted = !generating && snapshotChat is not null && snapshotChatId is not null && Slug.IsValidId(snapshotChatId) && currentEpoch != snapshotEpoch
            ? await Chats.ReadAsync(snapshotChatId, cancellationToken).ConfigureAwait(false)
            : null;
        (long ClearEpoch, long ItemEpoch) persistedEpoch = persisted is not null && snapshotChatId is not null ? Data.Chats.EpochOf(snapshotChatId) : default;
        Chat? effectiveChat = persisted ?? snapshotChat;
        Character? rawCharacter = effectiveChat?.Character is string characterId && Slug.IsValidId(characterId) ? await Data.Characters.ReadAsync(characterId, cancellationToken).ConfigureAwait(false) : null;
        ResolvedChatBlueprint resolvedBlueprint = await BlueprintEngine.ResolveChatAsync(Data, effectiveChat, rawCharacter, AppName, cancellationToken).ConfigureAwait(false);
        Character? character = resolvedBlueprint.Character;
        var personaId = effectiveChat is null ? null : ChatLibrary.ResolvePersonaId(Data, effectiveChat, character, DefaultPersonaId);
        Persona? persona = personaId is null ? null : await Data.Personas.ReadAsync(personaId, cancellationToken).ConfigureAwait(false);
        var needsWindow = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            _globalImageTags = settings.ImageTags;
            BackgroundDim = Math.Clamp(settings.BackgroundDim, 0, 1);
            BackgroundBlur = Math.Clamp(settings.BackgroundBlur, 0, AppSettings.MaxBackgroundBlur);

            if (_chat is null)
            {
                var hadActiveActors = OpenCharacterId is not null || ActivePersonaId is not null || ActiveWorldId is not null || ActiveProfileId is not null;
                OpenCharacterId = null;
                ActivePersonaId = null;
                ActiveWorldId = null;
                ActiveProfileId = null;
                ActiveBlueprintId = null;
                RefreshVisuals();

                if (hadActiveActors)
                    ShowCards();

                return;
            }

            var previousOpenCharacterId = OpenCharacterId;
            var previousActivePersonaId = ActivePersonaId;
            var previousActiveWorldId = ActiveWorldId;
            var previousActiveProfileId = ActiveProfileId;
            var chatChanged = false;

            if (!_generating && persisted is not null && OpenChatId == snapshotChatId && ReferenceEquals(_chat, snapshotChat))
            {
                chatChanged = true;
                _chat = persisted;
                _chatEpoch = persistedEpoch;
                ChatSeed = _chat.Seed;
                ChatBackground.Show(Pictures.ChatBackgroundOf(OpenChatId));
            }
            else if (!_generating && OpenChatId is not null)
            {
                ChatBackground.Show(Pictures.ChatBackgroundOf(OpenChatId));
            }

            OpenCharacterId = _chat.Character;
            _character = character;
            CharacterName = resolvedBlueprint.CharacterName;
            _profileId = resolvedBlueprint.ProfileId;
            _blueprintMacros = resolvedBlueprint.Macros;
            _personaId = ChatLibrary.ResolvePersonaId(Data, _chat, _character, DefaultPersonaId);
            _persona = _personaId == personaId ? persona : _persona;
            ActivePersonaId = _personaId;
            ActiveProfileId = _profileId;
            ActiveBlueprintId = resolvedBlueprint.BlueprintId;
            ActiveWorldId = ResolveActiveWorldId();
            RefreshProfileExtra();
            RefreshVisuals();

            if (!string.Equals(previousOpenCharacterId, OpenCharacterId, StringComparison.Ordinal)
                || !string.Equals(previousActivePersonaId, ActivePersonaId, StringComparison.Ordinal)
                || !string.Equals(previousActiveWorldId, ActiveWorldId, StringComparison.Ordinal)
                || !string.Equals(previousActiveProfileId, ActiveProfileId, StringComparison.Ordinal))
            {
                ShowCards();
            }

            if (chatChanged)
                RefreshLoadedStatistics();

            needsWindow = !_generating && (chatChanged || (Messages.Items.Count == 0 && (_chat.Messages.Count > 0 || Messages.Live is not null)));
            RefreshMessageAuthors();
            ShowLastActions();
        }, cancellationToken).ConfigureAwait(false);

        if (needsWindow)
        {
            await Messages.LoadWindowAsync(new UIItemWindowRequest(UIItemAnchor.End, WindowSize), cancellationToken).ConfigureAwait(false);
            await Context.Runtime.InvokeAsync(RefreshMessageAuthors, cancellationToken).ConfigureAwait(false);
        }
    }

    private void RefreshMessageAuthors()
    {
        if (_chat is null || Messages.Items.Count == 0)
            return;

        Dictionary<string, int> indexById = ChatEditing.IndexMap(_chat.Messages);

        foreach (ChatMessageItem item in Messages.Items)
        {
            var isLive = ReferenceEquals(item, Messages.Live);

            if (!isLive && indexById.TryGetValue(item.Id, out var index))
            {
                ChatMessage current = _chat.Messages[index];
                ApplyAuthorPresentation(item, current.Role, current.IsNpc, NormalizeSpeaker(current.Speaker));

                if (item.EditorVisibility != UIVisibility.Visible && current.Greeting)
                    item.Text = ExpandMessageNames(current.Current.Text);
            }
            else
            {
                ApplyAuthorPresentation(item, item.Role, item.Npc, item.Speaker, isLive);
            }
        }
    }

    private static string? NormalizeSpeaker(string? speaker)
        => string.IsNullOrWhiteSpace(speaker) ? null : speaker.Trim();

    private void ApplyAuthorPresentation(ChatMessageItem item, MessageRole role, bool npc, string? speaker, bool live = false)
    {
        var isNpc = role == MessageRole.Character && npc;

        item.Role = role;
        item.Npc = isNpc;
        item.Speaker = isNpc ? speaker : null;
        item.Author = AuthorOf(role, isNpc, speaker);
        item.Avatar = AvatarOf(role, isNpc);
        item.ActorAvatarVisibility = role != MessageRole.System && !isNpc ? UIVisibility.Visible : UIVisibility.Collapsed;
        item.SceneAvatarVisibility = role == MessageRole.System ? UIVisibility.Visible : UIVisibility.Collapsed;
        item.NpcAvatarVisibility = isNpc ? UIVisibility.Visible : UIVisibility.Collapsed;
        item.CanOpenAuthor = !live && HasAuthorCard(role, isNpc);
    }

    private string ExpandMessageNames(string text)
        => Macros.RenderText(text, CharacterName, UserName, _blueprintMacros);

    private string AuthorOf(MessageRole role, bool npc = false, string? speaker = null)
        => role switch
        {
            MessageRole.User => UserName,
            MessageRole.System => Context.Translate("chatai.chat.scene") ?? "Scene",
            MessageRole.Character when npc => !string.IsNullOrWhiteSpace(speaker) ? speaker : (Context.Translate("chatai.chat.npc") ?? "Side character"),
            _ => CharacterName
        };

    private string? AvatarOf(MessageRole role, bool npc = false)
        => role switch
        {
            MessageRole.Character when !npc => ActiveCharacterAvatar(),
            MessageRole.User => Pictures.PersonaThumbnailOf(_personaId),
            _ => null
        };

    private string? ActiveCharacterAvatar()
        => Pictures.ProfileThumbnailOf(_profileId) ?? Pictures.CharacterThumbnailOf(_chat?.Character);

    private string? ResolveActiveWorldId()
    {
        foreach (var id in (string?[])[_character?.World, _persona?.World])
        {
            if (id is not null && KnownWorlds.Any(stored => stored.Id == id))
                return id;
        }

        return null;
    }

    private bool HasAuthorCard(MessageRole role, bool npc = false)
        => role switch
        {
            MessageRole.Character when !npc => _character is not null || _profileId is not null,
            MessageRole.User => _persona is not null,
            _ => false
        };

    protected override async Task<UICommandResult> OnPanelCardDeletedAsync(string list, string cardId, CancellationToken cancellationToken)
    {
        if (((list == CharactersList && _chat?.Character == cardId) || (list == ProfilesList && _profileId == cardId)) && !_generating)
            await ClearOpenChatAsync(cancellationToken).ConfigureAwait(false);

        await ShowChatListsAsync(cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok();
    }

    protected override Task OnPanelChatRenamedAsync(string chatId, string? title, CancellationToken cancellationToken)
    {
        if (_chat is not null && OpenChatId == chatId && !_generating)
            _chat = _chat with { Title = title };

        return Task.CompletedTask;
    }

    protected override async Task<UICommandResult> OnPanelChatDeletedAsync(string chatId, CancellationToken cancellationToken)
    {
        if (chatId != OpenChatId || _generating)
            return UICommandResult.Ok();

        if (ChatEntries.Count > 0 && await OpenAsync(ChatEntries[0].Id, cancellationToken).ConfigureAwait(false))
            return UICommandResult.Ok([new PushAddressEffect(new Dictionary<string, object?> { [AppRoutes.ChatParameter] = ChatEntries[0].Id })]);

        await ClearOpenChatAsync(cancellationToken).ConfigureAwait(false);
        await ShowChatListsAsync(cancellationToken).ConfigureAwait(false);

        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);

        if (settings.LastChat == chatId)
            await Data.WriteSettingsAsync(settings with { LastChat = null }, cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok([new PushAddressEffect(new Dictionary<string, object?>())]);
    }

    private async Task ClearOpenChatAsync(CancellationToken cancellationToken)
    {
        ResetOpenChatState();
        await Messages.LoadWindowAsync(new UIItemWindowRequest(UIItemAnchor.End, WindowSize), cancellationToken).ConfigureAwait(false);
    }

    private void ResetOpenChatState()
    {
        _ = CancelPendingOpen();
        ChatLoadingVisibility = UIVisibility.Collapsed;
        FeedVisibility = UIVisibility.Visible;
        _chat = null;
        _chatEpoch = default;
        _character = null;
        CharacterName = AppName;
        _profileId = null;
        _blueprintMacros = FrozenDictionary<string, string>.Empty;
        _persona = null;
        _personaId = null;
        OpenCharacterId = null;
        ActivePersonaId = null;
        ActiveWorldId = null;
        ActiveProfileId = null;
        ActiveBlueprintId = null;
        _editingId = null;
        _editingNew = false;
        _liveKind = null;
        _askedId = null;
        _editingRecordId = null;
        _refreshingRecordId = null;
        _streamingRecords.Clear();
        _infoMessageId = null;
        _draftGenerationId = null;
        _draftContinuations.Clear();
        _stageHiddenByUser = false;
        ChatSeed = null;
        OpenChatId = null;
        ChatBackground.Show(null);
        EmptyFeed = new UIPhrase("chatai.chat.none");
        RefreshVisuals();
        ShowCards();
        Messages.Attach(static () => [], ItemOf);
        ShowLastActions();
        RefreshLoadedStatistics();
    }

    private async Task<bool> OpenAsync(string chatId, CancellationToken cancellationToken)
    {
        _ = CancelPendingOpen();
        ChatLoadingVisibility = UIVisibility.Collapsed;
        FeedVisibility = UIVisibility.Visible;

        if (await Chats.ReadAsync(chatId, cancellationToken).ConfigureAwait(false) is not Chat chat)
            return false;

        _chat = chat;
        _chatEpoch = Data.Chats.EpochOf(chatId);
        _editingId = null;
        _editingNew = false;
        _liveKind = null;
        _askedId = null;
        _editingRecordId = null;
        _refreshingRecordId = null;
        _streamingRecords.Clear();
        _infoMessageId = null;
        _draftGenerationId = null;
        _draftContinuations.Clear();
        _stageHiddenByUser = false;
        ChatSeed = chat.Seed;
        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        _globalImageTags = settings.ImageTags;

        Character? rawCharacter = chat.Character is string characterId && Slug.IsValidId(characterId) ? await Data.Characters.ReadAsync(characterId, cancellationToken).ConfigureAwait(false) : null;
        ResolvedChatBlueprint resolvedBlueprint = await BlueprintEngine.ResolveChatAsync(Data, chat, rawCharacter, AppName, cancellationToken).ConfigureAwait(false);
        _character = resolvedBlueprint.Character;
        CharacterName = resolvedBlueprint.CharacterName;
        _profileId = resolvedBlueprint.ProfileId;
        _blueprintMacros = resolvedBlueprint.Macros;
        _personaId = ChatLibrary.ResolvePersonaId(Data, chat, _character, DefaultPersonaId);
        OpenChatId = chatId;
        ActivePersonaId = _personaId;
        ActiveProfileId = _profileId;
        ActiveBlueprintId = resolvedBlueprint.BlueprintId;
        ChatBackground.Show(Pictures.ChatBackgroundOf(chatId));
        RefreshVisuals();
        _persona = _personaId is null ? null : await Data.Personas.ReadAsync(_personaId, cancellationToken).ConfigureAwait(false);
        ActiveWorldId = ResolveActiveWorldId();
        await FollowChatAsync(chatId, chat.Character, _profileId, cancellationToken).ConfigureAwait(false);
        EmptyFeed = new UIPhrase("chatai.chat.empty");

        Messages.Attach(() => _chat?.Messages ?? [], ItemOf, PrepareWindowIndexMap);
        await Messages.LoadWindowAsync(new UIItemWindowRequest(UIItemAnchor.End, WindowSize), cancellationToken).ConfigureAwait(false);
        ShowLastActions();
        RefreshLoadedStatistics();
        await ShowChatListsAsync(cancellationToken).ConfigureAwait(false);

        if (settings.LastChat != chatId)
            await Data.WriteSettingsAsync(settings with { LastChat = chatId }, cancellationToken).ConfigureAwait(false);

        return true;
    }

    private Dictionary<string, int>? PrepareWindowIndexMap()
        => _chat is { Records.Count: > 0 } chat ? ChatEditing.IndexMap(chat.Messages) : null;

    private ChatMessageItem ItemOf(ChatMessage message)
        => ItemOf(message, precomputedIndexMap: null);

    private ChatMessageItem ItemOf(ChatMessage message, Dictionary<string, int>? precomputedIndexMap)
    {
        ChatMessageItem item = RowOf(message.Id, message.Role, IsGreeting(message.Id), message.IsNpc, NormalizeSpeaker(message.Speaker));

        Show(item, message, precomputedIndexMap);

        return item;
    }

    private ChatMessageItem RowOf(string id, MessageRole role, bool greeting, bool npc = false, string? speaker = null)
    {
        ChatMessageItem item = new() { Id = id };

        ApplyAuthorPresentation(item, role, npc, speaker);
        PopulateActions(item.Actions, role, greeting);

        return item;
    }

    private static void PopulateActions(RecursiveCollection<MenuItem> actions, MessageRole role, bool greeting)
    {
        actions.Clear();

        if (role == MessageRole.Character && !greeting)
            actions.Add(Entry(RefreshAction, AppIcons.Regenerate, "chatai.chat.regenerate"));

        if (role == MessageRole.Character || greeting)
        {
            actions.Add(Entry(VariantAction, AppIcons.Variant, "chatai.chat.variant"));
            actions.Add(new MenuItem { Id = "message-history-separator", Kind = UIMenuItemKind.Separator });
        }

        actions.Add(new MenuItem { Id = BranchAction, Title = "chatai.chat.branch", Icon = AppIcons.Outline(AppIcons.Branch), Enabled = false });

        if (role == MessageRole.Character && !greeting)
            actions.Add(new MenuItem { Id = InfoAction, Title = "chatai.chat.info", Icon = AppIcons.Outline(AppIcons.Info), Enabled = false });

        actions.Add(new MenuItem { Id = "message-delete-separator", Kind = UIMenuItemKind.Separator });
        actions.Add(new MenuItem
        {
            Id = DeleteFromAction,
            Title = "chatai.chat.delete-from",
            Icon = AppIcons.Outline(AppIcons.DeleteFrom),
            TitleColor = UIThemeColor.Danger,
            IconColor = UIThemeColor.Danger,
            Enabled = false
        });
        actions.Add(UIMenuItems.Delete(DeleteAction));
    }

    private bool IsGreeting(string messageId)
        => _chat is { Messages.Count: > 0 } chat && chat.Messages[0].Id == messageId && ChatEditing.IsRootGreeting(chat.Messages[0]);

    private void Show(ChatMessageItem item, ChatMessage message, Dictionary<string, int>? precomputedIndexMap = null)
    {
        var npc = message.IsNpc;
        var speaker = NormalizeSpeaker(message.Speaker);

        if (item.Role != message.Role || item.Npc != npc || !string.Equals(item.Speaker, speaker, StringComparison.Ordinal))
        {
            var roleChanged = item.Role != message.Role;
            ApplyAuthorPresentation(item, message.Role, npc, speaker);

            if (roleChanged)
                PopulateActions(item.Actions, message.Role, IsGreeting(message.Id));
        }
        else
        {
            item.CanOpenAuthor = HasAuthorCard(message.Role, npc);
        }

        var expandedText = message.Greeting ? ExpandMessageNames(message.Current.Text) : message.Current.Text;
        MessageGenerationSummary? generation = _chat is null ? null : ChatStatistics.ForVariant(message.Current, _chat.Generations);
        var tokens = generation is { ReplyTokens: > 0 } ? generation.ReplyTokens : ApproximateTokenCounter.Estimate(expandedText);
        TokenCounts counts = generation is { ReplyTokens: > 0 } ? generation.Counts : TokenCounts.Approximate;

        item.Text = expandedText;

        if (!_generating && _editingId == message.Id)
        {
            item.ShowEditor(item.EditorVisibility == UIVisibility.Visible ? item.EditDraft : (_editingNew ? string.Empty : message.Current.Text));
        }
        else
        {
            if (item.EditorVisibility == UIVisibility.Visible)
                item.ShowEditor(null);

            item.ShowLoading(false);
            item.ToolsVisibility = UIVisibility.Visible;
        }

        item.ShowThought(message.Current.Thought, _hideThoughts, thinking: false);
        item.TokenCount = tokens > 0 ? tokens.ToString(CultureInfo.InvariantCulture) : string.Empty;
        item.TokenCountTooltip = tokens > 0 ? UIPhrase.Of("chatai.chat.tokens.tooltip", ("count", tokens), ("counts", ShortCountsPhrase(counts))) : null;
        item.TokenCountVisibility = tokens > 0 ? UIVisibility.Visible : UIVisibility.Collapsed;
        ApplySwipeState(item, message);

        var hasFollowing = _chat is { Messages.Count: > 1 } chat && chat.Messages[^1].Id != message.Id;
        SyncFollowingActions(item, hasFollowing);

        var hasInfo = generation is not null;

        if (item.Actions.TryGet(InfoAction, out MenuItem? info))
            info.Enabled = hasInfo;
        else if (hasInfo)
            InsertBeforeSeparator(item.Actions, "message-delete-separator", Entry(InfoAction, AppIcons.Info, "chatai.chat.info"));

        SyncRecords(item, precomputedIndexMap);
    }

    private static void ApplySwipeState(ChatMessageItem item, ChatMessage message)
    {
        var chosen = Math.Clamp(message.Chosen, 0, Math.Max(0, message.Variants.Count - 1));
        var label = string.Create(CultureInfo.InvariantCulture, $"{chosen + 1}/{message.Variants.Count}");

        item.ShowVariants(label, message.Variants.Count > 1, chosen > 0, chosen < message.Variants.Count - 1);
    }

    private static void SyncFollowingActions(ChatMessageItem item, bool hasFollowing)
    {
        if (item.Actions.TryGet(BranchAction, out MenuItem? branch))
            branch.Enabled = hasFollowing;

        if (item.Actions.TryGet(DeleteFromAction, out MenuItem? deleteFrom))
            deleteFrom.Enabled = hasFollowing;
    }

    private static void InsertBeforeSeparator(RecursiveCollection<MenuItem> actions, string separatorId, MenuItem item)
    {
        for (var i = 0; i < actions.Count; i++)
        {
            if (actions[i].Id == separatorId)
            {
                actions.Insert(i, item);
                return;
            }
        }

        actions.Add(item);
    }

    private void ShowLastActions()
    {
        ChatMessage? last = _generating || _chat is null || _chat.Messages.Count == 0 ? null : _chat.Messages[^1];
        var reply = last?.Role == MessageRole.Character;
        var greeting = reply && IsGreeting(last!.Id);
        var canRunScenario = !_generating && _chat is not null;

        foreach (MenuItem entry in Extras)
        {
            entry.Enabled = entry.Id switch
            {
                RefreshAction or ContinueAction => reply && !greeting,
                VariantAction => reply,
                ImpersonateAction => canRunScenario,
                PersonaAction => !_generating && _chat is not null && entry.Items.Count > 1,
                ProfileAction => !_generating && HasActiveChatProfile(),
                NoteAction => !_generating && _chat is not null,
                StatisticsAction or PromptAction => _chat is not null,
                StageAction => _hasActiveStage,
                ScenariosAction => !_generating,
                _ => entry.Id.StartsWith(PinnedScenarioPrefix, StringComparison.Ordinal) ? canRunScenario : entry.Enabled
            };
        }

        RefreshScenarioMenuEnabled();
        UpdateSendButtons();
    }

    private void UpdateSendButtons()
    {
        var canSendEmpty = !_generating && _chat is { Messages.Count: > 0 } && _chat.Messages[^1].Role is MessageRole.User or MessageRole.System;

        SendDraftVisibility = !_generating && !canSendEmpty ? UIVisibility.Visible : UIVisibility.Collapsed;
        SendEmptyVisibility = !_generating && canSendEmpty ? UIVisibility.Visible : UIVisibility.Collapsed;
        StopVisibility = _generating ? UIVisibility.Visible : UIVisibility.Collapsed;
    }

    [UICommand]
    public async Task<UICommandResult> SendOrStopAsync(CancellationToken cancellationToken)
    {
        var generating = false;

        await Context.Runtime.InvokeAsync(() => generating = _generating, cancellationToken).ConfigureAwait(false);

        if (!generating)
            return await SendAsync(cancellationToken).ConfigureAwait(false);

        await StopAsync(cancellationToken).ConfigureAwait(false);
        return UICommandResult.Ok();
    }

    [UICommand]
    public async Task<UICommandResult> SendAsync(CancellationToken cancellationToken)
    {
        (ActiveProfile? profile, UICommandResult? refusal) = await ReplyProfileAsync(cancellationToken).ConfigureAwait(false);

        if (profile is null)
            return refusal!;

        List<StoredDocument<Scenario>> beforeSend = await CandidatesForAsync(ScenarioTriggerKind.BeforeSend, cancellationToken).ConfigureAwait(false);
        BeforeSendJob? beforeJob = null;
        ReplyJob? job = null;
        var busy = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (_generating || _chat is null || OpenChatId is not string chatId)
                return;

            var text = Draft.Trim();

            // Sending an empty draft when the last turn is already the user's or a scene prompt asks the character to answer it.
            if (text.Length == 0)
            {
                if (_chat.Messages.Count == 0 || _chat.Messages[^1].Role is not (MessageRole.User or MessageRole.System))
                    return;

                job = AppendDraftMessagesAndBeginReply(profile, chatId, []);
                return;
            }

            ChatParsedDraft parsed = ChatComposer.ParseDraft(text);

            if (parsed.Segments.Count == 0)
            {
                if (!parsed.NpcReply || _chat.Messages.Count == 0)
                    return;

                Draft = string.Empty;
                _draftGenerationId = null;
                _draftContinuations.Clear();
                job = AppendDraftMessagesAndBeginReply(profile, chatId, [], npcReply: true, replySpeaker: parsed.ReplySpeaker);
                return;
            }

            if (beforeSend.Count > 0)
            {
                beforeJob = BeginBeforeSend(profile, chatId, beforeSend, parsed.CleanDraft, parsed.NpcReply, parsed.ReplySpeaker);
                return;
            }

            job = AppendDraftMessagesAndBeginReply(profile, chatId, parsed.Segments, npcReply: parsed.NpcReply, replySpeaker: parsed.ReplySpeaker);
        }, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (beforeJob is not null)
        {
            Context.Runtime.Start(lifetime => SendAfterScenariosAsync(beforeJob, lifetime));
            return UICommandResult.Ok();
        }

        if (job is null)
            return UICommandResult.Ok();

        Context.Runtime.Start(lifetime => GenerateAsync(job, lifetime));

        return UICommandResult.Ok();
    }

    private async Task<(ActiveProfile? Profile, UICommandResult? Refusal)> ReplyProfileAsync(CancellationToken cancellationToken)
    {
        if (OpenChatId is null)
            return (null, Notify("chatai.chat.none", UIColorStyle.Info));

        if (await Profiles.LoadActiveAsync(Data, cancellationToken).ConfigureAwait(false) is not ActiveProfile profile || profile.Connection.Address is null)
            return (null, Notify("chatai.connection.none", UIColorStyle.Warning));

        if (profile.Capabilities.RequiresModel && string.IsNullOrWhiteSpace(profile.Connection.Model))
            return (null, Notify("chatai.connection.no-model", UIColorStyle.Warning));

        return (profile, null);
    }

    private BeforeSendJob BeginBeforeSend(ActiveProfile profile, string chatId, IReadOnlyList<StoredDocument<Scenario>> scenarios, string cleanDraft, bool npcReply, string? replySpeaker)
    {
        var rawDraft = Draft;
        var initialDraftGen = _draftGenerationId;
        IReadOnlyList<string> initialContinuations = _draftContinuations.Count > 0 ? [.. _draftContinuations] : [];

        Draft = string.Empty;
        _draftGenerationId = null;
        _draftContinuations.Clear();
        EnterGeneratingState(_chat!);

        return new BeforeSendJob(profile, chatId, scenarios, cleanDraft, rawDraft, initialDraftGen, initialContinuations, npcReply, replySpeaker);
    }

    private void EnterGeneratingState(Chat baselineChat)
    {
        _generating = true;
        MessageToolsEnabled = false;
        RecordActionsVisibility = UIVisibility.Collapsed;

        if (OpenChatId is string chatId)
            Activity.SetActive(this, chatId, OpenCharacterId, _personaId, _profileId);

        CaptureHiddenBackupRecords(baselineChat);
        CloseOpenEditors();
        SyncLiveMessage();
        ShowSendButton(stops: true);
        ShowLastActions();
    }

    private void CloseOpenEditors()
    {
        if (_editingId is string messageId)
        {
            var wasEditingNew = _editingNew;
            ChatMessageItem? edited = Messages.Held(messageId);
            edited?.ShowEditor(null);
            _editingId = null;
            _editingNew = false;

            if (wasEditingNew && edited is not null)
                SyncRecords(edited);
        }

        CloseOpenRecordEditor();
        _askedId = null;
    }

    private void SyncLiveMessage()
    {
        if (Messages.Live is not ChatMessageItem item)
            return;

        item.CanOpenAuthor = false;
        item.ToolsVisibility = UIVisibility.Visible;
        SyncFollowingActions(item, hasFollowing: false);

        if (_chat is not null && IndexOf(item.Id) is >= 0 and var at)
        {
            ChatMessage liveMessage = _chat.Messages[at];
            var total = _liveKind == ReplyKind.Variant ? liveMessage.Variants.Count + 1 : liveMessage.Variants.Count;
            var currentIndex = _liveKind == ReplyKind.Variant ? total : Math.Clamp(liveMessage.Chosen, 0, Math.Max(0, liveMessage.Variants.Count - 1)) + 1;
            item.ShowVariants(string.Create(CultureInfo.InvariantCulture, $"{currentIndex}/{total}"), total > 1, hasPrevious: false, hasNext: false);
        }
        else
        {
            item.ShowVariants(string.Empty, hasVariants: false, hasPrevious: false, hasNext: false);
        }

        if (_liveKind is ReplyKind.Variant or ReplyKind.Remake or ReplyKind.Continuation && (_chat?.Records.Count > 0 || item.Records.Count > 0))
            SyncRecords(item);
    }

    private void RefreshRealizedMessages()
    {
        if (Messages.Items.Count == 0)
            return;

        Dictionary<string, int>? indexById = _chat is null ? null : ChatEditing.IndexMap(_chat.Messages);

        foreach (ChatMessageItem item in Messages.Items)
        {
            if (ReferenceEquals(item, Messages.Live))
            {
                SyncLiveMessage();
                continue;
            }

            item.CanOpenAuthor = HasAuthorCard(item.Role, item.Npc);
            item.ToolsVisibility = _editingId == item.Id ? UIVisibility.Collapsed : UIVisibility.Visible;

            var index = indexById is not null && indexById.TryGetValue(item.Id, out var found) ? found : -1;
            SyncFollowingActions(item, index >= 0 && index < _chat!.Messages.Count - 1);

            if (index >= 0)
                ApplySwipeState(item, _chat!.Messages[index]);
        }
    }

    private void ShowSendButton(bool stops)
    {
        UIStandardAction action = stops ? UIStandardAction.Stop : UIStandardAction.Send;

        SendIcon = action.Icon;
        SendTooltip = new UIPhrase(action.Title);
        UpdateSendButtons();
    }

    private ReplyJob AppendDraftMessagesAndBeginReply(ActiveProfile profile, string chatId, IReadOnlyList<ChatDraftSegment> segments, int? beforeSendGenerationStart = null, bool npcReply = false, string? replySpeaker = null)
    {
        Chat preTurnChat = _chat!;
        var previousTailId = preTurnChat.Messages.Count > 0 ? preTurnChat.Messages[^1].Id : null;
        ChatMessageItem reply = RowOf(ChatLibrary.NewMessageId(), MessageRole.Character, greeting: false, npc: npcReply, speaker: replySpeaker);
        var scrolledUp = Messages.HasMoreAfter;

        if (segments.Count > 0)
        {
            var draftGeneration = _draftGenerationId;
            IReadOnlyList<string>? draftContinuations = _draftContinuations.Count > 0 ? [.. _draftContinuations] : null;
            var generationTargetIndex = segments.Count - 1;

            for (var i = segments.Count - 1; i >= 0; i--)
            {
                if (segments[i].Role == MessageRole.User)
                {
                    generationTargetIndex = i;
                    break;
                }
            }

            Chat updated = _chat!;
            List<ChatMessage> added = [with(segments.Count)];

            for (var i = 0; i < segments.Count; i++)
            {
                var attachGeneration = i == generationTargetIndex;
                ChatMessage message = new()
                {
                    Id = ChatLibrary.NewMessageId(),
                    Role = segments[i].Role,
                    Variants =
                    [
                        new MessageVariant
                        {
                            Text = segments[i].Text,
                            Generation = attachGeneration ? draftGeneration : null,
                            Continuations = attachGeneration ? draftContinuations : null
                        }
                    ],
                    At = DateTimeOffset.UtcNow
                };

                updated = ChatEditing.Append(updated, message, null, updated.Seed);
                added.Add(message);
            }

            if (beforeSendGenerationStart is int genStart && genStart < updated.Generations.Count)
                updated = StampAnchorOnNewGenerations(updated, genStart, added[^1].Id);

            _chat = updated;
            Draft = string.Empty;
            _draftGenerationId = null;
            _draftContinuations.Clear();

            if (previousTailId is not null && Messages.Held(previousTailId) is ChatMessageItem previousTail)
                SyncFollowingActions(previousTail, hasFollowing: true);

            Dictionary<string, int>? indexById = PrepareWindowIndexMap();

            for (var i = 0; i < added.Count; i++)
                Messages.Add(ItemOf(added[i], indexById));

            ShowLastWords(chatId, added[^1].Current.Text, bumpToTop: true, lastIsGreeting: false);
        }

        Messages.Add(reply);
        ReplyJob job = BeginReply(profile, chatId, preTurnChat, ReplyKind.Message, reply, _chat!.Messages, null, persistInitialChat: !ReferenceEquals(_chat, preTurnChat), npc: npcReply, replySpeaker: replySpeaker);

        if (scrolledUp)
            Messages.Reread();

        return job;
    }

    private static Chat StampAnchorOnNewGenerations(Chat chat, int startIndex, string anchorMessageId)
    {
        List<GenerationRecord> generations = [.. chat.Generations];

        for (var i = Math.Max(0, startIndex); i < generations.Count; i++)
            generations[i] = generations[i] with { AnchorMessage = anchorMessageId };

        return chat with { Generations = generations };
    }

    private ReplyJob BeginReply(ActiveProfile profile, string chatId, Chat preTurnChat, ReplyKind kind, ChatMessageItem item, IReadOnlyList<ChatMessage> history, string? continued, bool persistInitialChat, bool npc = false, string? replySpeaker = null)
    {
        _liveKind = kind;
        Messages.Live = item;
        item.ShowLoading(kind != ReplyKind.Continuation);
        EnterGeneratingState(preTurnChat);

        return new ReplyJob(profile, chatId, _chat!, preTurnChat, kind, item, history, continued, persistInitialChat, npc, replySpeaker);
    }

    private async Task SendAfterScenariosAsync(BeforeSendJob beforeJob, CancellationToken lifetime)
    {
        using IDisposable originScope = TrackWriteOrigin();
        ReplyJob? replyJob = null;
        Chat? startChat = null;
        Chat? uncommittedBatchChat = null;

        try
        {
            using CancellationTokenSource generation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);

            await Context.Runtime.InvokeAsync(() =>
            {
                _generation = generation;
                startChat = _chat;

                if (startChat is null)
                    RestoreDraft(beforeJob.RawDraft, beforeJob.InitialDraftGenerationId, beforeJob.InitialContinuations);
            }, lifetime).ConfigureAwait(false);

            if (startChat is null)
            {
                if (!lifetime.IsCancellationRequested)
                    await ReleaseGenerationAsync().ConfigureAwait(false);

                return;
            }

            ScenarioBatchResult batch = await RunBeforeSendBatchAsync(beforeJob, startChat, generation.Token).ConfigureAwait(false);

            if (!batch.AllSucceeded || generation.IsCancellationRequested)
            {
                if (!lifetime.IsCancellationRequested)
                    await ReleaseGenerationAsync().ConfigureAwait(false);

                return;
            }

            var startGenerations = startChat.Generations.Count;

            await Context.Runtime.InvokeAsync(() =>
            {
                _generation = null;

                if (_chat is null || OpenChatId != beforeJob.ChatId)
                    return;

                ApplyCommittedBeforeSendBatch(batch);

                ChatParsedDraft finalParsed = ChatComposer.ParseDraft(batch.FinalDraft.Trim());
                var npcReply = finalParsed.NpcReply || beforeJob.NpcReply;
                var replySpeaker = finalParsed.ReplySpeaker ?? beforeJob.ReplySpeaker;

                if (finalParsed.Segments.Count == 0 && (!npcReply || _chat.Messages.Count == 0))
                {
                    _draftGenerationId = null;
                    _draftContinuations.Clear();
                    uncommittedBatchChat = !ReferenceEquals(batch.Chat, startChat) ? batch.Chat : null;
                }
                else
                {
                    if (finalParsed.Segments.Count == 0)
                    {
                        Draft = string.Empty;
                        _draftGenerationId = null;
                        _draftContinuations.Clear();
                    }

                    replyJob = AppendDraftMessagesAndBeginReply(beforeJob.Profile, beforeJob.ChatId, finalParsed.Segments, startGenerations, npcReply, replySpeaker);
                }

                RefreshVisuals();
                RefreshRealizedRecords();
                RefreshLoadedStatistics();
            }, lifetime).ConfigureAwait(false);
        }
        finally
        {
            if (lifetime.IsCancellationRequested)
                await _activeGenerations.AbortAllAsync(exception => Context.Logger.LogBackendFailure(exception), CancellationToken.None).ConfigureAwait(false);
        }

        if (replyJob is null)
        {
            if (uncommittedBatchChat is not null && Data.Chats.Exists(beforeJob.ChatId))
                _ = await TryWriteChatAsync(beforeJob.ChatId, uncommittedBatchChat, CancellationToken.None).ConfigureAwait(false);

            if (!lifetime.IsCancellationRequested)
                await ReleaseGenerationAsync().ConfigureAwait(false);

            return;
        }

        await GenerateAsync(replyJob, lifetime).ConfigureAwait(false);
    }

    private async Task<bool> TryWriteChatAsync(string chatId, Chat chat, CancellationToken cancellationToken)
    {
        try
        {
            await WriteChatAsync(chatId, chat, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Context.Logger.LogChatSaveFailure(chatId, exception);
            UIPhrase failureToast = UIPhrase.Of("chatai.chat.save-failed", ("error", exception.Message));
            await Context.SendEffectsToAllAsync([new ShowNotificationEffect(failureToast, UIColorStyle.Danger)], CancellationToken.None).ConfigureAwait(false);
            return false;
        }
    }

    private async Task WriteChatAsync(string chatId, Chat chat, CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        await Chats.WriteAsync(chatId, chat, cancellationToken).ConfigureAwait(false);
        (long ClearEpoch, long ItemEpoch) writtenEpoch = Data.Chats.EpochOf(chatId);

        await Context.Runtime.InvokeAsync(() =>
        {
            if (OpenChatId == chatId && ReferenceEquals(_chat, chat))
                _chatEpoch = writtenEpoch;
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task GenerateAsync(ReplyJob job, CancellationToken lifetime)
    {
        using IDisposable originScope = TrackWriteOrigin();
        using CancellationTokenSource generation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        ActiveProfile profile = job.Profile;
        ModelClients clients = Context.Services.GetRequiredService<ModelClients>();
        Uri address = profile.Connection.Address!;
        IChatBackend? backend = null;
        var genKey = "chatai-" + ChatLibrary.NewMessageId();
        var continuing = job.Kind == ReplyKind.Continuation;
        var customSpeaker = job.Npc && !string.IsNullOrEmpty(job.ReplySpeaker) && !string.Equals(job.ReplySpeaker, CharacterName, StringComparison.Ordinal);
        var expectedSpeaker = continuing ? null : (job.Npc ? job.ReplySpeaker : CharacterName);
        ReplyReader reader = new(
            profile.EffectiveThoughtFormat(continuing),
            expectedSpeaker,
            !continuing && profile.EffectiveFormat?.OpensWithSpeaker(expectedSpeaker, profile.Prompt.IncludeNames, customSpeaker) == true
        );
        var before = job.Continued ?? string.Empty;
        DateTimeOffset started = DateTimeOffset.UtcNow;
        Stopwatch clock = new();
        double? promptSeconds = null;
        var streaming = false;
        var stopped = false;
        var backendFailed = false;
        SeedChoice seed = Seeds.Pick(profile.Samplers.Seed, job.Chat.Seed, regenerate: job.Kind != ReplyKind.Message);
        BuiltPrompt? prompt = null;
        string? model = null;
        var contextLength = 0;
        StringBuilder sent = new();
        TokenUsage? streamUsage = null;
        IDisposable? serverSlot = null;

        try
        {
            await Context.Runtime.InvokeAsync(() => _generation = generation, lifetime).ConfigureAwait(false);

            if (job.PersistInitialChat && Data.Chats.Exists(job.ChatId) && !await TryWriteChatAsync(job.ChatId, job.Chat, CancellationToken.None).ConfigureAwait(false))
            {
                backendFailed = true;
                return;
            }

            if (job.Kind == ReplyKind.Message)
            {
                List<StoredDocument<Scenario>> beforeReply = await CandidatesForAsync(ScenarioTriggerKind.BeforeReply, generation.Token).ConfigureAwait(false);
                var tailMessageId = job.Chat.Messages.Count > 0 ? job.Chat.Messages[^1].Id : null;

                if (tailMessageId is not null)
                    _ = beforeReply.RemoveAll(candidate => ChatRecords.HasScenarioOutputAt(job.Chat, candidate.Id, tailMessageId));

                if (beforeReply.Count > 0)
                {
                    ScenarioBatchResult beforeResult = await RunScenarioBatchOnOpenChatAsync(job.ChatId, job.Chat, beforeReply, bypassGates: false, commitImmediately: true, job.PreTurnChat, generation.Token).ConfigureAwait(false);
                    generation.Token.ThrowIfCancellationRequested();

                    if (!beforeResult.AllSucceeded)
                    {
                        backendFailed = true;
                        return;
                    }

                    job = job with { Chat = beforeResult.Chat, History = beforeResult.Chat.Messages };
                }
            }

            backend = await clients.ForAsync(profile.Connection, generation.Token).ConfigureAwait(false);
            serverSlot = await clients.AcquireSlotAsync(profile.Connection, generation.Token).ConfigureAwait(false);
            ResolvedContext context = await clients.ResolveContextAsync(profile.Connection, backend, generation.Token).ConfigureAwait(false);

            if (context.ServerAway)
                throw new HttpRequestException("The model server did not answer for its context.");

            contextLength = context.Length;
            model = await clients.ResolveModelNameAsync(profile.Connection, backend, generation.Token).ConfigureAwait(false);

            if (model is not null)
                await ShowConnectedModelAsync(address, model, context.FromServer ? context.Length : null, lifetime).ConfigureAwait(false);

            prompt = await BuildPromptAsync(job, context.Length, backend, model, generation.Token).ConfigureAwait(false);
            Context.Logger.LogPrompt(prompt.Tokens, prompt.Counts, context.Length, prompt.MessagesSent, job.History.Count);
            BackendGenerateRequest request = new()
            {
                Model = model,
                Prompt = prompt,
                Samplers = profile.Samplers,
                ContextLength = context.Length,
                Seed = seed.Seed,
                StopSequences = profile.EffectiveFormat?.AllStopSequences() ?? [],
                ExtendedSamplers = profile.Connection.ExtendedSamplers,
                Thinking = profile.ResolveThinking(continuing),
                AbortKey = genKey
            };

            using IDisposable tracked = _activeGenerations.Track(backend, genKey);
            generation.Token.ThrowIfCancellationRequested();

            started = DateTimeOffset.UtcNow;
            clock.Start();
            streaming = true;

            await foreach (BackendDelta delta in backend.StreamAsync(request, generation.Token).ConfigureAwait(false))
            {
                if (delta.Usage is TokenUsage reportedUsage)
                    streamUsage = reportedUsage;

                var changed = false;

                if (!string.IsNullOrEmpty(delta.Thought))
                {
                    promptSeconds ??= clock.Elapsed.TotalSeconds;
                    changed |= reader.AppendThought(delta.Thought);
                }

                if (!string.IsNullOrEmpty(delta.Text))
                {
                    promptSeconds ??= clock.Elapsed.TotalSeconds;
                    _ = sent.Append(delta.Text);
                    changed |= reader.Append(delta.Text);
                }

                if (!changed)
                    continue;

                await Context.Runtime.InvokeAsync(() =>
                {
                    job.Item.Text = before + reader.Text;

                    if (job.Item.Text.Length > 0)
                        job.Item.ShowLoading(false);

                    if (job.Kind != ReplyKind.Continuation)
                        job.Item.ShowThought(reader.Thought, _hideThoughts, thinking: reader.Text.Length == 0);
                }, lifetime).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (generation.IsCancellationRequested)
        {
            stopped = true;
        }
        catch (HttpRequestException exception)
        {
            backendFailed = true;
            Context.Logger.LogBackendFailure(exception);
            await ShowConnectedModelAsync(address, rawModel: null, serverContextLength: null, CancellationToken.None).ConfigureAwait(false);
            UIPhrase failureToast = exception is BackendException && !string.IsNullOrWhiteSpace(exception.Message)
                ? UIPhrase.Of("chatai.backend.failed", ("error", exception.Message))
                : new UIPhrase("chatai.backend.unreachable");
            await Context.SendEffectsToAllAsync([new ShowNotificationEffect(failureToast, UIColorStyle.Danger)], CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _ = reader.Complete();
            clock.Stop();

            if (lifetime.IsCancellationRequested)
                await _activeGenerations.AbortAllAsync(exception => Context.Logger.LogBackendFailure(exception), CancellationToken.None).ConfigureAwait(false);

            (IReadOnlyDictionary<string, int> PromptBlocks, int ReplyTokens, TokenCounts Counts) finalized = (new Dictionary<string, int>(StringComparer.Ordinal), 0, TokenCounts.Exact);

            try
            {
                if (!lifetime.IsCancellationRequested && streaming)
                    finalized = await ModelClients.FinalizeCountsAsync(backend, profile.Connection, sent.ToString(), prompt, streamUsage, exception => Context.Logger.LogBackendFailure(exception)).ConfigureAwait(false);
            }
            finally
            {
                serverSlot?.Dispose();
            }

            if (!lifetime.IsCancellationRequested)
                await EndAsync(job, reader, seed, streaming && !backendFailed ? prompt : null, model, contextLength, started, promptSeconds, clock.Elapsed, finalized, generation, saveReply: !backendFailed, canTrigger: streaming && !stopped && !backendFailed).ConfigureAwait(false);
        }
    }

    private Task<BuiltPrompt> BuildPromptAsync(ReplyJob job, int contextLength, IChatBackend backend, string? model, CancellationToken cancellationToken)
        => BuildPromptAsync(job.Profile, job.Chat, job.History, job.Continued, contextLength, backend, model, cancellationToken, job.Npc ? (job.ReplySpeaker ?? string.Empty) : null);

    private async Task<BuiltPrompt> BuildPromptAsync(ActiveProfile profile, Chat chat, IReadOnlyList<ChatMessage> history, string? continued, int contextLength, IChatBackend? backend, string? model, CancellationToken cancellationToken, string? replySpeaker = null)
    {
        Character? character = null;
        Persona? persona = null;
        var characterName = AppName;
        var userName = DefaultUserName;
        IReadOnlyDictionary<string, string> blueprintMacros = FrozenDictionary<string, string>.Empty;

        await Context.Runtime.InvokeAsync(() =>
        {
            character = _character;
            persona = _persona;
            characterName = CharacterName;
            userName = UserName;
            blueprintMacros = _blueprintMacros;
        }, cancellationToken).ConfigureAwait(false);

        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        World? world = await WorldInfo.OfAsync(Data, character, persona, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<PromptMessage> projectedHistory = ChatRecords.ProjectHistory(history, chat.Records);
        PromptSpec spec = new()
        {
            SystemPrompt = profile.SystemPrompt.Content,
            Prompt = profile.Prompt,
            Character = character,
            CharacterName = characterName,
            UserName = userName,
            ExtraMacros = blueprintMacros,
            Persona = persona,
            Lore = WorldInfo.ArticlesOf(world, projectedHistory, continued, characterName, userName, blueprintMacros),
            AuthorsNotes = [settings.AuthorsNote, character?.AuthorsNote, chat.AuthorsNote],
            NotePlacement = settings.AuthorsNotePlacement,
            History = projectedHistory,
            Instruction = CreateNpcInstruction(profile.SystemPrompt.NpcInstruction, replySpeaker),
            ReplySpeaker = replySpeaker,
            Continuation = continued
        };

        ModelClients clients = Context.Services.GetRequiredService<ModelClients>();

        return await clients.BuildPromptWithFallbackAsync(spec, profile.Connection, profile.EffectiveFormat, contextLength, profile.Samplers.ReplyLength, backend, model, cancellationToken, exception => Context.Logger.LogBackendFailure(exception)).ConfigureAwait(false);
    }

    private static PromptTurn? CreateNpcInstruction(string? template, string? replySpeaker)
        => replySpeaker is null || string.IsNullOrWhiteSpace(template)
            ? null
            : new PromptTurn(PromptRole.System, PromptBlocks.Instruction, template);

    private async Task EndAsync(ReplyJob job, ReplyReader reader, SeedChoice seed, BuiltPrompt? prompt, string? model, int contextLength, DateTimeOffset started, double? promptSeconds, TimeSpan elapsed, (IReadOnlyDictionary<string, int> PromptBlocks, int ReplyTokens, TokenCounts Counts) finalized, CancellationTokenSource generation, bool saveReply, bool canTrigger)
    {
        var thinking = job.Profile.ResolveThinking(job.Kind == ReplyKind.Continuation);
        GenerationRecord? record = prompt is null ? null : new GenerationRecord
        {
            Id = ChatLibrary.NewMessageId(),
            Purpose = GenerationPurpose.Reply,
            Connection = job.Profile.ConnectionId,
            Model = model,
            ContextLength = contextLength,
            Samplers = GenerationSamplers.From(job.Profile.Samplers, seed.Seed, thinking, job.Profile.Connection.Backend, job.Profile.Connection.ExtendedSamplers),
            PromptTokens = finalized.PromptBlocks,
            ReplyTokens = finalized.ReplyTokens,
            Counts = finalized.Counts,
            Started = started,
            PromptSeconds = promptSeconds,
            Seconds = elapsed.TotalSeconds
        };

        List<StoredDocument<Scenario>> candidates = canTrigger ? await CandidatesForAsync(ScenarioTriggerKind.AfterReply, CancellationToken.None).ConfigureAwait(false) : [];
        Chat? kept = null;
        var runPostReply = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            var cut = Messages.EndsAtLive;
            var previousTailId = _chat is { Messages.Count: > 0 } ? _chat.Messages[^1].Id : null;
            var revertedRecords = false;
            Messages.ClearLive();
            _liveKind = null;

            if (_chat is not null)
            {
                kept = saveReply ? Ended(job, reader, seed, record) : null;

                if (kept is not null)
                {
                    _chat = kept;
                }
                else if (job.Kind is ReplyKind.Remake or ReplyKind.Continuation)
                {
                    revertedRecords = !ReferenceEquals(_chat.Records, job.PreTurnChat.Records);
                    _chat = job.PreTurnChat;
                }

                ChatSeed = _chat.Seed;
            }

            runPostReply = canTrigger && kept is not null && candidates.Count > 0 && !generation.IsCancellationRequested;

            if (_chat is not null)
            {
                var addedMessage = kept is not null && job.Kind == ReplyKind.Message;

                if (addedMessage && previousTailId is not null && Messages.Held(previousTailId) is ChatMessageItem previousTail)
                    SyncFollowingActions(previousTail, hasFollowing: true);

                ShowEnded(job, addedMessage);

                if (cut && kept is null)
                    SyncTailAfter(job.Item.Id, [], 0);

                RefreshVisuals();

                if (revertedRecords)
                    RefreshRealizedRecords();

                RefreshLoadedStatistics();
            }
        }, CancellationToken.None).ConfigureAwait(false);

        try
        {
            if (kept is not null && Data.Chats.Exists(job.ChatId))
            {
                if (await TryWriteChatAsync(job.ChatId, kept, CancellationToken.None).ConfigureAwait(false))
                    GalleryPictures.SweepUnreferencedChatMedia(Data, job.ChatId, kept.Visuals);
            }
            else if (job.Kind == ReplyKind.Continuation && prompt is not null)
            {
                await Context.SendEffectsToAllAsync([new ShowNotificationEffect("chatai.chat.continue.nothing", UIColorStyle.Info)], CancellationToken.None).ConfigureAwait(false);
            }

            if (runPostReply)
                await RunTriggeredScenariosAsync(job, kept!, candidates, generation.Token).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseGenerationAsync().ConfigureAwait(false);
        }
    }

    private Chat? Ended(ReplyJob job, ReplyReader reader, SeedChoice seed, GenerationRecord? record)
    {
        var said = reader.Text.Length > 0 || reader.Thought.Length > 0;
        MessageVariant variant = new() { Text = reader.Text, Thought = reader.Thought.Length == 0 ? null : reader.Thought, Seed = seed.Seed, Generation = record?.Id };

        return job.Kind switch
        {
            ReplyKind.Message when said => ChatEditing.Append(_chat!, new ChatMessage { Id = job.Item.Id, Role = MessageRole.Character, Npc = job.Npc, Speaker = job.ReplySpeaker, Variants = [variant], At = DateTimeOffset.UtcNow }, record, seed.ChatSeed),
            ReplyKind.Variant when said => ChatEditing.AddVariant(_chat!, job.Item.Id, variant, record),
            ReplyKind.Remake when said => ChatEditing.Remake(job.PreTurnChat, job.Item.Id, variant, record),
            ReplyKind.Continuation when reader.Text.Length > 0 => ChatEditing.Extend(job.PreTurnChat, job.Item.Id, reader.Text, record),
            _ => null
        };
    }

    private void ShowEnded(ReplyJob job, bool addedMessage)
    {
        if (IndexOf(job.Item.Id) is >= 0 and var at)
            Show(job.Item, _chat!.Messages[at]);
        else
            _ = Messages.Drop(job.Item.Id);

        ChatMessage? last = _chat!.Messages.Count == 0 ? null : _chat.Messages[^1];
        ShowLastWords(job.ChatId, last?.Current.Text ?? string.Empty, bumpToTop: addedMessage, lastIsGreeting: last?.Greeting == true);
    }

    [UICommand]
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await Context.Runtime.InvokeAsync(() => _generation?.Cancel(), cancellationToken).ConfigureAwait(false);
        await _activeGenerations.AbortAllAsync(exception => Context.Logger.LogBackendFailure(exception), cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task SaveChatSeedAsync(CancellationToken cancellationToken)
    {
        string? chatId = null;
        Chat? changed = null;

        await Context.Runtime.InvokeAsync(() =>
        {
            if (_chat is null)
                return;

            if (_generating)
            {
                ChatSeed = _chat.Seed;
                return;
            }

            chatId = OpenChatId;
            _chat = changed = _chat with { Seed = ChatSeed is decimal seed ? (long)seed : null };
        }, cancellationToken).ConfigureAwait(false);

        if (changed is not null && chatId is not null)
            await WriteChatAsync(chatId, changed, cancellationToken).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _ = CancelPendingOpen();
            _ = _activeGenerations.AbortAllAsync(onFailure: null, CancellationToken.None);
        }

        base.Dispose(disposing);
    }

    private enum ReplyKind
    {
        Message,
        Variant,
        Remake,
        Continuation
    }

    private sealed record ReplyJob(ActiveProfile Profile, string ChatId, Chat Chat, Chat PreTurnChat, ReplyKind Kind, ChatMessageItem Item, IReadOnlyList<ChatMessage> History, string? Continued, bool PersistInitialChat, bool Npc = false, string? ReplySpeaker = null);

    private sealed record BeforeSendJob(ActiveProfile Profile, string ChatId, IReadOnlyList<StoredDocument<Scenario>> Scenarios, string CleanDraft, string RawDraft, string? InitialDraftGenerationId, IReadOnlyList<string> InitialContinuations, bool NpcReply = false, string? ReplySpeaker = null);
}

internal static partial class ChatLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "The model server did not answer.")]
    public static partial void LogBackendFailure(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Prompt of {Tokens} tokens ({Counts}) in a context of {Context}, {Sent} of {Messages} messages.")]
    public static partial void LogPrompt(this ILogger logger, int tokens, TokenCounts counts, int context, int sent, int messages);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "Failed to save chat '{ChatId}'.")]
    public static partial void LogChatSaveFailure(this ILogger logger, string chatId, Exception exception);
}
