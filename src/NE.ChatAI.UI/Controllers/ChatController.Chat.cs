using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NE.ChatAI.Backends;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Connections;
using NE.ChatAI.Hosting;
using NE.ChatAI.Prompts;
using NE.ChatAI.Samplers;
using NE.ChatAI.Scenarios;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

/// <summary>Chat-level extras: assembled prompt viewer, chat author's note, per-chat background, and persona switcher.</summary>
internal sealed partial class ChatController
{
    public const string NoteDialogKey = "chatai-chat-note";
    public const string PromptDialogKey = "chatai-chat-prompt";
    public const string StageImageId = "chatai-stage-image";

    public const string PromptAction = "prompt";
    public const string StageAction = "stage";
    public const string NoteAction = "note";
    public const string PersonaAction = "persona";
    public const string ProfileAction = "profile";
    private const string PersonaPrefix = "persona:";

    [RecursiveMember]
    public partial string ChatNote { get; set; } = string.Empty;

    [RecursiveMember]
    public partial PictureSlot ChatBackground { get; set; } = new();

    [RecursiveMember]
    public partial string ChatBackgroundPreviewAuthor { get; set; } = AppName;

    [RecursiveMember]
    public partial string? ChatBackgroundPreviewAvatar { get; set; }

    [RecursiveMember]
    public partial UIPhrase? PromptSummary { get; set; }

    [RecursiveMember]
    public partial string PromptText { get; set; } = string.Empty;

    protected override async Task OnAttachedAsync(UINavigationRequest navigation, CancellationToken cancellationToken)
    {
        await base.OnAttachedAsync(navigation, cancellationToken).ConfigureAwait(false);
        await RefreshOpenChatPresentationAsync(cancellationToken).ConfigureAwait(false);
        await ShowChatListsAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ShowChatListsAsync(CancellationToken cancellationToken)
    {
        List<StoredDocument<Scenario>> orderedScenarios = ScenarioExecutor.Order((await Data.Scenarios.ListAsync(cancellationToken).ConfigureAwait(false)).Items);

        await Context.Runtime.InvokeAsync(() => ApplyChatLists(orderedScenarios), cancellationToken).ConfigureAwait(false);
    }

    private void ApplyChatLists(List<StoredDocument<Scenario>> orderedScenarios)
    {
        RefreshActorMenus();
        _knownScenarios = orderedScenarios;
        RebuildScenarioMenu();
        RefreshRealizedRecords();
    }

    private void RefreshActorMenus()
    {
        ShowPersonas();
        RefreshProfileExtra();
    }

    private bool HasActiveChatProfile()
        => _chat is not null && _profileId is not null;

    private void RefreshProfileExtra()
    {
        MenuItem entry = ExtraOf(ProfileAction);
        var hasProfile = HasActiveChatProfile();
        entry.Value = hasProfile ? UIPhrase.Text(CharacterName) : null;
        entry.Enabled = !_generating && hasProfile;
    }

    private void ShowPersonas()
    {
        MenuItem personas = ExtraOf(PersonaAction);

        personas.Value = UIPhrase.Text(UserName);
        personas.Items.Clear();

        foreach (StoredDocument<Persona> stored in KnownPersonas.OrderBy(static stored => stored.Document.Name, StringComparer.CurrentCultureIgnoreCase))
            personas.Items.Add(new MenuItem { Id = PersonaPrefix + stored.Id, Title = stored.Document.Name, IsContent = true, Kind = UIMenuItemKind.Check, Checked = stored.Id == _personaId });

        personas.Enabled = !_generating && personas.Items.Count > 1 && _chat is not null;
    }

    private MenuItem ExtraOf(string id)
        => Extras.TryGet(id, out MenuItem? item) ? item : throw new InvalidOperationException($"Extras menu has no '{id}' entry.");

    private async Task<UICommandResult?> ChatActionAsync(string action, CancellationToken cancellationToken)
    {
        if (action == StatisticsAction)
            return await OpenStatisticsAsync(cancellationToken).ConfigureAwait(false);

        if (action == PromptAction)
            return await OpenPromptAsync(cancellationToken).ConfigureAwait(false);

        if (action == StageAction)
        {
            await Context.Runtime.InvokeAsync(() =>
            {
                if (!_hasActiveStage)
                    return;

                _stageHiddenByUser = !_stageHiddenByUser;
                RefreshVisuals();
            }, cancellationToken).ConfigureAwait(false);

            return UICommandResult.Ok();
        }

        if (await ScenarioActionAsync(action, cancellationToken).ConfigureAwait(false) is UICommandResult scenarioDone)
            return scenarioDone;

        if (action == NoteAction)
            return await OpenChatNoteAsync(cancellationToken).ConfigureAwait(false);

        if (action == ProfileAction)
            return await OpenChatProfileAsync(cancellationToken).ConfigureAwait(false);

        if (action.StartsWith(PersonaPrefix, StringComparison.Ordinal))
            return await ChoosePersonaAsync(action[PersonaPrefix.Length..], cancellationToken).ConfigureAwait(false);

        return null;
    }

    private async Task<UICommandResult> OpenPromptAsync(CancellationToken cancellationToken)
    {
        Chat? chat = null;

        await Context.Runtime.InvokeAsync(() =>
        {
            chat = _chat;

            if (chat is null)
                return;

            PromptSummary = null;
            PromptText = string.Empty;
        }, cancellationToken).ConfigureAwait(false);

        if (chat is null)
            return UICommandResult.Ok();

        // Opens the dialog immediately before token counting runs.
        await Context.SendEffectsAsync([new OpenDialogEffect(PromptDialogKey)], cancellationToken).ConfigureAwait(false);

        ActiveProfile profile = await Profiles.LoadActiveAsync(Data, cancellationToken).ConfigureAwait(false)
            ?? new ActiveProfile("default", new ConnectionProfile(), ModelFormat.Gemma4, new SystemPromptPreset(), new PromptPreset(), new SamplerPreset());
        ModelClients clients = Context.Services.GetRequiredService<ModelClients>();
        var contextLength = profile.Connection.ContextLength.Auto
            ? clients.FindCachedModel(profile.Connection)?.ContextLength ?? profile.Connection.ContextLength.Value
            : profile.Connection.ContextLength.Value;
        var totalHistory = ChatRecords.ProjectHistory(chat.Messages, chat.Records).Count;
        BuiltPrompt approximate = await BuildPromptAsync(profile, chat, chat.Messages, continued: null, contextLength, backend: null, model: null, cancellationToken).ConfigureAwait(false);

        await Context.Runtime.InvokeAsync(() => ShowBuiltPrompt(approximate, contextLength, totalHistory), cancellationToken).ConfigureAwait(false);

        if (profile.Connection.Address is not null && (profile.Capabilities.SupportsServerTokenizer || profile.Connection.ContextLength.Auto))
            Context.Runtime.Start(lifetime => RefreshExactPromptAsync(profile, chat, totalHistory, lifetime));

        return UICommandResult.Ok();
    }

    private void ShowBuiltPrompt(BuiltPrompt built, int contextLength, int totalHistory)
    {
        PromptSummary = UIPhrase.Of(
            "chatai.chat.prompt.summary",
            ("tokens", built.Tokens),
            ("context", contextLength),
            ("counts", ShortCountsPhrase(built.Counts)),
            ("sent", built.MessagesSent),
            ("total", totalHistory)
        );
        PromptText = PromptTurns.FormatTranscript(built);
    }

    private async Task RefreshExactPromptAsync(ActiveProfile profile, Chat chat, int totalHistory, CancellationToken cancellationToken)
    {
        if (profile.Connection.Address is null)
            return;

        ModelClients clients = Context.Services.GetRequiredService<ModelClients>();
        using IDisposable serverSlot = await clients.AcquireSlotAsync(profile.Connection, cancellationToken).ConfigureAwait(false);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        IChatBackend backend;
        string? model;
        int contextLength;

        try
        {
            backend = await clients.ForAsync(profile.Connection, timeout.Token).ConfigureAwait(false);
            model = await clients.ResolveModelNameAsync(profile.Connection, backend, timeout.Token).ConfigureAwait(false);

            if (model is null)
                return;

            ResolvedContext resolved = await clients.ResolveContextAsync(profile.Connection, backend, timeout.Token).ConfigureAwait(false);
            contextLength = resolved.Length;
        }
        catch (HttpRequestException)
        {
            return;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return;
        }

        BuiltPrompt built = await BuildPromptAsync(profile, chat, chat.Messages, continued: null, contextLength, backend, model, cancellationToken).ConfigureAwait(false);

        await Context.Runtime.InvokeAsync(() =>
        {
            if (ReferenceEquals(_chat, chat))
                ShowBuiltPrompt(built, contextLength, totalHistory);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<UICommandResult> OpenChatNoteAsync(CancellationToken cancellationToken)
    {
        var open = false;
        var busy = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (busy)
                return;

            open = _chat is not null;
            ChatNote = (_chat?.AuthorsNote ?? string.Empty).TrimEnd('\r', '\n');
            ChatBackground.Show(Pictures.ChatBackgroundOf(OpenChatId));
            ChatBackgroundPreviewAuthor = CharacterName;
            ChatBackgroundPreviewAvatar = ActiveCharacterAvatar();
        }, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        return open ? UICommandResult.Ok([new OpenDialogEffect(NoteDialogKey)]) : UICommandResult.Ok();
    }

    private async Task<UICommandResult> OpenChatProfileAsync(CancellationToken cancellationToken)
    {
        string? liveProfileId = null;
        var busy = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (!busy && _chat is not null)
                liveProfileId = _profileId;
        }, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        return liveProfileId is not null && await OpenCardEditorAsync(CardKind.Profile, liveProfileId, cancellationToken).ConfigureAwait(false) is string dialogKey
            ? UICommandResult.Ok([new OpenDialogEffect(dialogKey)])
            : UICommandResult.Ok();
    }

    private async Task<UICommandResult> ChoosePersonaAsync(string personaId, CancellationToken cancellationToken)
    {
        Persona? persona = Slug.IsValidId(personaId) ? await Data.Personas.ReadAsync(personaId, cancellationToken).ConfigureAwait(false) : null;
        string? chatId = null;
        Chat? changed = null;
        var busy = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (busy || persona is null || _chat is null)
                return;

            chatId = OpenChatId;
            _chat = changed = _chat with { Persona = personaId };
            _persona = persona;
            _personaId = personaId;
            ActivePersonaId = _personaId;
            ActiveWorldId = ResolveActiveWorldId();
            ShowCards();
            RefreshMessageAuthors();
            ShowPersonas();

            if (chatId is not null && _chat.Messages.Count > 0)
            {
                ChatMessage last = _chat.Messages[^1];
                ShowLastWords(chatId, last.Current.Text, lastIsGreeting: last.Greeting, personaId: personaId);
            }
        }, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (changed is not null && chatId is not null)
            await WriteChatAsync(chatId, changed, cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok();
    }

    [UICommand]
    public async Task SaveChatNoteAsync(CancellationToken cancellationToken)
    {
        string? chatId = null;
        Chat? changed = null;

        await Context.Runtime.InvokeAsync(() =>
        {
            if (_chat is null)
                return;

            if (_generating)
            {
                ChatNote = (_chat.AuthorsNote ?? string.Empty).TrimEnd('\r', '\n');
                return;
            }

            var note = ChatNote.TrimEnd('\r', '\n');
            chatId = OpenChatId;
            _chat = changed = _chat with { AuthorsNote = string.IsNullOrWhiteSpace(note) ? null : note };
        }, cancellationToken).ConfigureAwait(false);

        if (changed is not null && chatId is not null)
            await WriteChatAsync(chatId, changed, cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task SaveChatBackgroundAsync(CancellationToken cancellationToken)
    {
        string? chatId = null;

        await Context.Runtime.InvokeAsync(() =>
        {
            if (!_generating && _chat is not null)
                chatId = OpenChatId;
        }, cancellationToken).ConfigureAwait(false);

        if (chatId is null || await TakePictureAsync(ChatBackground, cancellationToken).ConfigureAwait(false) is not var (content, contentType))
            return;

        var fileName = await ChatPictures.WriteAsync(Data, chatId, content, contentType, cancellationToken).ConfigureAwait(false);
        Chat? changed = null;

        await Context.Runtime.InvokeAsync(() =>
        {
            if (_generating || _chat is null || OpenChatId != chatId)
                return;

            _chat = changed = _chat with { Background = fileName };
            ChatBackground.Show(Pictures.ChatBackgroundOf(chatId));
            RefreshVisuals();
        }, cancellationToken).ConfigureAwait(false);

        if (changed is not null)
            await WriteChatAsync(chatId, changed, cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task RemoveChatBackgroundAsync(CancellationToken cancellationToken)
    {
        string? chatId = null;

        await Context.Runtime.InvokeAsync(() =>
        {
            if (!_generating && _chat is not null)
                chatId = OpenChatId;
        }, cancellationToken).ConfigureAwait(false);

        if (chatId is null)
            return;

        ChatPictures.Delete(Data, chatId);
        Chat? changed = null;

        await Context.Runtime.InvokeAsync(() =>
        {
            if (_generating || _chat is null || OpenChatId != chatId)
                return;

            _chat = changed = _chat with { Background = null };
            ChatBackground.Show(Pictures.ChatBackgroundOf(chatId));
            RefreshVisuals();
        }, cancellationToken).ConfigureAwait(false);

        if (changed is not null)
            await WriteChatAsync(chatId, changed, cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task HideStageAsync(CancellationToken cancellationToken)
        => await Context.Runtime.InvokeAsync(() =>
        {
            _stageHiddenByUser = true;
            RefreshVisuals();
        }, cancellationToken).ConfigureAwait(false);
}
