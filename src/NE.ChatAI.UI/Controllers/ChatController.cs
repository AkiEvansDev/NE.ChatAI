using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Connections;
using NE.ChatAI.Hosting;
using NE.ChatAI.Prompts;
using NE.ChatAI.Scenarios;
using NE.ChatAI.Settings;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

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
    public const double StreamingEndReserve = 200;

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
    public partial UIResponsive<double> FeedEndReserve { get; set; } = 0;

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
        SyncFeedEndReserve();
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

    private void SyncFeedEndReserve()
        => FeedEndReserve = Messages.Live is not null ? StreamingEndReserve : 0;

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
        SyncFeedEndReserve();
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
        SyncFeedEndReserve();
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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _ = CancelPendingOpen();
            _ = _activeGenerations.AbortAllAsync(onFailure: null, CancellationToken.None);
        }

        base.Dispose(disposing);
    }
}
