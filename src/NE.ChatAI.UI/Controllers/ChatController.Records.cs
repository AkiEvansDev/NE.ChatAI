using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Hosting;
using NE.ChatAI.Scenarios;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

internal sealed partial class ChatController
{
    private void RefreshRealizedRecords()
    {
        Dictionary<string, int>? indexById = _chat is { Records.Count: > 0 } chat ? ChatEditing.IndexMap(chat.Messages) : null;

        foreach (ChatMessageItem item in Messages.Items)
            SyncRecords(item, indexById);
    }

    private void SyncRecords(ChatMessageItem item, Dictionary<string, int>? precomputedIndexMap = null)
    {
        List<(string Id, UIPhrase Title, string Text, bool Streaming, bool CanRefresh)> desired = [];
        var hideSavedInsertions = (ReferenceEquals(item, Messages.Live) && _liveKind is ReplyKind.Variant or ReplyKind.Remake or ReplyKind.Continuation)
            || (_editingId == item.Id && _editingNew);
        string? refreshingScenarioAtItem = null;

        if (_chat is { Records.Count: > 0 } chat)
        {
            Dictionary<string, int> indexById = precomputedIndexMap ?? ChatEditing.IndexMap(chat.Messages);

            for (var i = 0; i < chat.Records.Count; i++)
            {
                ChatRecord record = chat.Records[i];

                if (hideSavedInsertions && record.Replaces is not { Count: >= 2 })
                    continue;

                if (_generating && _hiddenBackupRecordIds.Contains(record.Id))
                    continue;

                if (ChatRecords.VisibleAnchorMessageId(record, chat.Messages, chat.Records, indexById) != item.Id)
                    continue;

                var recordName = ResolveRecordName(record);
                var canRefresh = HasKnownScenario(record.Scenario);

                if (_generating && _refreshingRecordId == record.Id)
                {
                    refreshingScenarioAtItem = record.Scenario;
                    var streamText = FindStreamingText(record.Scenario, item.Id, out _);
                    UIPhrase runningTitle = string.IsNullOrWhiteSpace(recordName)
                        ? UIPhrase.Of("chatai.scenarios.running", ("name", new UIPhrase("chatai.scenarios.record")))
                        : UIPhrase.Of("chatai.scenarios.running", ("name", recordName));
                    desired.Add((record.Id, runningTitle, streamText, true, canRefresh));
                    continue;
                }

                _ = FindStreamingText(record.Scenario, item.Id, out var overwrittenByStream);

                if (overwrittenByStream)
                    continue;

                desired.Add((record.Id, FormatRecordTitle(record, recordName), record.Text, false, canRefresh));
            }
        }

        for (var i = 0; i < _streamingRecords.Count; i++)
        {
            StreamingRecord stream = _streamingRecords[i];

            if (stream.AnchorMessageId == item.Id && !string.Equals(stream.ScenarioId, refreshingScenarioAtItem, StringComparison.Ordinal))
                desired.Add((stream.StreamId, UIPhrase.Of("chatai.scenarios.running", ("name", stream.ScenarioName)), stream.Text, true, false));
        }

        HashSet<string> kept = [with(StringComparer.Ordinal)];

        for (var i = 0; i < desired.Count; i++)
            _ = kept.Add(desired[i].Id);

        for (var i = item.Records.Count - 1; i >= 0; i--)
        {
            var existingId = item.Records[i].Id;

            if (!kept.Contains(existingId))
            {
                if (_editingRecordId == existingId)
                    _editingRecordId = null;

                _ = item.Records.Remove(existingId);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            (var id, UIPhrase title, var text, var streaming, var canRefresh) = desired[i];

            if (item.Records.TryGet(id, out ChatRecordItem? existing))
            {
                existing.Title = title;
                existing.Text = text;
                existing.SetCanRefresh(canRefresh);

                if (streaming)
                {
                    existing.ToolsVisibility = UIVisibility.Collapsed;
                    existing.EditorVisibility = UIVisibility.Collapsed;
                    existing.TextVisibility = UIVisibility.Visible;
                }
                else if (_editingRecordId != id)
                {
                    existing.ToolsVisibility = UIVisibility.Visible;
                    existing.EditorVisibility = UIVisibility.Collapsed;
                    existing.TextVisibility = UIVisibility.Visible;
                }

                if (!string.Equals(item.Records[i].Id, id, StringComparison.Ordinal))
                    _ = item.Records.Move(id, i);
            }
            else
            {
                ChatRecordItem created = new()
                {
                    Id = id,
                    Title = title,
                    Text = text,
                    ToolsVisibility = streaming ? UIVisibility.Collapsed : UIVisibility.Visible
                };
                created.SetCanRefresh(canRefresh);
                item.Records.Insert(i, created);
            }
        }

        item.SyncFooterVisibility();
    }

    private string FindStreamingText(string? scenarioId, string anchorMessageId, out bool hasStream)
    {
        hasStream = false;

        if (string.IsNullOrEmpty(scenarioId) || _streamingRecords.Count == 0)
            return string.Empty;

        for (var i = _streamingRecords.Count - 1; i >= 0; i--)
        {
            StreamingRecord stream = _streamingRecords[i];

            if (stream.AnchorMessageId == anchorMessageId && string.Equals(stream.ScenarioId, scenarioId, StringComparison.Ordinal))
            {
                hasStream = true;
                return stream.Text;
            }
        }

        return string.Empty;
    }

    private static UIPhrase FormatRecordTitle(ChatRecord record, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return record.Stale ? UIPhrase.Of("chatai.scenarios.stale-title", ("name", new UIPhrase("chatai.scenarios.record"))) : new UIPhrase("chatai.scenarios.record");

        return record.Stale ? UIPhrase.Of("chatai.scenarios.stale-title", ("name", name)) : UIPhrase.Text(name);
    }

    private string? ResolveRecordName(ChatRecord record)
    {
        if (record.Scenario is string scenarioId)
        {
            for (var i = 0; i < _knownScenarios.Count; i++)
            {
                if (_knownScenarios[i].Id == scenarioId)
                    return _knownScenarios[i].Document.Name;
            }
        }

        if (_chat is not null && record.Generation is string generationId)
        {
            for (var i = _chat.Generations.Count - 1; i >= 0; i--)
            {
                GenerationRecord generation = _chat.Generations[i];

                if (generation.Id == generationId && !string.IsNullOrWhiteSpace(generation.Purpose) && generation.Purpose != GenerationPurpose.Reply && generation.Purpose != GenerationPurpose.Impersonate)
                    return generation.Purpose;
            }
        }

        return string.IsNullOrWhiteSpace(record.Tag) ? null : record.Tag;
    }

    private void CloseOpenRecordEditor()
    {
        if (_editingRecordId is string openId)
        {
            FindRealizedRecordItem(openId)?.ShowEditor(null);
            _editingRecordId = null;
        }
    }

    private ChatRecordItem? FindRealizedRecordItem(string recordId)
    {
        foreach (ChatMessageItem messageItem in Messages.Items)
        {
            if (messageItem.Records.TryGet(recordId, out ChatRecordItem? recordItem))
                return recordItem;
        }

        return null;
    }

    [UICommand]
    public async Task<UICommandResult> EditRecordAsync(string recordId, CancellationToken cancellationToken)
    {
        var busy = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (busy || _chat?.Records.FirstOrDefault(record => record.Id == recordId) is not ChatRecord record)
                return;

            if (_editingId is string messageId)
            {
                Messages.Held(messageId)?.ShowEditor(null);
                _editingId = null;
                _editingNew = false;
            }

            if (_editingRecordId is string otherId && otherId != recordId)
                FindRealizedRecordItem(otherId)?.ShowEditor(null);

            _editingRecordId = recordId;
            FindRealizedRecordItem(recordId)?.ShowEditor(record.Text);
        }, cancellationToken).ConfigureAwait(false);

        return busy ? Notify("chatai.chat.busy", UIColorStyle.Info) : UICommandResult.Ok();
    }

    [UICommand]
    public async Task<UICommandResult> SaveRecordEditAsync(string recordId, CancellationToken cancellationToken)
    {
        string? chatId = null;
        Chat? changed = null;
        var empty = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            if (_generating || _chat is null || _editingRecordId != recordId || FindRealizedRecordItem(recordId) is not ChatRecordItem item)
                return;

            var text = item.EditDraft.Trim();

            if (text.Length == 0)
            {
                empty = true;
                return;
            }

            chatId = OpenChatId;
            _chat = changed = ChatRecords.Edit(_chat, recordId, text);
            _editingRecordId = null;
            item.ShowEditor(null);
            RefreshRealizedRecords();
        }, cancellationToken).ConfigureAwait(false);

        if (empty)
            return Notify("chatai.scenarios.record-empty", UIColorStyle.Warning);

        if (changed is not null && chatId is not null)
            await WriteChatAsync(chatId, changed, cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok();
    }

    [UICommand]
    public async Task CancelRecordEditAsync(string recordId, CancellationToken cancellationToken)
        => await Context.Runtime.InvokeAsync(() =>
        {
            if (_editingRecordId == recordId)
                _editingRecordId = null;

            FindRealizedRecordItem(recordId)?.ShowEditor(null);
        }, cancellationToken).ConfigureAwait(false);

    [UICommand]
    public Task<UICommandResult> RecordActionAsync(string action, string recordId, CancellationToken cancellationToken)
        => action switch
        {
            RefreshAction => RefreshRecordAsync(recordId, cancellationToken),
            DeleteAction => DeleteRecordAsync(recordId, cancellationToken),
            _ => Task.FromResult(UICommandResult.Ok())
        };

    private async Task<UICommandResult> RefreshRecordAsync(string recordId, CancellationToken cancellationToken)
    {
        string? scenarioId = null;
        var busy = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (!busy && _chat?.Records.FirstOrDefault(record => record.Id == recordId) is ChatRecord record)
                scenarioId = record.Scenario;
        }, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (string.IsNullOrWhiteSpace(scenarioId) || !Slug.IsValidId(scenarioId) || await Data.Scenarios.ReadAsync(scenarioId, cancellationToken).ConfigureAwait(false) is not Scenario scenario || scenario.System)
            return UICommandResult.Ok();

        string? chatId = null;
        string? anchorId = null;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (busy || _chat is null || OpenChatId is null)
                return;

            if (_chat.Records.FirstOrDefault(record => record.Id == recordId) is not ChatRecord record || record.Scenario != scenarioId)
                return;

            if (ChatRecords.AnchorMessageId(record, _chat.Messages) is not string resolvedAnchor || ChatEditing.IndexOf(_chat.Messages, resolvedAnchor) < 0)
                return;

            chatId = OpenChatId;
            anchorId = resolvedAnchor;
            _refreshingRecordId = recordId;
            EnterGeneratingState(_chat);
            RefreshRealizedRecords();
        }, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (chatId is not null && anchorId is not null)
        {
            StoredDocument<Scenario> stored = new(scenarioId, scenario);
            Context.Runtime.Start(lifetime => RunRefreshRecordJobAsync(chatId, recordId, anchorId, stored, lifetime));
        }

        return UICommandResult.Ok();
    }

    private async Task RunRefreshRecordJobAsync(string chatId, string recordId, string anchorId, StoredDocument<Scenario> scenario, CancellationToken lifetime)
    {
        using IDisposable originScope = TrackWriteOrigin();
        using CancellationTokenSource generation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        ModelClients clients = Context.Services.GetRequiredService<ModelClients>();
        Chat? scopedChat = null;
        string? originalTag = null;
        var initialDraft = string.Empty;

        try
        {
            await Context.Runtime.InvokeAsync(() =>
            {
                _generation = generation;
                initialDraft = Draft;

                if (_chat is null || OpenChatId != chatId)
                    return;

                var anchorIndex = ChatEditing.IndexOf(_chat.Messages, anchorId);

                if (anchorIndex < 0 || _chat.Records.FirstOrDefault(record => record.Id == recordId) is not ChatRecord target)
                    return;

                originalTag = string.IsNullOrWhiteSpace(target.Tag) ? null : target.Tag.Trim();
                scopedChat = anchorIndex == _chat.Messages.Count - 1
                    ? _chat
                    : _chat with { Messages = [.. _chat.Messages.Take(anchorIndex + 1)] };
            }, lifetime).ConfigureAwait(false);

            if (scopedChat is null)
                return;

            ScenarioExecutionOutcome outcome = await ScenarioExecutor.RunOnChatAsync(
                Context.Services,
                Data,
                clients,
                scopedChat,
                scenario,
                _activeGenerations,
                (nodeId, streamAnchorId, text, thought) => OnScenarioStreamChunkAsync(scenario.Id, scenario.Document.Name, nodeId, streamAnchorId, text, thought),
                generation.Token,
                initialDraft,
                onDraftChunkAsync: null,
                chatId,
                bypassGates: true
            ).ConfigureAwait(false);

            if (outcome.Cancelled || !outcome.Succeeded)
            {
                await Context.Runtime.InvokeAsync(() =>
                {
                    _refreshingRecordId = null;
                    ClearScenarioStreams(scenario.Id);
                    RefreshRealizedRecords();
                }, CancellationToken.None).ConfigureAwait(false);

                if (!outcome.Cancelled)
                {
                    UIPhrase failure = FormatScenarioFailure(scenario.Document.Name, outcome.Error);
                    await Context.SendEffectsToAllAsync([new ShowNotificationEffect(failure, UIColorStyle.Danger)], CancellationToken.None).ConfigureAwait(false);
                }

                return;
            }

            Chat? updatedChat = null;

            await Context.Runtime.InvokeAsync(() =>
            {
                _refreshingRecordId = null;
                ClearScenarioStreams(scenario.Id);

                if (_chat is null || OpenChatId != chatId)
                    return;

                if (outcome.Delta.Visuals is { Count: > 0 } stagedVisuals)
                {
                    for (var i = 0; i < stagedVisuals.Count; i++)
                    {
                        if (stagedVisuals[i].Target == ChatVisualTarget.Stage && !string.IsNullOrWhiteSpace(stagedVisuals[i].Image))
                        {
                            _stageHiddenByUser = false;
                            break;
                        }
                    }
                }

                _chat = updatedChat = ApplyRefreshedRecordDelta(_chat, recordId, originalTag, outcome.Delta);
                RefreshVisuals();
                RefreshRealizedRecords();
                RefreshLoadedStatistics();
            }, CancellationToken.None).ConfigureAwait(false);

            if (updatedChat is not null && Data.Chats.Exists(chatId))
            {
                if (await TryWriteChatAsync(chatId, updatedChat, CancellationToken.None).ConfigureAwait(false))
                    GalleryPictures.SweepUnreferencedChatMedia(Data, chatId, updatedChat.Visuals);
            }
        }
        finally
        {
            if (lifetime.IsCancellationRequested)
                await _activeGenerations.AbortAllAsync(exception => Context.Logger.LogBackendFailure(exception), CancellationToken.None).ConfigureAwait(false);
            else
                await ReleaseGenerationAsync().ConfigureAwait(false);
        }
    }

    private static Chat ApplyRefreshedRecordDelta(Chat currentChat, string recordId, string? originalTag, ScenarioDelta delta)
    {
        if (delta.Records.Count == 0)
            return delta.ApplyTo(currentChat);

        var targetIndex = 0;

        for (var i = 0; i < delta.Records.Count; i++)
        {
            var candidateTag = string.IsNullOrWhiteSpace(delta.Records[i].Tag) ? null : delta.Records[i].Tag!.Trim();

            if (string.Equals(candidateTag, originalTag, StringComparison.Ordinal))
            {
                targetIndex = i;
                break;
            }
        }

        List<ChatRecord> records = [.. delta.Records];
        records[targetIndex] = records[targetIndex] with { Id = recordId };
        Chat withoutOld = currentChat with { Records = [.. currentChat.Records.Where(record => record.Id != recordId)] };

        return (delta with { Records = records }).ApplyTo(withoutOld);
    }

    [UICommand]
    public async Task<UICommandResult> DeleteRecordAsync(string recordId, CancellationToken cancellationToken)
    {
        string? chatId = null;
        Chat? changed = null;
        var busy = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (busy || _chat is null)
                return;

            if (_editingRecordId == recordId)
                _editingRecordId = null;

            chatId = OpenChatId;
            _chat = changed = ChatRecords.Delete(_chat, recordId);
            RefreshRealizedRecords();
            RefreshLoadedStatistics();
        }, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (changed is not null && chatId is not null)
            await WriteChatAsync(chatId, changed, cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok();
    }
}
