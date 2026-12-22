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

internal abstract partial class ShellController
{
    [UICommand]
    public UICommandResult AskDeletePanelCard(string cardId)
        => AskDeleteCardByKind(PanelCardKindOf(PanelList), cardId);

    private UICommandResult AskDeleteCardByKind(CardKind kind, string cardId)
    {
        if (!Slug.IsValidId(cardId))
            return UICommandResult.Ok();

        if ((kind == CardKind.Character && (Activity.IsCharacterGenerating(cardId) || (IsGenerating && cardId == OpenCharacterId)))
            || (kind == CardKind.Profile && (Activity.IsProfileGenerating(cardId) || (IsGenerating && cardId == ActiveProfileId)))
            || (kind == CardKind.Persona && Activity.IsPersonaGenerating(cardId)))
        {
            return Notify("chatai.chat.busy", UIColorStyle.Info);
        }

        string? name;
        string questionKey;
        string dialogKey;
        string list;

        switch (kind)
        {
            case CardKind.Persona:
                name = KnownPersonas.FirstOrDefault(stored => stored.Id == cardId)?.Document.Name;
                questionKey = "chatai.persona.delete.question";
                dialogKey = DeletePersonaDialogKey;
                list = PersonasList;
                break;

            case CardKind.World:
                name = KnownWorlds.FirstOrDefault(stored => stored.Id == cardId)?.Document.Name;
                questionKey = "chatai.world.delete.question";
                dialogKey = DeleteWorldDialogKey;
                list = WorldsList;
                break;

            case CardKind.Profile:
                name = KnownProfiles.FirstOrDefault(stored => stored.Id == cardId)?.Document.Name;
                questionKey = "chatai.profile.delete.question";
                dialogKey = DeleteProfileDialogKey;
                list = ProfilesList;
                break;

            case CardKind.Character:
            default:
                name = KnownCharacters.FirstOrDefault(stored => stored.Id == cardId)?.Document.Name;
                questionKey = "chatai.character.delete.question";
                dialogKey = DeleteCharacterDialogKey;
                list = CharactersList;
                break;
        }

        if (name is null)
            return UICommandResult.Ok();

        _deletingCardId = cardId;
        _deletingCardList = list;
        DeleteCardQuestion = UIPhrase.Of(questionKey, ("name", name));

        return UICommandResult.Ok([new OpenDialogEffect(dialogKey)]);
    }

    /// <summary>Deletes the card asked about in the panel's list or editor dialog and refreshes the lists and the open page.</summary>
    [UICommand]
    public async Task<UICommandResult> DeletePanelCardAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        var cardId = _deletingCardId;
        var list = _deletingCardList ?? PanelList;

        _deletingCardId = null;
        _deletingCardList = null;

        var dialogKey = list switch
        {
            PersonasList => DeletePersonaDialogKey,
            WorldsList => DeleteWorldDialogKey,
            ProfilesList => DeleteProfileDialogKey,
            _ => DeleteCharacterDialogKey
        };

        if (cardId is null || !Slug.IsValidId(cardId))
            return UICommandResult.Ok([new CloseDialogEffect(dialogKey)]);

        if ((list == CharactersList && (Activity.IsCharacterGenerating(cardId) || (IsGenerating && cardId == OpenCharacterId)))
            || (list == ProfilesList && (Activity.IsProfileGenerating(cardId) || (IsGenerating && cardId == ActiveProfileId)))
            || (list == PersonasList && Activity.IsPersonaGenerating(cardId)))
        {
            return UICommandResult.Ok([new CloseDialogEffect(dialogKey), new ShowNotificationEffect("chatai.chat.busy", UIColorStyle.Info)]);
        }

        List<ClientEffect> effects = [new CloseDialogEffect(dialogKey)];

        if (_editingCardId == cardId)
        {
            _editingCardId = null;
            effects.Add(new CloseDialogEffect(DialogKeyOf(_editingCardKind)));
        }

        switch (list)
        {
            case PersonasList:
                _ = Data.Personas.Delete(cardId);
                AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);

                if (string.Equals(settings.Persona, cardId, StringComparison.Ordinal))
                    await Data.WriteSettingsAsync(settings with { Persona = null }, cancellationToken).ConfigureAwait(false);

                if (_editingCardPersona == cardId)
                    _editingCardPersona = null;

                foreach (StoredDocument<Character> stored in KnownCharacters)
                {
                    if (string.Equals(stored.Document.Persona, cardId, StringComparison.Ordinal))
                        await Data.Characters.WriteAsync(stored.Id, stored.Document with { Persona = null }, cancellationToken).ConfigureAwait(false);
                }

                foreach (StoredDocument<CharacterProfile> stored in KnownProfiles)
                {
                    if (string.Equals(stored.Document.Persona, cardId, StringComparison.Ordinal))
                        await Data.Profiles.WriteAsync(stored.Id, stored.Document with { Persona = null }, cancellationToken).ConfigureAwait(false);
                }

                break;

            case WorldsList:
                _ = Data.Worlds.Delete(cardId);

                if (_editingCardWorld == cardId)
                    _editingCardWorld = null;

                foreach (StoredDocument<Character> stored in KnownCharacters)
                {
                    if (string.Equals(stored.Document.World, cardId, StringComparison.Ordinal))
                        await Data.Characters.WriteAsync(stored.Id, stored.Document with { World = null }, cancellationToken).ConfigureAwait(false);
                }

                foreach (StoredDocument<Persona> stored in KnownPersonas)
                {
                    if (string.Equals(stored.Document.World, cardId, StringComparison.Ordinal))
                        await Data.Personas.WriteAsync(stored.Id, stored.Document with { World = null }, cancellationToken).ConfigureAwait(false);
                }

                foreach (StoredDocument<CharacterProfile> stored in KnownProfiles)
                {
                    if (string.Equals(stored.Document.World, cardId, StringComparison.Ordinal))
                        await Data.Profiles.WriteAsync(stored.Id, stored.Document with { World = null }, cancellationToken).ConfigureAwait(false);
                }

                break;

            case ProfilesList:
                _ = await Chats.DeleteProfileAsync(cardId, cancellationToken).ConfigureAwait(false);

                if (ActiveProfileId == cardId)
                    ActiveProfileId = null;

                break;

            default:
                _ = await Chats.DeleteCharacterAsync(cardId, cancellationToken).ConfigureAwait(false);

                if (OpenCharacterId == cardId)
                    OpenCharacterId = null;

                break;
        }

        await LoadChatsAsync(cancellationToken).ConfigureAwait(false);
        await OnCardChangedAsync(cancellationToken).ConfigureAwait(false);
        UICommandResult extra = await OnPanelCardDeletedAsync(list, cardId, cancellationToken).ConfigureAwait(false);
        effects.AddRange(extra.Effects);

        return UICommandResult.Ok(effects);
    }

    /// <summary>Lets the open page react when a card is deleted from the panel's list.</summary>
    protected virtual Task<UICommandResult> OnPanelCardDeletedAsync(string list, string cardId, CancellationToken cancellationToken)
        => Task.FromResult(UICommandResult.Ok());

    /// <summary>A character picked: the panel shows its chats and the last one opens; with none, a chat is started.</summary>
    [UICommand]
    public async Task<UICommandResult> OpenCharacterAsync(string characterId, CancellationToken cancellationToken)
    {
        if (IsGenerating && characterId != OpenCharacterId)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        _panelProfileId = null;
        _panelCharacterId = characterId;
        _panelShowingList = false;
        ShowPanelCharacter();

        if (_panelCharacterId is null)
            return Notify("chatai.chats.character-gone", UIColorStyle.Warning);

        if (ChatEntries.Count > 0)
        {
            var targetChatId = characterId == OpenCharacterId && OpenChatId is string current && ChatEntries.Any(entry => entry.Id == current)
                ? current
                : ChatEntries[0].Id;

            return await ShowChatAsync(targetChatId, cancellationToken).ConfigureAwait(false);
        }

        if (IsGenerating)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (await StartPanelChatAsync(cancellationToken).ConfigureAwait(false) is not string chatId)
            return Notify("chatai.chats.character-gone", UIColorStyle.Warning);

        await PrependCreatedChatAsync(chatId, characterId, profileId: null, cancellationToken).ConfigureAwait(false);
        ShowCards();
        ShowPanelCharacter();

        return await ShowChatAsync(chatId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A profile picked: the panel shows its chats and the last one opens; with none, a chat is started.</summary>
    [UICommand]
    public async Task<UICommandResult> OpenProfileAsync(string profileId, CancellationToken cancellationToken)
    {
        if (IsGenerating && profileId != ActiveProfileId)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        _panelCharacterId = null;
        _panelProfileId = profileId;
        _panelShowingList = false;
        ShowPanelCharacter();

        if (_panelProfileId is null)
            return Notify("chatai.chats.profile-gone", UIColorStyle.Warning);

        if (ChatEntries.Count > 0)
        {
            var targetChatId = profileId == ActiveProfileId && OpenChatId is string current && ChatEntries.Any(entry => entry.Id == current)
                ? current
                : ChatEntries[0].Id;

            return await ShowChatAsync(targetChatId, cancellationToken).ConfigureAwait(false);
        }

        if (IsGenerating)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (await StartPanelProfileChatAsync(cancellationToken).ConfigureAwait(false) is not string chatId)
            return Notify("chatai.chats.profile-gone", UIColorStyle.Warning);

        await PrependCreatedChatAsync(chatId, characterId: null, profileId, cancellationToken).ConfigureAwait(false);
        ShowCards();
        ShowPanelCharacter();

        return await ShowChatAsync(chatId, cancellationToken).ConfigureAwait(false);
    }

    private async Task PrependCreatedChatAsync(string chatId, string? characterId, string? profileId, CancellationToken cancellationToken)
    {
        if (await Chats.ReadAsync(chatId, cancellationToken).ConfigureAwait(false) is not Chat created)
            return;

        Character? character = characterId is null ? null : KnownCharacters.FirstOrDefault(stored => stored.Id == characterId)?.Document;
        CharacterProfile? profile = profileId is null ? null : KnownProfiles.FirstOrDefault(stored => stored.Id == profileId)?.Document;
        ChatSummary summary = ChatLibrary.Summarize(chatId, created, character, profile);
        List<ChatSummary> next = [with(_chats.Count + 1)];
        next.Add(summary);

        for (var i = 0; i < _chats.Count; i++)
        {
            if (!string.Equals(_chats[i].Id, chatId, StringComparison.Ordinal))
                next.Add(_chats[i]);
        }

        _chats = next;
        _chatsVersion++;
    }

    private async Task<string?> StartPanelChatAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_panelCharacterId is not string characterId)
            return null;

        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        Character? character = await Data.Characters.ReadAsync(characterId, cancellationToken).ConfigureAwait(false);

        return await Chats.StartAsync(characterId, ChatLibrary.ResolvePersonaId(Data, chat: null, character, settings.Persona), cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> StartPanelProfileChatAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_panelProfileId is not string profileId)
            return null;

        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);

        return await Chats.StartProfileAsync(profileId, settings.Persona, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A chat row clicked in the panel's chat list.</summary>
    [UICommand]
    public Task<UICommandResult> OpenPanelChatAsync(string chatId, CancellationToken cancellationToken)
        => ShowChatAsync(chatId, cancellationToken);

    /// <summary>A chat opened from the panel with the panel left open; a page that is not the chat goes to it.</summary>
    protected virtual Task<UICommandResult> ShowChatAsync(string chatId, CancellationToken cancellationToken)
        => Task.FromResult(UICommandResult.Ok([new NavigateEffect(AppRoutes.ChatOf(chatId))]));

    /// <summary>Opens the rename dialog for a chat in the panel's chat list.</summary>
    [UICommand]
    public UICommandResult AskRenameChat(string chatId)
    {
        if (!Slug.IsValidId(chatId) || _chats.FirstOrDefault(chat => chat.Id == chatId) is not ChatSummary summary)
            return UICommandResult.Ok();

        if (Activity.IsChatGenerating(chatId) || (IsGenerating && chatId == OpenChatId))
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        _renamingChatId = chatId;
        RenameChatTitle = summary.Title ?? string.Empty;

        return UICommandResult.Ok([new OpenDialogEffect(RenameChatDialogKey)]);
    }

    /// <summary>Saves or clears the custom title of a chat in the panel's chat list.</summary>
    [UICommand]
    public async Task<UICommandResult> RenamePanelChatAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        var chatId = _renamingChatId;
        var rawTitle = RenameChatTitle.Trim();
        _renamingChatId = null;

        if (Activity.IsChatGenerating(chatId) || (IsGenerating && chatId == OpenChatId))
            return UICommandResult.Ok([new CloseDialogEffect(RenameChatDialogKey), new ShowNotificationEffect("chatai.chat.busy", UIColorStyle.Info)]);

        if (chatId is null || !Slug.IsValidId(chatId) || await Chats.ReadAsync(chatId, cancellationToken).ConfigureAwait(false) is not Chat chat)
            return UICommandResult.Ok([new CloseDialogEffect(RenameChatDialogKey)]);

        var title = rawTitle.Length == 0 ? null : rawTitle;
        await Chats.WriteAsync(chatId, chat with { Title = title }, cancellationToken).ConfigureAwait(false);
        await OnPanelChatRenamedAsync(chatId, title, cancellationToken).ConfigureAwait(false);
        await LoadChatsAsync(cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok([new CloseDialogEffect(RenameChatDialogKey)]);
    }

    protected virtual Task OnPanelChatRenamedAsync(string chatId, string? title, CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary>Opens the confirmation dialog before deleting a chat from the panel's chat list.</summary>
    [UICommand]
    public UICommandResult AskDeleteChat(string chatId)
    {
        if (!Slug.IsValidId(chatId) || !_chats.Any(chat => chat.Id == chatId))
            return UICommandResult.Ok();

        if (Activity.IsChatGenerating(chatId) || (IsGenerating && chatId == OpenChatId))
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        _deletingChatId = chatId;

        return UICommandResult.Ok([new OpenDialogEffect(DeleteChatDialogKey)]);
    }

    /// <summary>Deletes the chat asked about in the panel's chat list and refreshes the list and the open chat.</summary>
    [UICommand]
    public async Task<UICommandResult> DeletePanelChatAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        var chatId = _deletingChatId;
        _deletingChatId = null;

        if (Activity.IsChatGenerating(chatId) || (IsGenerating && chatId == OpenChatId))
            return UICommandResult.Ok([new CloseDialogEffect(DeleteChatDialogKey), new ShowNotificationEffect("chatai.chat.busy", UIColorStyle.Info)]);

        if (chatId is null || !Chats.Delete(chatId))
            return UICommandResult.Ok([new CloseDialogEffect(DeleteChatDialogKey)]);

        await LoadChatsAsync(cancellationToken).ConfigureAwait(false);
        UICommandResult extra = await OnPanelChatDeletedAsync(chatId, cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok([new CloseDialogEffect(DeleteChatDialogKey), .. extra.Effects]);
    }

    protected virtual Task<UICommandResult> OnPanelChatDeletedAsync(string chatId, CancellationToken cancellationToken)
        => Task.FromResult(UICommandResult.Ok());

    [UICommand]
    public void ShowCharacterList()
    {
        _panelCharacterId = null;
        _panelProfileId = null;
        _panelShowingList = true;
        ShowPanelCharacter();
    }

    /// <summary>Starts a chat with the panel's character or profile and opens it.</summary>
    [UICommand]
    public async Task<UICommandResult> StartChatAsync(CancellationToken cancellationToken)
    {
        if (_panelProfileId is string profileId)
        {
            if (IsGenerating)
                return Notify("chatai.chat.busy", UIColorStyle.Info);

            if (await StartPanelProfileChatAsync(cancellationToken).ConfigureAwait(false) is not string profileChatId)
                return Notify("chatai.chats.profile-gone", UIColorStyle.Warning);

            await PrependCreatedChatAsync(profileChatId, characterId: null, profileId, cancellationToken).ConfigureAwait(false);
            ShowCards();
            ShowPanelCharacter();

            return await ShowChatAsync(profileChatId, cancellationToken).ConfigureAwait(false);
        }

        if (_panelCharacterId is null)
            return UICommandResult.Ok();

        if (IsGenerating)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (await StartPanelChatAsync(cancellationToken).ConfigureAwait(false) is not string chatId)
            return Notify("chatai.chats.character-gone", UIColorStyle.Warning);

        await PrependCreatedChatAsync(chatId, _panelCharacterId, profileId: null, cancellationToken).ConfigureAwait(false);
        ShowCards();
        ShowPanelCharacter();

        return await ShowChatAsync(chatId, cancellationToken).ConfigureAwait(false);
    }
}
