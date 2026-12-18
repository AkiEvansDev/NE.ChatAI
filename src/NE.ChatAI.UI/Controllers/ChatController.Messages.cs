using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Connections;

namespace NE.ChatAI.Controllers;

/// <summary>Message-level actions: inline editing, swiping variants, regenerating/continuing, branching, and deletion.</summary>
internal sealed partial class ChatController
{
    public const string DeleteDialogKey = "chatai-delete-message";
    public const string DeleteFromDialogKey = "chatai-delete-from";
    public const string RefreshDialogKey = "chatai-refresh-message";

    public const string RefreshAction = "refresh";
    public const string VariantAction = "variant";
    public const string ContinueAction = "continue";
    public const string DeleteFromAction = "delete-from";
    public const string DeleteAction = "delete";
    public const string BranchAction = "branch";

    private string? _editingId;
    private bool _editingNew;
    private string? _askedId;

    [UICommand]
    public async Task<UICommandResult> OpenAuthorCardAsync(string messageId, CancellationToken cancellationToken)
    {
        CardKind? kind = null;
        string? cardId = null;
        var busy = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (busy || _chat is null)
                return;

            MessageRole? role;
            var isNpc = false;

            if (IndexOf(messageId) is >= 0 and var at)
            {
                ChatMessage target = _chat.Messages[at];
                role = target.Role;
                isNpc = target.IsNpc;
            }
            else if (Messages.Held(messageId) is ChatMessageItem held)
            {
                role = held.Role;
                isNpc = held.Npc;
            }
            else
            {
                role = null;
            }

            if (role == MessageRole.Character && !isNpc)
            {
                if (_profileId is string liveProfileId)
                {
                    kind = CardKind.Profile;
                    cardId = liveProfileId;
                }
                else if (_character is not null && _chat.Character is string characterId)
                {
                    kind = CardKind.Character;
                    cardId = characterId;
                }
            }
            else if (role == MessageRole.User && _persona is not null && _personaId is string personaId)
            {
                kind = CardKind.Persona;
                cardId = personaId;
            }
        }, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        return kind is CardKind targetKind && cardId is not null && await OpenCardEditorAsync(targetKind, cardId, cancellationToken).ConfigureAwait(false) is string dialogKey
            ? UICommandResult.Ok([new OpenDialogEffect(dialogKey)])
            : UICommandResult.Ok();
    }

    [UICommand]
    public Task<UICommandResult> EditAsync(string messageId, CancellationToken cancellationToken)
        => OpenEditorAsync(messageId, asNew: false, cancellationToken);

    private async Task<UICommandResult> OpenEditorAsync(string messageId, bool asNew, CancellationToken cancellationToken)
    {
        var busy = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (busy || _chat is null || IndexOf(messageId) is not (>= 0 and var at))
                return;

            ChatMessage message = _chat.Messages[at];

            if (_editingId is string other && other != messageId)
                Messages.Held(other)?.ShowEditor(null);

            CloseOpenRecordEditor();
            _editingId = messageId;
            _editingNew = asNew;
            Messages.Held(messageId)?.ShowEditor(asNew ? string.Empty : message.Current.Text);
            RefreshRealizedRecords();
        }, cancellationToken).ConfigureAwait(false);

        return busy ? Notify("chatai.chat.busy", UIColorStyle.Info) : UICommandResult.Ok();
    }

    [UICommand]
    public async Task<UICommandResult> SaveEditAsync(string messageId, CancellationToken cancellationToken)
    {
        string? chatId = null;
        Chat? changed = null;
        var empty = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            if (_generating || _chat is null || _editingId != messageId || Messages.Held(messageId) is not ChatMessageItem item)
                return;

            var text = item.EditDraft.Trim();

            if (text.Length == 0)
            {
                empty = true;
                return;
            }

            var asNew = _editingNew;
            Chat previous = _chat;
            var at = asNew ? IndexOf(messageId) : -1;
            var greetingVariant = asNew && at == 0 && ChatEditing.IsRootGreeting(previous.Messages[0]);
            IReadOnlyList<ChatDraftSegment> greetingSegments = greetingVariant ? ChatComposer.Parse(text, previous.Messages[0].Role) : [];

            if (greetingVariant && greetingSegments.Count == 0)
            {
                empty = true;
                return;
            }

            _editingId = null;
            _editingNew = false;
            item.ShowEditor(null);

            chatId = OpenChatId;
            _chat = greetingVariant
                ? ChatEditing.AddGreetingVariant(previous, greetingSegments, DateTimeOffset.UtcNow)
                : asNew
                    ? ChatEditing.AddVariant(previous, messageId, new MessageVariant { Text = text }, null)
                    : ChatEditing.Edit(previous, messageId, text);
            changed = ReferenceEquals(_chat, previous) ? null : _chat;

            if (asNew && changed is not null && at >= 0)
            {
                SyncTailAfter(messageId, previous.Messages, at + 1);
                RefreshRealizedMessages();
                RefreshRealizedRecords();
            }

            RefreshVisuals();
            RefreshLoadedStatistics();
            ShowMessage(messageId);
            ShowLastActions();
        }, cancellationToken).ConfigureAwait(false);

        if (empty)
            return Notify("chatai.chat.edit.empty", UIColorStyle.Warning);

        if (changed is not null && chatId is not null)
            await WriteChatAsync(chatId, changed, cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok();
    }

    private int IndexOf(string messageId)
        => _chat is null ? -1 : ChatEditing.IndexOf(_chat.Messages, messageId);

    private void SyncTailAfter(string messageId, IReadOnlyList<ChatMessage> previousMessages, int dropFromIndex, bool cutAtLive = false)
    {
        if (Messages.Held(messageId) is null)
        {
            Messages.Reread(endsAtLive: cutAtLive);
            return;
        }

        for (var i = dropFromIndex; i < previousMessages.Count; i++)
        {
            var id = previousMessages[i].Id;
            _ = Messages.Drop(id);

            if (_editingId == id)
            {
                _editingId = null;
                _editingNew = false;
            }
        }

        if (cutAtLive)
        {
            Messages.CutAtLive();
            return;
        }

        if (_chat is null)
            return;

        var at = IndexOf(messageId);

        if (at < 0 || at >= _chat.Messages.Count - 1)
            return;

        var added = _chat.Messages.Count - (at + 1);

        if (!Messages.HasMoreAfter && Messages.Items.Count + added <= WindowSize)
        {
            for (var i = at + 1; i < _chat.Messages.Count; i++)
                Messages.Add(ItemOf(_chat.Messages[i]));
        }
        else
        {
            Messages.Reread();
        }
    }

    private void ShowMessage(string messageId)
    {
        if (_chat is not null && IndexOf(messageId) is >= 0 and var at && Messages.Held(messageId) is ChatMessageItem item)
            Show(item, _chat.Messages[at]);

        if (OpenChatId is string chatId && _chat is not null)
        {
            ChatMessage? last = _chat.Messages.Count == 0 ? null : _chat.Messages[^1];
            ShowLastWords(chatId, last?.Current.Text ?? string.Empty, lastIsGreeting: last?.Greeting == true);
        }
    }

    [UICommand]
    public async Task CancelEditAsync(string messageId, CancellationToken cancellationToken)
        => await Context.Runtime.InvokeAsync(() =>
        {
            if (_editingId == messageId)
            {
                _editingId = null;
                _editingNew = false;
            }

            Messages.Held(messageId)?.ShowEditor(null);
            RefreshRealizedRecords();
        }, cancellationToken).ConfigureAwait(false);

    [UICommand]
    public async Task<UICommandResult> MessageActionAsync(string action, string messageId, CancellationToken cancellationToken)
    {
        switch (action)
        {
            case RefreshAction:
                var followed = false;

                await Context.Runtime.InvokeAsync(() => followed = _chat is not null && _chat.Messages.Count > 0 && _chat.Messages[^1].Id != messageId, cancellationToken).ConfigureAwait(false);

                return followed ? await AskAsync(messageId, RefreshDialogKey, requireFollowing: true, cancellationToken).ConfigureAwait(false) : await ReplyAgainAsync(messageId, ReplyKind.Remake, cancellationToken).ConfigureAwait(false);

            case VariantAction:
                var greeting = false;

                await Context.Runtime.InvokeAsync(() => greeting = IsGreeting(messageId), cancellationToken).ConfigureAwait(false);

                return greeting ? await OpenEditorAsync(messageId, asNew: true, cancellationToken).ConfigureAwait(false) : await ReplyAgainAsync(messageId, ReplyKind.Variant, cancellationToken).ConfigureAwait(false);

            case DeleteFromAction:
                return await AskAsync(messageId, DeleteFromDialogKey, requireFollowing: true, cancellationToken).ConfigureAwait(false);

            case DeleteAction:
                return await AskAsync(messageId, DeleteDialogKey, requireFollowing: false, cancellationToken).ConfigureAwait(false);

            case BranchAction:
                return await BranchAsync(messageId, cancellationToken).ConfigureAwait(false);

            case InfoAction:
                return await OpenMessageInfoAsync(messageId, cancellationToken).ConfigureAwait(false);

            default:
                return UICommandResult.Ok();
        }
    }

    private async Task<UICommandResult> AskAsync(string messageId, string dialogKey, bool requireFollowing, CancellationToken cancellationToken)
    {
        var busy = false;
        var held = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;
            var index = !busy ? IndexOf(messageId) : -1;
            held = index >= 0 && (!requireFollowing || (_chat is not null && index < _chat.Messages.Count - 1));

            if (held)
                _askedId = messageId;
        }, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        return held ? UICommandResult.Ok([new OpenDialogEffect(dialogKey)]) : UICommandResult.Ok();
    }

    private async Task<UICommandResult> ReplyAgainAsync(string messageId, ReplyKind kind, CancellationToken cancellationToken)
    {
        (ActiveProfile? profile, UICommandResult? refusal) = await ReplyProfileAsync(cancellationToken).ConfigureAwait(false);

        if (profile is null)
            return refusal!;

        ReplyJob? job = null;
        var busy = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (busy || _chat is null || OpenChatId is not string chatId || IsGreeting(messageId))
                return;

            var at = IndexOf(messageId);

            if (at < 0 || _chat.Messages[at].Role != MessageRole.Character || (kind == ReplyKind.Continuation && at != _chat.Messages.Count - 1))
                return;

            ChatMessage message = _chat.Messages[at];
            ChatMessageItem item = Messages.Held(messageId) ?? ItemOf(message);

            if (kind != ReplyKind.Continuation)
            {
                item.Text = string.Empty;
                item.TokenCountVisibility = UIVisibility.Collapsed;
                item.ShowThought(null, _hideThoughts, thinking: false);
            }

            Chat preTurnChat = _chat;
            var trimmedRecords = false;

            if (kind is ReplyKind.Remake or ReplyKind.Continuation)
            {
                IReadOnlyList<ChatRecord> keptRecords = ChatRecords.DropInsertionsFrom(_chat.Messages, _chat.Records, at);
                IReadOnlyList<ChatVisual> keptVisuals = kind == ReplyKind.Remake ? ChatVisuals.DropFrom(_chat.Messages, _chat.Visuals, at) : _chat.Visuals;
                trimmedRecords = !ReferenceEquals(keptRecords, _chat.Records);

                if (trimmedRecords || !ReferenceEquals(keptVisuals, _chat.Visuals))
                    _chat = _chat with { Records = keptRecords, Visuals = keptVisuals };
            }

            job = BeginReply(profile, chatId, preTurnChat, kind, item, [.. _chat.Messages.Take(at)], kind == ReplyKind.Continuation ? message.Current.Text : null, persistInitialChat: false, npc: message.IsNpc, replySpeaker: NormalizeSpeaker(message.Speaker));
            RefreshVisuals();

            if (at < _chat.Messages.Count - 1)
                SyncTailAfter(messageId, _chat.Messages, at + 1, cutAtLive: true);

            if (trimmedRecords)
                RefreshRealizedRecords();
        }, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (job is not null)
            Context.Runtime.Start(lifetime => GenerateAsync(job, lifetime));

        return UICommandResult.Ok();
    }

    private async Task<UICommandResult> BranchAsync(string messageId, CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        Chat? chat = null;
        var busy = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (!busy && _chat is { Messages.Count: > 1 } current && IndexOf(messageId) is >= 0 and var at && at < current.Messages.Count - 1)
                chat = current;
        }, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (chat is null || await Chats.BranchAsync(chat, messageId, cancellationToken).ConfigureAwait(false) is not string branchId)
            return UICommandResult.Ok();

        await LoadChatsAsync(cancellationToken).ConfigureAwait(false);

        return await ShowChatAsync(branchId, cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task<UICommandResult> ExtraActionAsync(string action, CancellationToken cancellationToken)
    {
        if (await ChatActionAsync(action, cancellationToken).ConfigureAwait(false) is UICommandResult done)
            return done;

        string? lastId = null;

        await Context.Runtime.InvokeAsync(() => lastId = _chat is { Messages.Count: > 0 } chat ? chat.Messages[^1].Id : null, cancellationToken).ConfigureAwait(false);

        if (lastId is null)
            return UICommandResult.Ok();

        return action == ContinueAction
            ? await ReplyAgainAsync(lastId, ReplyKind.Continuation, cancellationToken).ConfigureAwait(false)
            : await MessageActionAsync(action, lastId, cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public Task<UICommandResult> PreviousVariantAsync(string messageId, CancellationToken cancellationToken)
        => ChooseAsync(messageId, -1, cancellationToken);

    [UICommand]
    public Task<UICommandResult> NextVariantAsync(string messageId, CancellationToken cancellationToken)
        => ChooseAsync(messageId, 1, cancellationToken);

    private async Task<UICommandResult> ChooseAsync(string messageId, int step, CancellationToken cancellationToken)
    {
        string? chatId = null;
        Chat? changed = null;
        var busy = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (busy || _chat is null)
                return;

            var at = IndexOf(messageId);

            if (at < 0)
                return;

            ChatMessage message = _chat.Messages[at];
            var index = message.Chosen + step;

            if (index < 0 || index >= message.Variants.Count)
                return;

            Chat previous = _chat;
            var followed = _chat.Messages[^1].Id != messageId || message.Variants[index].Tail is not null;

            chatId = OpenChatId;
            _chat = changed = ChatEditing.Choose(_chat, messageId, index);

            if (followed)
            {
                SyncTailAfter(messageId, previous.Messages, at + 1);
                RefreshRealizedMessages();
            }

            RefreshVisuals();
            RefreshRealizedRecords();
            RefreshLoadedStatistics();
            ShowMessage(messageId);
            ShowLastActions();
        }, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (changed is not null && chatId is not null)
            await WriteChatAsync(chatId, changed, cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok();
    }

    [UICommand]
    public Task<UICommandResult> DeleteMessageAsync(CancellationToken cancellationToken)
        => DeleteAsync(DeleteDialogKey, after: false, cancellationToken);

    [UICommand]
    public Task<UICommandResult> DeleteFromAsync(CancellationToken cancellationToken)
        => DeleteAsync(DeleteFromDialogKey, after: true, cancellationToken);

    private async Task<UICommandResult> DeleteAsync(string dialogKey, bool after, CancellationToken cancellationToken)
    {
        string? chatId = null;
        Chat? changed = null;

        await Context.Runtime.InvokeAsync(() =>
        {
            var messageId = _askedId;
            _askedId = null;

            if (_generating || _chat is null || messageId is null)
                return;

            var at = IndexOf(messageId);

            if (at < 0 || (after && at >= _chat.Messages.Count - 1))
                return;

            string[] gone = after ? [.. _chat.Messages.Skip(at + 1).Select(static message => message.Id)] : [_chat.Messages[at].Id];

            chatId = OpenChatId;
            _chat = changed = after ? ChatEditing.DeleteAfter(_chat, messageId) : ChatEditing.Delete(_chat, messageId);
            RefreshVisuals();
            RefreshRealizedRecords();
            RefreshLoadedStatistics();

            foreach (var id in gone)
            {
                _ = Messages.Drop(id);

                if (_editingId == id)
                {
                    _editingId = null;
                    _editingNew = false;
                }
            }

            if (_chat.Messages.Count > 0 && (Messages.Items.Count == 0 || (!after && at == 0) || (after && Messages.HasMoreAfter) || (Messages.HasMoreBefore && Messages.Items.Count < WindowSize / 2)))
                Messages.Reread();

            RefreshRealizedMessages();
            ShowMessage(messageId);
            ShowLastActions();
        }, cancellationToken).ConfigureAwait(false);

        if (changed is not null && chatId is not null)
        {
            await WriteChatAsync(chatId, changed, cancellationToken).ConfigureAwait(false);
            GalleryPictures.SweepUnreferencedChatMedia(Data, chatId, changed.Visuals);
        }

        return UICommandResult.Ok([new CloseDialogEffect(dialogKey)]);
    }

    [UICommand]
    public async Task<UICommandResult> RefreshMessageAsync(CancellationToken cancellationToken)
    {
        string? messageId = null;

        await Context.Runtime.InvokeAsync(() =>
        {
            messageId = _askedId;
            _askedId = null;
        }, cancellationToken).ConfigureAwait(false);

        UICommandResult result = messageId is null ? UICommandResult.Ok() : await ReplyAgainAsync(messageId, ReplyKind.Remake, cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok([.. result.Effects, new CloseDialogEffect(RefreshDialogKey)]);
    }
}
