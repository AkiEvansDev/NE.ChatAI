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
            SyncFeedEndReserve();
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
