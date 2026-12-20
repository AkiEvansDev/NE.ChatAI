using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Connections;
using NE.ChatAI.Hosting;
using NE.ChatAI.Scenarios;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

/// <summary>One scenario record shown as a folded block under the message it follows or replaces up to.</summary>
internal sealed partial class ChatRecordItem : RecursiveObservable, IBindableItem, IContentItem
{
    [RecursiveMember(false)]
    public required string Id { get; init; }

    public bool IsContent => true;

    [RecursiveMember]
    public partial UIPhrase Title { get; set; } = new("chatai.scenarios.record");

    [RecursiveMember]
    public partial string Text { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility TextVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember]
    public partial string EditDraft { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility EditorVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility ToolsVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember(false)]
    public RecursiveCollection<MenuItem> Actions { get; } =
    [
        UIMenuItems.Refresh(ChatController.RefreshAction),
        UIMenuItems.Delete(ChatController.DeleteAction)
    ];

    public void ShowEditor(string? draft)
    {
        EditDraft = draft ?? string.Empty;
        TextVisibility = draft is null ? UIVisibility.Visible : UIVisibility.Collapsed;
        EditorVisibility = draft is null ? UIVisibility.Collapsed : UIVisibility.Visible;
        ToolsVisibility = TextVisibility;
    }

    public void SetCanRefresh(bool canRefresh)
    {
        if (Actions.TryGet(ChatController.RefreshAction, out MenuItem? refresh))
            refresh.Enabled = canRefresh;
    }
}

/// <summary>Scenario menus, manual and triggered batch execution, live record/draft streaming, and inline record editing.</summary>
internal sealed partial class ChatController
{
    public const string MessageRecordsId = "chatai-message-records";
    public const string ScenariosAction = "scenarios";
    public const string ImpersonateAction = "impersonate";
    public const string EditScenariosAction = "scenarios:edit";
    public const string ScenarioTogglePrefix = "scenario-toggle:";
    public const string ScenarioRunPrefix = "scenario-run:";
    public const string PinnedScenarioPrefix = "scenario-pinned:";
    public const string SlashSceneKey = "role:scene";
    public const string SlashUserKey = "role:user";
    public const string SlashCharacterKey = "role:char";
    public const string SlashNpcKey = "role:npc";
    private const string StreamRecordPrefix = "__scenario_stream__:";

    private List<StoredDocument<Scenario>> _knownScenarios = [];
    private string? _editingRecordId;
    private string? _refreshingRecordId;
    private readonly List<StreamingRecord> _streamingRecords = [];
    private string? _draftGenerationId;
    private readonly List<string> _draftContinuations = [];
    private readonly HashSet<string> _hiddenBackupRecordIds = [with(StringComparer.Ordinal)];

    [RecursiveMember]
    public partial IReadOnlyList<UITextTriggerItem> SlashItems { get; set; } = [];

    private void RebuildScenarioMenu()
    {
        var canManage = !_generating;
        var canRun = canManage && _chat is not null;

        for (var i = Extras.Count - 1; i >= 0; i--)
        {
            if (Extras[i].Id.StartsWith(PinnedScenarioPrefix, StringComparison.Ordinal))
                Extras.RemoveAt(i);
        }

        var insertAt = 0;

        for (var i = 0; i < Extras.Count; i++)
        {
            if (Extras[i].Id == ImpersonateAction)
            {
                insertAt = i + 1;
                break;
            }
        }

        for (var i = 0; i < _knownScenarios.Count; i++)
        {
            StoredDocument<Scenario> stored = _knownScenarios[i];

            if (stored.Document.System || !stored.Document.Pinned)
                continue;

            Extras.Insert(insertAt++, new MenuItem
            {
                Id = PinnedScenarioPrefix + stored.Id,
                Title = stored.Document.Name,
                IsContent = true,
                Icon = AppIcons.Outline(AppIcons.Run),
                Enabled = canRun
            });
        }

        MenuItem menu = ExtraOf(ScenariosAction);

        menu.Enabled = canManage;
        menu.Items.Clear();

        var hasBuiltIn = _knownScenarios.Any(static stored => !stored.Document.System && DefaultDocuments.IsBuiltIn(stored.Id));
        var hasCustom = _knownScenarios.Any(static stored => !stored.Document.System && !DefaultDocuments.IsBuiltIn(stored.Id));

        for (var i = 0; i < _knownScenarios.Count; i++)
        {
            StoredDocument<Scenario> stored = _knownScenarios[i];

            if (stored.Document.System || !DefaultDocuments.IsBuiltIn(stored.Id))
                continue;

            menu.Items.Add(new MenuItem
            {
                Id = ScenarioTogglePrefix + stored.Id,
                Title = stored.Document.Name,
                IsContent = true,
                Kind = UIMenuItemKind.Check,
                Checked = stored.Document.Enabled,
                Enabled = canManage
            });
        }

        if (hasBuiltIn && hasCustom)
            menu.Items.Add(new MenuItem { Id = "scenarios-toggle-custom-separator", Kind = UIMenuItemKind.Separator });

        for (var i = 0; i < _knownScenarios.Count; i++)
        {
            StoredDocument<Scenario> stored = _knownScenarios[i];

            if (stored.Document.System || DefaultDocuments.IsBuiltIn(stored.Id))
                continue;

            menu.Items.Add(new MenuItem
            {
                Id = ScenarioTogglePrefix + stored.Id,
                Title = stored.Document.Name,
                IsContent = true,
                Kind = UIMenuItemKind.Check,
                Checked = stored.Document.Enabled,
                Enabled = canManage
            });
        }

        if (hasBuiltIn || hasCustom)
        {
            menu.Items.Add(new MenuItem { Id = "scenarios-run-separator", Kind = UIMenuItemKind.Separator });
            menu.Items.Add(new MenuItem { Id = "scenarios-run-header", Title = "chatai.scenarios.run-now", Kind = UIMenuItemKind.Header });

            for (var i = 0; i < _knownScenarios.Count; i++)
            {
                StoredDocument<Scenario> stored = _knownScenarios[i];

                if (stored.Document.System || !DefaultDocuments.IsBuiltIn(stored.Id))
                    continue;

                menu.Items.Add(new MenuItem
                {
                    Id = ScenarioRunPrefix + stored.Id,
                    Title = stored.Document.Name,
                    IsContent = true,
                    Icon = AppIcons.Outline(AppIcons.Run),
                    Enabled = canRun
                });
            }

            if (hasBuiltIn && hasCustom)
                menu.Items.Add(new MenuItem { Id = "scenarios-run-custom-separator", Kind = UIMenuItemKind.Separator });

            for (var i = 0; i < _knownScenarios.Count; i++)
            {
                StoredDocument<Scenario> stored = _knownScenarios[i];

                if (stored.Document.System || DefaultDocuments.IsBuiltIn(stored.Id))
                    continue;

                menu.Items.Add(new MenuItem
                {
                    Id = ScenarioRunPrefix + stored.Id,
                    Title = stored.Document.Name,
                    IsContent = true,
                    Icon = AppIcons.Outline(AppIcons.Run),
                    Enabled = canRun
                });
            }

            menu.Items.Add(new MenuItem { Id = "scenarios-edit-separator", Kind = UIMenuItemKind.Separator });
        }

        menu.Items.Add(new MenuItem
        {
            Id = EditScenariosAction,
            Title = "chatai.scenarios.edit",
            Icon = AppIcons.Outline(AppIcons.Scenarios),
            Url = AppRoutes.Scenarios,
            Enabled = canManage
        });

        RebuildSlashItems();
    }

    private void RebuildSlashItems()
    {
        if (_generating || _chat is null)
        {
            if (SlashItems.Count > 0)
                SlashItems = [];

            return;
        }

        var scenarioDescription = Context.Translate("chatai.chat.slash.scenario");
        List<UITextTriggerItem> items =
        [
            new UITextTriggerItem(SlashSceneKey, ChatComposer.SceneCommand, Context.Translate("chatai.chat.slash.scene"), AppIcons.Outline(AppIcons.Scene)),
            new UITextTriggerItem(SlashUserKey, ChatComposer.UserCommand, Context.Translate("chatai.chat.slash.user"), AppIcons.Outline(AppIcons.Persona)),
            new UITextTriggerItem(SlashCharacterKey, ChatComposer.CharacterCommand, Context.Translate("chatai.chat.slash.char"), AppIcons.Outline(AppIcons.Chats)),
            new UITextTriggerItem(SlashNpcKey, ChatComposer.NpcCommand, Context.Translate("chatai.chat.slash.npc"), AppIcons.Outline(AppIcons.Npc)),
            new UITextTriggerItem(ImpersonateAction, ImpersonateAction, Context.Translate("chatai.chat.extras.impersonate"), AppIcons.Outline(AppIcons.Impersonate), insertText: string.Empty)
        ];

        for (var i = 0; i < _knownScenarios.Count; i++)
        {
            StoredDocument<Scenario> stored = _knownScenarios[i];

            if (!stored.Document.System && DefaultDocuments.IsBuiltIn(stored.Id))
                items.Add(new UITextTriggerItem(ScenarioRunPrefix + stored.Id, stored.Document.Name, scenarioDescription, AppIcons.Outline(AppIcons.Scenarios), insertText: string.Empty));
        }

        for (var i = 0; i < _knownScenarios.Count; i++)
        {
            StoredDocument<Scenario> stored = _knownScenarios[i];

            if (!stored.Document.System && !DefaultDocuments.IsBuiltIn(stored.Id))
                items.Add(new UITextTriggerItem(ScenarioRunPrefix + stored.Id, stored.Document.Name, scenarioDescription, AppIcons.Outline(AppIcons.Scenarios), insertText: string.Empty));
        }

        SlashItems = items;
    }

    private void RefreshScenarioMenuEnabled()
    {
        var canManage = !_generating;
        var canRun = canManage && _chat is not null;
        MenuItem menu = ExtraOf(ScenariosAction);

        menu.Enabled = canManage;

        for (var i = 0; i < menu.Items.Count; i++)
        {
            MenuItem item = menu.Items[i];

            if (item.Kind is UIMenuItemKind.Separator or UIMenuItemKind.Header)
                continue;

            item.Enabled = item.Id.StartsWith(ScenarioRunPrefix, StringComparison.Ordinal) ? canRun : canManage;
        }

        RebuildSlashItems();
    }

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

    private bool HasKnownScenario(string? scenarioId)
    {
        if (string.IsNullOrWhiteSpace(scenarioId))
            return false;

        for (var i = 0; i < _knownScenarios.Count; i++)
        {
            if (_knownScenarios[i].Id == scenarioId && !_knownScenarios[i].Document.System)
                return true;
        }

        return false;
    }

    private async Task<UICommandResult?> ScenarioActionAsync(string action, CancellationToken cancellationToken)
    {
        if (action == ImpersonateAction)
            return await ImpersonateAsync(cancellationToken).ConfigureAwait(false);

        if (action.StartsWith(ScenarioTogglePrefix, StringComparison.Ordinal))
            return await ToggleScenarioAsync(action[ScenarioTogglePrefix.Length..], cancellationToken).ConfigureAwait(false);

        if (action.StartsWith(PinnedScenarioPrefix, StringComparison.Ordinal))
            return await RunScenarioByHandAsync(action[PinnedScenarioPrefix.Length..], cancellationToken).ConfigureAwait(false);

        if (action.StartsWith(ScenarioRunPrefix, StringComparison.Ordinal))
            return await RunScenarioByHandAsync(action[ScenarioRunPrefix.Length..], cancellationToken).ConfigureAwait(false);

        return null;
    }

    [UICommand]
    public async Task<UICommandResult> SelectSlashItemAsync(string key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(key) || key.StartsWith("role:", StringComparison.Ordinal))
            return UICommandResult.Ok();

        if (key == ImpersonateAction)
            return await ImpersonateAsync(cancellationToken).ConfigureAwait(false);

        if (key.StartsWith(ScenarioRunPrefix, StringComparison.Ordinal))
            return await RunScenarioByHandAsync(key[ScenarioRunPrefix.Length..], cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok();
    }

    private async Task<UICommandResult> ImpersonateAsync(CancellationToken cancellationToken)
    {
        _ = await DefaultDocuments.EnsureScenarioAsync(Data, DefaultDocuments.ImpersonateScenarioId, cancellationToken).ConfigureAwait(false);

        return await RunScenarioByHandAsync(DefaultDocuments.ImpersonateScenarioId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<UICommandResult> RunScenarioByHandAsync(string scenarioId, CancellationToken cancellationToken)
    {
        if (!Slug.IsValidId(scenarioId) || await Data.Scenarios.ReadAsync(scenarioId, cancellationToken).ConfigureAwait(false) is not Scenario scenario)
            return UICommandResult.Ok();

        string? chatId = null;
        var busy = false;
        var noChat = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            busy = _generating;

            if (busy)
                return;

            if (_chat is null || OpenChatId is null)
            {
                noChat = true;
                return;
            }

            chatId = OpenChatId;
            EnterGeneratingState(_chat);
        }, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (noChat)
            return Notify("chatai.chat.none", UIColorStyle.Info);

        if (chatId is not null)
        {
            StoredDocument<Scenario> stored = new(scenarioId, scenario);
            Context.Runtime.Start(lifetime => RunManualScenarioJobAsync(chatId, stored, lifetime));
        }

        return UICommandResult.Ok();
    }

    private void CaptureHiddenBackupRecords(Chat chat)
    {
        _hiddenBackupRecordIds.Clear();

        if (chat.Records.Count == 0 || chat.Messages.Count == 0)
            return;

        Dictionary<string, int> indexById = ChatEditing.IndexMap(chat.Messages);

        for (var i = 0; i < chat.Records.Count; i++)
        {
            ChatRecord record = chat.Records[i];

            if (ChatRecords.AnchorMessageId(record, chat.Messages) is not null
                && ChatRecords.VisibleAnchorMessageId(record, chat.Messages, chat.Records, indexById) is null)
            {
                _ = _hiddenBackupRecordIds.Add(record.Id);
            }
        }
    }

    private async Task RunManualScenarioJobAsync(string chatId, StoredDocument<Scenario> scenario, CancellationToken lifetime)
    {
        using IDisposable originScope = TrackWriteOrigin();
        using CancellationTokenSource generation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Chat? startChat = null;

        try
        {
            await Context.Runtime.InvokeAsync(() =>
            {
                _generation = generation;
                startChat = _chat;
            }, lifetime).ConfigureAwait(false);

            if (startChat is not null)
                _ = await RunScenarioBatchOnOpenChatAsync(chatId, startChat, [scenario], bypassGates: true, commitImmediately: true, preTurnChat: null, generation.Token).ConfigureAwait(false);
        }
        finally
        {
            if (lifetime.IsCancellationRequested)
                await _activeGenerations.AbortAllAsync(exception => Context.Logger.LogBackendFailure(exception), CancellationToken.None).ConfigureAwait(false);
            else
                await ReleaseGenerationAsync().ConfigureAwait(false);
        }
    }

    private async Task<UICommandResult> ToggleScenarioAsync(string scenarioId, CancellationToken cancellationToken)
    {
        var busy = false;

        await Context.Runtime.InvokeAsync(() => busy = _generating, cancellationToken).ConfigureAwait(false);

        if (busy)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (!Slug.IsValidId(scenarioId) || await Data.Scenarios.ReadAsync(scenarioId, cancellationToken).ConfigureAwait(false) is not Scenario scenario)
            return UICommandResult.Ok();

        Scenario updated = scenario with { Enabled = !scenario.Enabled };
        await Data.Scenarios.WriteAsync(scenarioId, updated, cancellationToken).ConfigureAwait(false);

        await Context.Runtime.InvokeAsync(() =>
        {
            var toggleId = ScenarioTogglePrefix + scenarioId;
            MenuItem menu = ExtraOf(ScenariosAction);

            for (var i = 0; i < _knownScenarios.Count; i++)
            {
                if (_knownScenarios[i].Id == scenarioId)
                    _knownScenarios[i] = new StoredDocument<Scenario>(scenarioId, updated);
            }

            if (menu.Items.TryGet(toggleId, out MenuItem? item))
                item.Checked = updated.Enabled;
        }, cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok();
    }

    private async Task<List<StoredDocument<Scenario>>> CandidatesForAsync(ScenarioTriggerKind kind, CancellationToken cancellationToken)
    {
        List<StoredDocument<Scenario>> ordered = ScenarioExecutor.Order((await Data.Scenarios.ListAsync(cancellationToken).ConfigureAwait(false)).Items);
        List<StoredDocument<Scenario>> candidates = [];

        for (var i = 0; i < ordered.Count; i++)
        {
            StoredDocument<Scenario> stored = ordered[i];

            if (!stored.Document.System && stored.Document.Enabled && stored.Document.Trigger.Kind == kind)
                candidates.Add(stored);
        }

        return candidates;
    }

    private Task<ScenarioBatchResult> RunBeforeSendBatchAsync(BeforeSendJob beforeJob, Chat startChat, CancellationToken cancellationToken)
        => RunScenarioBatchOnOpenChatAsync(
            beforeJob.ChatId,
            startChat,
            beforeJob.Scenarios,
            bypassGates: false,
            commitImmediately: false,
            startChat,
            cancellationToken,
            (beforeJob.CleanDraft, beforeJob.RawDraft, beforeJob.InitialDraftGenerationId, beforeJob.InitialContinuations)
        );

    private async Task<ScenarioBatchResult> RunScenarioBatchOnOpenChatAsync(string chatId, Chat startChat, IReadOnlyList<StoredDocument<Scenario>> scenarios, bool bypassGates, bool commitImmediately, Chat? preTurnChat, CancellationToken cancellationToken, (string Draft, string RestoreDraft, string? GenerationId, IReadOnlyList<string> Continuations)? capturedDraft = null)
    {
        ModelClients clients = Context.Services.GetRequiredService<ModelClients>();
        var initialDraft = string.Empty;
        var restoreDraft = string.Empty;
        string? initialDraftGen = null;
        List<string> initialContinuations = [];

        if (capturedDraft is var (capturedText, capturedRestore, capturedGen, capturedCont))
        {
            initialDraft = capturedText;
            restoreDraft = capturedRestore;
            initialDraftGen = capturedGen;
            initialContinuations = [.. capturedCont];
        }
        else
        {
            await Context.Runtime.InvokeAsync(() =>
            {
                initialDraft = Draft;
                restoreDraft = Draft;
                initialDraftGen = _draftGenerationId;
                initialContinuations = [.. _draftContinuations];
            }, CancellationToken.None).ConfigureAwait(false);
        }

        DraftStreamState draftState = new(initialDraft, restoreDraft, initialDraftGen, initialContinuations);
        var allSucceeded = true;

        ScenarioBatchCallbacks callbacks = new()
        {
            ActiveGenerations = _activeGenerations,
            BypassGates = bypassGates,
            PreTurnChat = preTurnChat,
            OnStreamChunkAsync = (scenario, nodeId, anchorId, text, thought) => OnScenarioStreamChunkAsync(scenario.Id, scenario.Document.Name, nodeId, anchorId, text, thought),
            OnDraftChunkAsync = commitImmediately ? (scenario, partial) => OnScenarioDraftChunkAsync(draftState, scenario.Id, partial) : null,
            OnScenarioFinishedAsync = async (scenario, outcome, liveChat) =>
            {
                if (!outcome.Succeeded || outcome.Cancelled)
                    allSucceeded = false;

                await OnScenarioFinishedAsync(chatId, draftState, initialDraftGen, initialContinuations, commitImmediately, scenario, outcome, liveChat).ConfigureAwait(false);
            }
        };

        Chat updated = await ScenarioExecutor.RunBatchAsync(Context.Services, Data, clients, startChat, scenarios, callbacks, cancellationToken, initialDraft, chatId).ConfigureAwait(false);
        var succeeded = allSucceeded && !cancellationToken.IsCancellationRequested;

        if (!commitImmediately && !succeeded)
        {
            await Context.Runtime.InvokeAsync(() =>
            {
                RestoreDraft(restoreDraft, initialDraftGen, initialContinuations);
                _streamingRecords.Clear();
                RefreshRealizedRecords();
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return new ScenarioBatchResult(updated, succeeded, draftState.CommittedDraft, draftState.DraftGenerationId, draftState.DraftContinuations, draftState.ReopenStage);
    }

    private void RestoreDraft(string draft, string? generationId, IReadOnlyList<string> continuations)
    {
        if (string.IsNullOrEmpty(Draft))
        {
            Draft = draft;
            _draftGenerationId = generationId;
            _draftContinuations.Clear();
            _draftContinuations.AddRange(continuations);
        }
    }

    private void ApplyCommittedBeforeSendBatch(ScenarioBatchResult batch)
    {
        _chat = batch.Chat;
        _streamingRecords.Clear();
        _draftGenerationId = batch.DraftGenerationId;
        _draftContinuations.Clear();
        _draftContinuations.AddRange(batch.DraftContinuations);

        if (batch.ReopenStage)
            _stageHiddenByUser = false;
    }

    private async ValueTask OnScenarioStreamChunkAsync(string scenarioId, string scenarioName, string nodeId, string anchorMessageId, string text, string thought)
    {
        var shown = text.Length > 0 ? text : thought;
        var streamId = $"{StreamRecordPrefix}{scenarioId}:{nodeId}";

        await Context.Runtime.InvokeAsync(() =>
        {
            string? previousAnchorId = null;
            var updated = false;

            for (var i = 0; i < _streamingRecords.Count; i++)
            {
                if (_streamingRecords[i].StreamId != streamId)
                    continue;

                previousAnchorId = _streamingRecords[i].AnchorMessageId;
                _streamingRecords[i] = new StreamingRecord(streamId, scenarioId, anchorMessageId, scenarioName, shown);
                updated = true;
                break;
            }

            if (!updated)
                _streamingRecords.Add(new StreamingRecord(streamId, scenarioId, anchorMessageId, scenarioName, shown));

            if (previousAnchorId is not null && previousAnchorId != anchorMessageId && Messages.Held(previousAnchorId) is ChatMessageItem previousItem)
                SyncRecords(previousItem);

            if (Messages.Held(anchorMessageId) is ChatMessageItem item)
            {
                if (previousAnchorId == anchorMessageId && item.Records.TryGet(streamId, out ChatRecordItem? existingStream))
                    existingStream.Text = shown;
                else if (previousAnchorId == anchorMessageId && _refreshingRecordId is string refreshingId && item.Records.TryGet(refreshingId, out ChatRecordItem? refreshingItem))
                    refreshingItem.Text = shown;
                else
                    SyncRecords(item);
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private async ValueTask OnScenarioDraftChunkAsync(DraftStreamState draftState, string scenarioId, string partialDraft)
        => await Context.Runtime.InvokeAsync(() =>
        {
            draftState.StreamingScenarioId = scenarioId;
            Draft = partialDraft;
        }, CancellationToken.None).ConfigureAwait(false);

    private async ValueTask OnScenarioFinishedAsync(string chatId, DraftStreamState draftState, string? initialDraftGen, IReadOnlyList<string> initialContinuations, bool commitImmediately, StoredDocument<Scenario> scenario, ScenarioExecutionOutcome outcome, Chat liveChat)
    {
        if (outcome.Cancelled || !outcome.Succeeded)
        {
            await Context.Runtime.InvokeAsync(() =>
            {
                if (!commitImmediately)
                {
                    RestoreDraft(draftState.RestoreDraft, initialDraftGen, initialContinuations);
                    draftState.StreamingScenarioId = null;
                }
                else if (draftState.StreamingScenarioId == scenario.Id)
                {
                    Draft = draftState.CommittedDraft;
                    draftState.StreamingScenarioId = null;
                }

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

        await Context.Runtime.InvokeAsync(() =>
        {
            if (commitImmediately)
                ClearScenarioStreams(scenario.Id);

            if (_chat is null || OpenChatId != chatId)
                return;

            if (outcome.Delta.Draft is string stagedDraft)
            {
                draftState.ApplyDraft(stagedDraft, outcome.Delta.DraftGenerationId, outcome.Delta.DraftContinued);

                if (commitImmediately)
                {
                    Draft = stagedDraft;
                    _draftGenerationId = draftState.DraftGenerationId;
                    _draftContinuations.Clear();
                    _draftContinuations.AddRange(draftState.DraftContinuations);
                }
            }

            if (outcome.Delta.Visuals is { Count: > 0 } stagedVisuals)
            {
                for (var i = 0; i < stagedVisuals.Count; i++)
                {
                    if (stagedVisuals[i].Target == ChatVisualTarget.Stage && !string.IsNullOrWhiteSpace(stagedVisuals[i].Image))
                    {
                        draftState.ReopenStage = true;

                        if (commitImmediately)
                            _stageHiddenByUser = false;

                        break;
                    }
                }
            }

            if (commitImmediately)
            {
                _chat = liveChat;
                RefreshVisuals();
                RefreshLoadedStatistics();
            }

            RefreshRealizedRecords();
        }, CancellationToken.None).ConfigureAwait(false);

        if (commitImmediately && Data.Chats.Exists(chatId))
        {
            if (await TryWriteChatAsync(chatId, liveChat, CancellationToken.None).ConfigureAwait(false))
                GalleryPictures.SweepUnreferencedChatMedia(Data, chatId, liveChat.Visuals);
        }
    }

    private void ClearScenarioStreams(string scenarioId)
    {
        for (var i = _streamingRecords.Count - 1; i >= 0; i--)
        {
            if (_streamingRecords[i].ScenarioId == scenarioId)
                _streamingRecords.RemoveAt(i);
        }
    }

    private static UIPhrase FormatScenarioFailure(string scenarioName, UIPhrase? error)
        => UIPhrase.Of("chatai.scenarios.failed", ("name", scenarioName), ("error", error ?? UIPhrase.Text("Error")));

    private async Task ReleaseGenerationAsync()
    {
        await Context.Runtime.InvokeAsync(() =>
        {
            var refreshRecords = _streamingRecords.Count > 0 || _hiddenBackupRecordIds.Count > 0 || _refreshingRecordId is not null;
            Activity.Clear(this);
            _streamingRecords.Clear();
            _refreshingRecordId = null;
            _generating = false;
            _generation = null;
            _hiddenBackupRecordIds.Clear();
            MessageToolsEnabled = true;
            RecordActionsVisibility = UIVisibility.Visible;
            ShowSendButton(stops: false);

            if (refreshRecords)
                RefreshRealizedRecords();

            ShowLastActions();
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RunTriggeredScenariosAsync(ReplyJob job, Chat afterReplyChat, List<StoredDocument<Scenario>> candidates, CancellationToken cancellationToken)
        => _ = await RunScenarioBatchOnOpenChatAsync(job.ChatId, afterReplyChat, candidates, bypassGates: false, commitImmediately: true, job.PreTurnChat, cancellationToken).ConfigureAwait(false);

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

    private sealed record StreamingRecord(string StreamId, string ScenarioId, string AnchorMessageId, string ScenarioName, string Text);

    private sealed record ScenarioBatchResult(Chat Chat, bool AllSucceeded, string FinalDraft, string? DraftGenerationId, IReadOnlyList<string> DraftContinuations, bool ReopenStage);

    private sealed class DraftStreamState(string initialDraft, string restoreDraft, string? initialGenerationId, List<string> initialContinuations)
    {
        public string InitialDraft { get; } = initialDraft;

        public string RestoreDraft { get; } = restoreDraft;

        public string CommittedDraft { get; private set; } = initialDraft;

        public string? DraftGenerationId { get; private set; } = initialGenerationId;

        public List<string> DraftContinuations { get; } = initialContinuations;

        public string? StreamingScenarioId { get; set; }

        public bool ReopenStage { get; set; }

        public void ApplyDraft(string draft, string? generationId, bool continued)
        {
            CommittedDraft = draft;
            StreamingScenarioId = null;

            if (generationId is not null)
            {
                if (continued && DraftGenerationId is not null)
                {
                    DraftContinuations.Add(generationId);
                }
                else
                {
                    DraftGenerationId = generationId;
                    DraftContinuations.Clear();
                }
            }
            else if (!continued)
            {
                DraftGenerationId = null;
                DraftContinuations.Clear();
            }
        }
    }
}
