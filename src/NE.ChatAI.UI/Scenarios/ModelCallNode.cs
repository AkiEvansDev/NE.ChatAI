using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Backends;
using NE.ChatAI.Chats;
using NE.ChatAI.Connections;
using NE.ChatAI.Hosting;
using NE.ChatAI.Prompts;
using NE.ChatAI.Samplers;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Scenarios;

/// <summary>Sends assembled prompt blocks to the active or a named connection profile, with optional sampler overrides.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Model call", Description = "Runs a generation on the active or a named connection profile.", Icon = AppIcons.Generation, Color = ScenarioCatalog.PromptColor, ShowProgress = true, AlwaysRuns = true)]
internal sealed class ModelCallNode : IGraphNodeAsync
{
    public const string NodeKey = "chat.model-call";
    public const string ConnectionChoicesKey = "chat.connections";
    public const string SamplerChoicesKey = "chat.samplers";

    [GraphInput(Title = "Prompt", PinOnly = true, Required = true)]
    public CollectedPrompt? Prompt { get; set; }

    [GraphInput(Title = "When", PinOnly = true, Description = "Runs this call only when true; unwired, always runs.")]
    public bool When { get; set; } = true;

    [GraphInput(Title = "Connection", ChoicesKey = ConnectionChoicesKey, Placeholder = "Active", Description = "Connection profile to run on, or the active connection.")]
    public string Connection { get; set; } = string.Empty;

    [GraphInput(Title = "Samplers", ChoicesKey = SamplerChoicesKey, Placeholder = "From connection", Description = "Sampler preset to run with, or the connection's own preset.")]
    public string Samplers { get; set; } = string.Empty;

    [GraphInput(Title = "Thinking")]
    public ScenarioThinking Thinking { get; set; } = ScenarioThinking.FromProfile;

    [GraphInput(Title = "Override reply length", NoPin = true)]
    public bool OverrideReplyLength { get; set; }

    [GraphInput(Title = "Reply length", VisibleWhen = nameof(OverrideReplyLength), Min = 16, Max = 8192, Step = 16)]
    public int ReplyLength { get; set; } = 256;

    [GraphInput(Title = "Override temperature", NoPin = true)]
    public bool OverrideTemperature { get; set; }

    [GraphInput(Title = "Temperature", VisibleWhen = nameof(OverrideTemperature), Min = 0, Max = 2, Step = 0.05)]
    public double Temperature { get; set; } = 0.8;

    [GraphInput(Title = "Override Min P", NoPin = true)]
    public bool OverrideMinP { get; set; }

    [GraphInput(Title = "Min P", VisibleWhen = nameof(OverrideMinP), Min = 0, Max = 1, Step = 0.01)]
    public double MinP { get; set; } = 0.05;

    [GraphInput(Title = "Override Top P", NoPin = true)]
    public bool OverrideTopP { get; set; }

    [GraphInput(Title = "Top P", VisibleWhen = nameof(OverrideTopP), Min = 0, Max = 1, Step = 0.01)]
    public double TopP { get; set; } = 0.95;

    [GraphInput(Title = "Override Top K", NoPin = true)]
    public bool OverrideTopK { get; set; }

    [GraphInput(Title = "Top K", VisibleWhen = nameof(OverrideTopK), Min = 0, Max = 200, Step = 1)]
    public int TopK { get; set; }

    [GraphInput(Title = "Override repetition penalty", NoPin = true)]
    public bool OverrideRepetitionPenalty { get; set; }

    [GraphInput(Title = "Repetition penalty", VisibleWhen = nameof(OverrideRepetitionPenalty), Min = 1, Max = 2, Step = 0.01)]
    public double RepetitionPenalty { get; set; } = 1.05;

    [GraphInput(Title = "Override presence penalty", NoPin = true)]
    public bool OverridePresencePenalty { get; set; }

    [GraphInput(Title = "Presence penalty", VisibleWhen = nameof(OverridePresencePenalty), Min = -2, Max = 2, Step = 0.05)]
    public double PresencePenalty { get; set; }

    [GraphInput(Title = "Override frequency penalty", NoPin = true)]
    public bool OverrideFrequencyPenalty { get; set; }

    [GraphInput(Title = "Frequency penalty", VisibleWhen = nameof(OverrideFrequencyPenalty), Min = -2, Max = 2, Step = 0.05)]
    public double FrequencyPenalty { get; set; }

    [GraphInput(Title = "Override seed", NoPin = true)]
    public bool OverrideSeed { get; set; }

    [GraphInput(Title = "Seed", VisibleWhen = nameof(OverrideSeed), Min = 0, Step = 1)]
    public long Seed { get; set; }

    [GraphOutput(Title = "Text")]
    public string Text { get; set; } = string.Empty;

    [GraphOutput(Title = "Thought")]
    public string Thought { get; set; } = string.Empty;

    public async ValueTask ExecuteAsync(UINodeRunContext context, CancellationToken cancellationToken = default)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);

        if (!scope.ShouldRunAction(context, When))
        {
            Text = string.Empty;
            Thought = string.Empty;
            return;
        }

        if (scope.SkipIfReplacementSliceEmpty(context))
        {
            Text = string.Empty;
            Thought = string.Empty;
            return;
        }

        if (Prompt is null)
            throw new UINodeFailureException("No prompt is wired into Model call.");

        var anchorId = scope.ResolveStreamingAnchor(context.NodeId);

        if (anchorId is not null && scope.OnStreamChunkAsync is not null)
            await scope.OnStreamChunkAsync(context.NodeId, anchorId, string.Empty, string.Empty).ConfigureAwait(false);

        ActiveProfile profile = await ResolveProfileAsync(scope, cancellationToken).ConfigureAwait(false);

        if (profile.Connection.Address is not Uri address)
            throw new UINodeFailureException($"The connection '{profile.Connection.Name}' has no server address.");

        SamplerPreset samplers = ApplyOverrides(await ResolveSamplersAsync(scope, profile.Samplers, cancellationToken).ConfigureAwait(false));
        bool? overrideThinking = Thinking == ScenarioThinking.FromProfile ? null : Thinking == ScenarioThinking.On;
        ModelFormat? effectiveFormat = profile.Capabilities.PromptMode == PromptMode.Text ? ApplyThinking(profile.Format) : null;
        (DraftWriteMode? draftMode, var feedsDraftDirectly) = scope.ResolveDraftTarget(context.NodeId);
        var feedsDraft = feedsDraftDirectly;
        var impersonating = draftMode == DraftWriteMode.Continue;
        var continuingDraft = impersonating && scope.InitialDraft.Length > 0;
        var hasTopContent = Prompt.Spec.SystemPrompt.Length > 0 || Prompt.Spec.Character is not null || Prompt.Spec.Persona is not null || Prompt.Spec.Lore.Count > 0;
        PromptPreset basePrompt = string.IsNullOrWhiteSpace(Connection) && scope.ActiveProfile is not null ? Prompt.Spec.Prompt : profile.Prompt;
        PromptPreset promptPreset = hasTopContent ? basePrompt : basePrompt with { ChatStart = string.Empty };
        PromptTurn? instruction = Prompt.Spec.Instruction;

        if (impersonating && instruction is not null && instruction.Block == PromptBlocks.Instruction)
            instruction = instruction with { Block = PromptBlocks.Impersonate };

        PromptSpec spec = Prompt.Spec with
        {
            Prompt = promptPreset,
            Instruction = instruction,
            ReplySpeaker = impersonating && string.IsNullOrEmpty(Prompt.Spec.ReplySpeaker) ? scope.UserName : Prompt.Spec.ReplySpeaker,
            ReplyRole = impersonating ? PromptRole.User : Prompt.Spec.ReplyRole,
            Continuation = continuingDraft ? scope.InitialDraft : Prompt.Spec.Continuation,
            IsolateTextPrefix = !impersonating
        };

        IChatBackend backend;

        try
        {
            backend = await scope.Clients.ForAsync(profile.Connection, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new UINodeFailureException(exception.Message);
        }

        using IDisposable serverSlot = await scope.Clients.AcquireSlotAsync(profile.Connection, cancellationToken).ConfigureAwait(false);
        ResolvedContext resolvedContext = await scope.Clients.ResolveContextAsync(profile.Connection, backend, cancellationToken).ConfigureAwait(false);

        if (resolvedContext.ServerAway)
            throw new UINodeFailureException($"The model server at '{address}' did not answer.");

        var model = await scope.Clients.ResolveModelNameAsync(profile.Connection, backend, cancellationToken).ConfigureAwait(false);

        if (profile.Capabilities.RequiresModel && string.IsNullOrWhiteSpace(model))
            throw new UINodeFailureException($"The connection '{profile.Connection.Name}' has no model selected.");

        BuiltPrompt built = await scope.Clients.BuildPromptWithFallbackAsync(spec, profile.Connection, effectiveFormat, resolvedContext.Length, samplers.ReplyLength, backend, model, cancellationToken).ConfigureAwait(false);
        SeedChoice seed = Seeds.Pick(samplers.Seed, scope.Chat.Seed, regenerate: scope.BypassGates);
        var genKey = $"ne_{Guid.NewGuid():N}";
        var thinkingFlag = profile.ResolveThinking(continuingDraft, overrideThinking);
        BackendGenerateRequest request = new()
        {
            Model = model,
            Prompt = built,
            Samplers = samplers,
            ContextLength = resolvedContext.Length,
            Seed = seed.Seed,
            StopSequences = effectiveFormat?.AllStopSequences() ?? [],
            ExtendedSamplers = profile.Connection.ExtendedSamplers,
            Thinking = thinkingFlag,
            AbortKey = genKey
        };
        var replySpeaker = impersonating && !continuingDraft ? scope.UserName : null;
        ReplyReader reader = new(
            profile.EffectiveThoughtFormat(continuingDraft, overrideThinking),
            replySpeaker,
            effectiveFormat?.OpensWithSpeaker(replySpeaker, promptPreset.IncludeNames) == true
        );
        StringBuilder sent = new();
        TokenUsage? streamUsage = null;
        Stopwatch clock = new();
        double? promptSeconds = null;
        DateTimeOffset started = DateTimeOffset.UtcNow;

        await context.ReportAsync("Generating…", 0.1).ConfigureAwait(false);
        using IDisposable? active = scope.ActiveGenerations?.Track(backend, genKey);
        clock.Start();

        try
        {
            await foreach (BackendDelta delta in backend.StreamAsync(request, cancellationToken).ConfigureAwait(false))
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

                if (anchorId is not null && scope.OnStreamChunkAsync is not null)
                    await scope.OnStreamChunkAsync(context.NodeId, anchorId, reader.Text, reader.Thought).ConfigureAwait(false);

                if (feedsDraft && scope.OnDraftChunkAsync is not null && reader.Text.Length > 0)
                {
                    var partialDraft = continuingDraft
                        ? scope.InitialDraft + reader.Text
                        : reader.Text;
                    await scope.OnDraftChunkAsync(partialDraft).ConfigureAwait(false);
                }
            }
        }
        catch (HttpRequestException exception)
        {
            throw new UINodeFailureException($"The model server failed: {exception.Message}");
        }
        finally
        {
            clock.Stop();
            active?.Dispose();
        }

        _ = reader.Complete();
        (IReadOnlyDictionary<string, int> promptBlocks, var replyTokens, TokenCounts counts) = await ModelClients.FinalizeCountsAsync(backend, profile.Connection, sent.ToString(), built, streamUsage).ConfigureAwait(false);
        GenerationRecord record = new()
        {
            Id = ChatLibrary.NewMessageId(),
            Purpose = impersonating ? GenerationPurpose.Impersonate : scope.ScenarioName,
            AnchorMessage = scope.Chat.Messages.Count > 0 ? scope.Chat.Messages[^1].Id : null,
            Connection = profile.ConnectionId,
            Model = model,
            ContextLength = resolvedContext.Length,
            Samplers = GenerationSamplers.From(samplers, seed.Seed, thinkingFlag, profile.Connection.Backend, profile.Connection.ExtendedSamplers),
            PromptTokens = promptBlocks,
            ReplyTokens = replyTokens,
            Counts = counts,
            Started = started,
            PromptSeconds = promptSeconds,
            Seconds = clock.Elapsed.TotalSeconds
        };

        scope.RecordGeneration(context.NodeId, record, reader.Thought.Length == 0 ? null : reader.Thought);
        Text = (continuingDraft && feedsDraftDirectly ? scope.InitialDraft + reader.Text : reader.Text).Trim();
        Thought = reader.Thought.Trim();

        var totalPrompt = record.PromptTokenCount;
        await context.LogAsync(string.Create(CultureInfo.InvariantCulture, $"{totalPrompt} prompt + {replyTokens} reply tokens in {clock.Elapsed.TotalSeconds:F1} s.")).ConfigureAwait(false);
    }

    private Task<ActiveProfile> ResolveProfileAsync(ScenarioRunScope scope, CancellationToken cancellationToken)
    {
        var requested = Connection.Trim();

        if (requested.Length == 0)
            return Task.FromResult(scope.ActiveProfile ?? throw new UINodeFailureException("No active connection is configured."));

        if (scope.PreloadedProfiles is IReadOnlyList<(string Id, ActiveProfile Profile)> preloaded)
        {
            for (var i = 0; i < preloaded.Count; i++)
            {
                if (string.Equals(preloaded[i].Id, requested, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(preloaded[i].Profile.Connection.Name, requested, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(preloaded[i].Profile);
                }
            }

            throw new UINodeFailureException($"The connection profile '{requested}' was not found or has been deleted.");
        }

        return ResolveProfileFromDiskAsync(scope, requested, cancellationToken);
    }

    private static async Task<ActiveProfile> ResolveProfileFromDiskAsync(ScenarioRunScope scope, string requested, CancellationToken cancellationToken)
    {
        StoredDocument<ConnectionProfile> match = await FindDocumentAsync(scope.Data.Connections, requested, cancellationToken).ConfigureAwait(false)
            ?? throw new UINodeFailureException($"The connection profile '{requested}' was not found or has been deleted.");

        return await Profiles.ResolveAsync(scope.Data, match.Id, match.Document, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<StoredDocument<T>?> FindDocumentAsync<T>(DocumentStore<T> store, string idOrName, CancellationToken cancellationToken)
        where T : NamedDocument
    {
        if (Slug.IsValidId(idOrName) && await store.ReadAsync(idOrName, cancellationToken).ConfigureAwait(false) is T direct)
            return new StoredDocument<T>(idOrName, direct);

        DocumentListing<T> listing = await store.ListAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < listing.Items.Count; i++)
        {
            StoredDocument<T> stored = listing.Items[i];

            if (string.Equals(stored.Id, idOrName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(stored.Document.Name, idOrName, StringComparison.OrdinalIgnoreCase))
            {
                return stored;
            }
        }

        return null;
    }

    private Task<SamplerPreset> ResolveSamplersAsync(ScenarioRunScope scope, SamplerPreset fallback, CancellationToken cancellationToken)
    {
        var requested = Samplers.Trim();

        if (requested.Length == 0)
            return Task.FromResult(fallback);

        if (scope.PreloadedSamplers is IReadOnlyList<StoredDocument<SamplerPreset>> preloaded)
        {
            for (var i = 0; i < preloaded.Count; i++)
            {
                if (string.Equals(preloaded[i].Id, requested, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(preloaded[i].Document.Name, requested, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(preloaded[i].Document);
                }
            }

            throw new UINodeFailureException($"The sampler preset '{requested}' was not found or has been deleted.");
        }

        return ResolveSamplersFromDiskAsync(scope, requested, cancellationToken);
    }

    private static async Task<SamplerPreset> ResolveSamplersFromDiskAsync(ScenarioRunScope scope, string requested, CancellationToken cancellationToken)
    {
        StoredDocument<SamplerPreset> match = await FindDocumentAsync(scope.Data.Samplers, requested, cancellationToken).ConfigureAwait(false)
            ?? throw new UINodeFailureException($"The sampler preset '{requested}' was not found or has been deleted.");

        return match.Document;
    }

    private SamplerPreset ApplyOverrides(SamplerPreset preset)
        => preset with
        {
            ReplyLength = OverrideReplyLength ? ReplyLength : preset.ReplyLength,
            Temperature = OverrideTemperature ? Temperature : preset.Temperature,
            MinP = OverrideMinP ? MinP : preset.MinP,
            TopP = OverrideTopP ? TopP : preset.TopP,
            TopK = OverrideTopK ? TopK : preset.TopK,
            RepetitionPenalty = OverrideRepetitionPenalty ? RepetitionPenalty : preset.RepetitionPenalty,
            PresencePenalty = OverridePresencePenalty ? PresencePenalty : preset.PresencePenalty,
            FrequencyPenalty = OverrideFrequencyPenalty ? FrequencyPenalty : preset.FrequencyPenalty,
            Seed = OverrideSeed ? new SeedRule { Mode = SeedMode.Fixed, Value = Seed } : preset.Seed
        };

    private ModelFormat ApplyThinking(ModelFormat format)
        => !format.Thought.IsDefined || Thinking == ScenarioThinking.FromProfile
            ? format
            : format with { Thought = format.Thought with { Enabled = Thinking == ScenarioThinking.On } };
}
