using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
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

internal sealed partial class ChatController
{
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
            return UICommandResult.Ok([new ScrollEffect(FeedId, ScrollPosition.End)]);
        }

        if (job is null)
            return UICommandResult.Ok();

        Context.Runtime.Start(lifetime => GenerateAsync(job, lifetime));

        return UICommandResult.Ok([new ScrollEffect(FeedId, ScrollPosition.End)]);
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
        SyncFeedEndReserve();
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
            SyncFeedEndReserve();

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
