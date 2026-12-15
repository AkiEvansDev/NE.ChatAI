using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NE.ChatAI.Backends;
using NE.ChatAI.Connections;
using NE.ChatAI.Hosting;
using NE.ChatAI.Prompts;
using NE.ChatAI.Samplers;
using NE.ChatAI.Settings;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

/// <summary>Generation side panel: active connection, model, presets, samplers, thinking toggle, and context length.</summary>
internal abstract partial class ShellController
{
    public const string CustomOptionGroup = "custom";

    private readonly record struct ModelDescriptionKey(string? ConnectionId, BackendKind Backend, Uri Address, string Model, string Secret);

    private static readonly TimeSpan ModelInfoTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ModelDescriptionTtl = TimeSpan.FromMinutes(2);

    public static IReadOnlyList<OptionItem> SeedModes { get; } =
    [
        new OptionItem { Id = nameof(Samplers.SeedMode.PerChat), Title = "chatai.seed.per-chat" },
        new OptionItem { Id = nameof(Samplers.SeedMode.Random), Title = "chatai.seed.random" },
        new OptionItem { Id = nameof(Samplers.SeedMode.Fixed), Title = "chatai.seed.fixed" }
    ];

    private ActiveProfile? _profile;
    private ModelDescriptionKey _describedModelKey;
    private DateTimeOffset _describedModelAt;
    private IReadOnlyList<BackendModel> _describedModels = [];
    private string? _describedModelName;
    private UIPhrase? _describedModelLine;
    private ModelDescriptionKey? _describingModelKey;

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> ConnectionOptions { get; } = [];

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> ActiveModelOptions { get; } = [];

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> FormatOptions { get; } = [];

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> SystemPromptOptions { get; } = [];

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> PromptOptions { get; } = [];

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> SamplerOptions { get; } = [];

    [RecursiveMember]
    public partial string? ConnectionId { get; set; }

    [RecursiveMember]
    public partial string ActiveModelId { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility ModelSelectorVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility FormatSelectorVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember]
    public partial UIVisibility ExtendedSamplersVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember]
    public partial string? FormatId { get; set; }

    [RecursiveMember]
    public partial string? SystemPromptId { get; set; }

    [RecursiveMember]
    public partial string? PromptId { get; set; }

    [RecursiveMember]
    public partial string? SamplersId { get; set; }

    [RecursiveMember]
    public partial string? ModelName { get; set; }

    [RecursiveMember]
    public partial UIPhrase? ModelLine { get; set; }

    [RecursiveMember]
    public partial bool Thinking { get; set; }

    [RecursiveMember]
    public partial bool ThinkingAvailable { get; set; }

    [RecursiveMember]
    public partial bool IncludeNames { get; set; }

    [RecursiveMember]
    public partial bool ContextAuto { get; set; } = true;

    [RecursiveMember]
    public partial decimal ContextValue { get; set; } = 8192;

    [RecursiveMember]
    public partial decimal Temperature { get; set; }

    [RecursiveMember]
    public partial decimal MinP { get; set; }

    [RecursiveMember]
    public partial decimal TopP { get; set; }

    [RecursiveMember]
    public partial decimal RepetitionPenalty { get; set; }

    [RecursiveMember]
    public partial decimal ReplyLength { get; set; }

    [RecursiveMember]
    public partial string SeedMode { get; set; } = nameof(Samplers.SeedMode.PerChat);

    [RecursiveMember]
    public partial decimal SeedValue { get; set; }

    protected DataFolder Data => Context.Services.GetRequiredService<DataFolder>();

    protected ModelClients Clients => Context.Services.GetRequiredService<ModelClients>();

    protected async Task LoadGenerationAsync(CancellationToken cancellationToken)
    {
        await LoadPresetsAsync(runtimeActive: true, cancellationToken).ConfigureAwait(false);
        StartDescribeModelIfNeeded();
    }

    protected async Task LoadPresetsAsync(bool runtimeActive, CancellationToken cancellationToken)
    {
        Fill(ConnectionOptions, await Data.Connections.ListAsync(cancellationToken).ConfigureAwait(false));
        Fill(FormatOptions, await Data.ModelFormats.ListAsync(cancellationToken).ConfigureAwait(false));
        Fill(SystemPromptOptions, await Data.SystemPrompts.ListAsync(cancellationToken).ConfigureAwait(false));
        Fill(PromptOptions, await Data.Prompts.ListAsync(cancellationToken).ConfigureAwait(false));
        Fill(SamplerOptions, await Data.Samplers.ListAsync(cancellationToken).ConfigureAwait(false));

        _profile = await Profiles.LoadActiveAsync(Data, cancellationToken).ConfigureAwait(false);
        Show(_profile);
        await OnProfileLoadedAsync(_profile, runtimeActive, cancellationToken).ConfigureAwait(false);
    }

    protected static void Fill<T>(RecursiveCollection<OptionItem> options, DocumentListing<T> listing)
        where T : NamedDocument
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(listing);

        List<(string Id, string Title, string? Group)> ordered = [with(listing.Items.Count)];
        HashSet<string> kept = [with(StringComparer.Ordinal)];
        var hasBuiltIn = false;

        foreach (StoredDocument<T> stored in listing.Items)
        {
            if (!DefaultDocuments.IsBuiltIn(stored.Id) || !kept.Add(stored.Id))
                continue;

            hasBuiltIn = true;
            ordered.Add((stored.Id, stored.Document.Name.Length > 0 ? stored.Document.Name : stored.Id, null));
        }

        var customGroup = hasBuiltIn ? CustomOptionGroup : null;

        foreach (StoredDocument<T> stored in listing.Items)
        {
            if (DefaultDocuments.IsBuiltIn(stored.Id) || !kept.Add(stored.Id))
                continue;

            ordered.Add((stored.Id, stored.Document.Name.Length > 0 ? stored.Document.Name : stored.Id, customGroup));
        }

        SyncOptions(options, ordered, kept);
    }

    protected static void FillModels(RecursiveCollection<OptionItem> options, IReadOnlyList<BackendModel> models, string? currentModel)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(models);

        List<(string Id, string Title, string? Group)> ordered = [with(models.Count + 1)];
        HashSet<string> kept = [with(StringComparer.Ordinal)];
        var trimmedCurrent = currentModel?.Trim();

        if (!string.IsNullOrEmpty(trimmedCurrent))
        {
            var inList = false;

            for (var i = 0; i < models.Count; i++)
            {
                if (string.Equals(models[i].Id, trimmedCurrent, StringComparison.Ordinal))
                {
                    inList = true;
                    break;
                }
            }

            if (!inList && kept.Add(trimmedCurrent))
                ordered.Add((trimmedCurrent, trimmedCurrent, null));
        }

        for (var i = 0; i < models.Count; i++)
        {
            var id = models[i].Id;

            if (id.Length > 0 && kept.Add(id))
                ordered.Add((id, id, null));
        }

        SyncOptions(options, ordered, kept);
    }

    private static void SyncOptions(RecursiveCollection<OptionItem> options, List<(string Id, string Title, string? Group)> ordered, HashSet<string> kept)
    {
        for (var i = options.Count - 1; i >= 0; i--)
        {
            if (!kept.Contains(options[i].Id))
                _ = options.Remove(options[i].Id);
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            (var id, var title, var group) = ordered[i];

            if (options.TryGet(id, out OptionItem? existing))
            {
                existing.Title = title;
                existing.Group = group;

                if (!string.Equals(options[i].Id, id, StringComparison.Ordinal))
                    _ = options.Move(id, i);
            }
            else
            {
                options.Insert(i, new OptionItem { Id = id, Title = title, Group = group, IsContent = true });
            }
        }
    }

    private void Show(ActiveProfile? profile)
    {
        ConnectionId = profile?.ConnectionId;
        FormatId = profile?.Connection.Instruct;
        SystemPromptId = profile?.Connection.SystemPrompt;
        PromptId = profile?.Connection.Prompt;
        SamplersId = profile?.Connection.Samplers;
        ModelName = null;
        ModelLine = profile is null ? new UIPhrase("chatai.connection.none") : null;

        if (profile is null)
        {
            ActiveModelId = string.Empty;
            ActiveModelOptions.Clear();
            ModelSelectorVisibility = UIVisibility.Collapsed;
            FormatSelectorVisibility = UIVisibility.Visible;
            ExtendedSamplersVisibility = UIVisibility.Visible;
            return;
        }

        BackendCapabilities capabilities = profile.Capabilities;
        var configuredModel = profile.Connection.Model?.Trim() ?? string.Empty;
        var hasCachedDescription = TryGetModelDescriptionKey(profile, out ModelDescriptionKey key) && HasFreshModelDescription(key);

        ActiveModelId = configuredModel;
        FillModels(ActiveModelOptions, hasCachedDescription ? _describedModels : [], configuredModel);
        ModelSelectorVisibility = capabilities.RequiresModel ? UIVisibility.Visible : UIVisibility.Collapsed;
        FormatSelectorVisibility = capabilities.PromptMode == PromptMode.Text ? UIVisibility.Visible : UIVisibility.Collapsed;
        ExtendedSamplersVisibility = profile.Connection.Backend == BackendKind.KoboldCpp || profile.Connection.ExtendedSamplers
            ? UIVisibility.Visible
            : UIVisibility.Collapsed;

        if (hasCachedDescription)
        {
            ModelName = _describedModelName;
            ModelLine = _describedModelLine;
        }
        else if (capabilities.RequiresModel && configuredModel.Length > 0)
        {
            ModelName = ShortModelName(configuredModel);
        }

        Thinking = profile.ThinkingEnabled;
        ThinkingAvailable = profile.ThinkingAvailable;
        IncludeNames = profile.Prompt.IncludeNames;
        ContextAuto = profile.Connection.ContextLength.Auto;
        ContextValue = profile.Connection.ContextLength.Value;

        SamplerPreset samplers = profile.Samplers;

        Temperature = (decimal)samplers.Temperature;
        MinP = (decimal)samplers.MinP;
        TopP = (decimal)samplers.TopP;
        RepetitionPenalty = (decimal)samplers.RepetitionPenalty;
        ReplyLength = samplers.ReplyLength;
        SeedMode = samplers.Seed.Mode.ToString();
        SeedValue = Math.Max(0, samplers.Seed.Value);
    }

    protected virtual Task OnProfileLoadedAsync(ActiveProfile? profile, bool runtimeActive, CancellationToken cancellationToken)
        => Task.CompletedTask;

    protected void StartDescribeModelIfNeeded()
    {
        if (!TryGetModelDescriptionKey(_profile, out ModelDescriptionKey key)
            || HasFreshModelDescription(key)
            || _describingModelKey == key)
        {
            return;
        }

        ConnectionProfile connection = _profile!.Connection;
        _describingModelKey = key;
        Context.Runtime.Start(lifetime => DescribeModelAsync(connection, key, lifetime));
    }

    private static bool TryGetModelDescriptionKey(ActiveProfile? profile, out ModelDescriptionKey key)
    {
        if (profile?.Connection.Address is not Uri address)
        {
            key = default;
            return false;
        }

        key = new ModelDescriptionKey(
            profile.ConnectionId,
            profile.Connection.Backend,
            address,
            profile.Connection.Model?.Trim() ?? string.Empty,
            profile.Connection.Secret?.Trim() ?? string.Empty
        );
        return true;
    }

    private bool HasFreshModelDescription(ModelDescriptionKey key)
        => _describedModelAt != default
            && _describedModelKey == key
            && DateTimeOffset.UtcNow - _describedModelAt < ModelDescriptionTtl;

    private void CacheModelDescription(ModelDescriptionKey key, IReadOnlyList<BackendModel> models, string? modelName, UIPhrase? modelLine)
    {
        _describedModelKey = key;
        _describedModels = models;
        _describedModelName = modelName;
        _describedModelLine = modelLine;
        _describedModelAt = DateTimeOffset.UtcNow;
    }

    private async Task DescribeModelAsync(ConnectionProfile connection, ModelDescriptionKey key, CancellationToken lifetime)
    {
        try
        {
            (var model, UIPhrase? line, _, UIColorStyle style, IReadOnlyList<BackendModel> models) = await QueryModelAsync(connection, refreshCatalog: false, lifetime).ConfigureAwait(false);

            await Context.Runtime.InvokeAsync(() =>
            {
                if (_describingModelKey == key)
                    _describingModelKey = null;

                if (style == UIColorStyle.Success)
                    CacheModelDescription(key, models, model, line);
                else if (_describedModelKey == key)
                    _describedModelAt = default;

                if (!TryGetModelDescriptionKey(_profile, out ModelDescriptionKey activeKey) || activeKey != key)
                    return;

                if (BackendCapabilities.Of(connection.Backend).RequiresModel)
                    FillModels(ActiveModelOptions, models, _profile!.Connection.Model);

                ModelName = model;
                ModelLine = line;
            }, lifetime).ConfigureAwait(false);
        }
        finally
        {
            if (_describingModelKey == key)
                _describingModelKey = null;
        }
    }

    protected async Task<(string? Model, UIPhrase? Line, UIPhrase Toast, UIColorStyle Style, IReadOnlyList<BackendModel> Models)> QueryModelAsync(ConnectionProfile connection, bool refreshCatalog, CancellationToken cancellationToken)
    {
        try
        {
            using IDisposable serverSlot = await Clients.AcquireSlotAsync(connection, cancellationToken).ConfigureAwait(false);
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ModelInfoTimeout);
            IReadOnlyList<BackendModel> models = await Clients.ListModelsAsync(connection, refreshCatalog, timeout.Token).ConfigureAwait(false);
            BackendCapabilities capabilities = BackendCapabilities.Of(connection.Backend);

            if (!capabilities.RequiresModel)
            {
                var rawModel = models.Count > 0 ? models[0].Id : string.Empty;
                var shortModel = ShortModelName(rawModel).Trim();
                var modelName = shortModel.Length > 0 ? shortModel : null;
                var context = models.Count > 0 && models[0].ContextLength is int reported ? reported : 0;

                return (
                    modelName,
                    UIPhrase.Of("chatai.model.line", ("model", shortModel), ("context", context)),
                    UIPhrase.Of("chatai.connection.connected", ("model", shortModel), ("context", context)),
                    UIColorStyle.Success,
                    models
                );
            }

            var chosen = connection.Model?.Trim() ?? string.Empty;
            BackendModel? matched = FindModel(models, chosen);

            if (chosen.Length > 0)
            {
                var display = ShortModelName(chosen);

                if (matched?.ContextLength is int modelContext && modelContext > 0)
                {
                    return (
                        display,
                        UIPhrase.Of("chatai.model.line", ("model", display), ("context", modelContext)),
                        UIPhrase.Of("chatai.connection.connected", ("model", display), ("context", modelContext)),
                        UIColorStyle.Success,
                        models
                    );
                }

                return (
                    display,
                    UIPhrase.Text(display),
                    UIPhrase.Of("chatai.connection.connected.model", ("model", display)),
                    UIColorStyle.Success,
                    models
                );
            }

            UIPhrase available = UIPhrase.Of("chatai.connection.connected.models", ("count", models.Count));

            return (null, available, available, UIColorStyle.Success, models);
        }
        catch (Exception exception) when (exception is HttpRequestException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            UIPhrase failure = exception is BackendException && !string.IsNullOrWhiteSpace(exception.Message)
                ? UIPhrase.Of("chatai.backend.failed", ("error", exception.Message))
                : new UIPhrase("chatai.backend.unreachable");

            return (
                BackendCapabilities.Of(connection.Backend).RequiresModel && !string.IsNullOrWhiteSpace(connection.Model) ? ShortModelName(connection.Model.Trim()) : null,
                new UIPhrase("chatai.backend.unreachable"),
                failure,
                UIColorStyle.Danger,
                []
            );
        }
    }

    protected static BackendModel? FindModel(IReadOnlyList<BackendModel> models, string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var trimmed = id.Trim();

        for (var i = 0; i < models.Count; i++)
        {
            if (string.Equals(models[i].Id, trimmed, StringComparison.OrdinalIgnoreCase))
                return models[i];
        }

        return null;
    }

    protected static string ShortModelName(string model)
        => model.StartsWith("koboldcpp/", StringComparison.Ordinal) ? model["koboldcpp/".Length..] : model;

    protected Task ShowConnectedModelAsync(Uri address, string? rawModel, int? serverContextLength, CancellationToken cancellationToken)
        => Context.Runtime.InvokeAsync(() =>
        {
            if (_profile?.Connection.Address != address)
                return;

            if (rawModel is null)
            {
                if (!_profile.Capabilities.RequiresModel)
                    ModelName = null;

                ModelLine = new UIPhrase("chatai.backend.unreachable");
                _describedModelAt = default;
                return;
            }

            var model = ShortModelName(rawModel).Trim();
            ModelName = model.Length > 0 ? model : null;

            if (ModelName is not null)
            {
                ModelLine = serverContextLength is int context
                    ? UIPhrase.Of("chatai.model.line", ("model", model), ("context", context))
                    : UIPhrase.Text(model);
            }

            if (TryGetModelDescriptionKey(_profile, out ModelDescriptionKey activeKey))
                CacheModelDescription(activeKey, _describedModelKey == activeKey ? _describedModels : [], ModelName, ModelLine);
        }, cancellationToken);

    [UICommand]
    public void LoadGenerationPanel()
        => StartDescribeModelIfNeeded();

    [UICommand]
    public async Task SelectConnectionAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);

        await Data.WriteSettingsAsync(settings with { Connection = ConnectionId }, cancellationToken).ConfigureAwait(false);
        await LoadGenerationAsync(cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public Task<UICommandResult> CheckConnectionAsync(CancellationToken cancellationToken)
        => _profile?.Connection is { Address: not null } connection
            ? ProbeConnectionAsync(connection, updateModelLine: true, refreshCatalog: true, cancellationToken)
            : Task.FromResult(Notify("chatai.connection.none", UIColorStyle.Warning));

    [UICommand]
    public Task<UICommandResult> RefreshActiveModelsAsync(CancellationToken cancellationToken)
        => CheckConnectionAsync(cancellationToken);

    protected async Task<UICommandResult> ProbeConnectionAsync(ConnectionProfile connection, bool updateModelLine, bool refreshCatalog, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        (var model, UIPhrase? line, UIPhrase toast, UIColorStyle style, IReadOnlyList<BackendModel> models) = await QueryModelAsync(connection, refreshCatalog, cancellationToken).ConfigureAwait(false);

        if (updateModelLine)
        {
            if (BackendCapabilities.Of(connection.Backend).RequiresModel)
                FillModels(ActiveModelOptions, models, connection.Model);

            ModelName = model;
            ModelLine = line;

            if (TryGetModelDescriptionKey(_profile, out ModelDescriptionKey activeKey)
                && _profile!.Connection.Address == connection.Address
                && _profile.Connection.Backend == connection.Backend)
            {
                if (style == UIColorStyle.Success)
                    CacheModelDescription(activeKey, models, model, line);
                else
                    _describedModelAt = default;
            }
        }

        return UICommandResult.Ok([new ShowNotificationEffect(toast, style)]);
    }

    [UICommand]
    public async Task SaveActiveModelAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_profile is null)
            return;

        var trimmed = ActiveModelId.Trim();
        var nextModel = trimmed.Length == 0 ? null : trimmed;
        var supportsThinking = _profile.Connection.SupportsThinking;

        if (!string.Equals(nextModel, _profile.Connection.Model, StringComparison.Ordinal) && Clients.FindCachedModel(_profile.Connection with { Model = nextModel }) is BackendModel known)
            supportsThinking = known.SupportsThinking;

        ConnectionProfile updated = _profile.Connection with { Model = nextModel, SupportsThinking = supportsThinking };
        await Data.Connections.WriteAsync(_profile.ConnectionId, updated, cancellationToken).ConfigureAwait(false);
        await LoadGenerationAsync(cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task SelectPresetsAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_profile is null)
            return;

        await Data.Connections.WriteAsync(_profile.ConnectionId, _profile.Connection with { Instruct = FormatId, SystemPrompt = SystemPromptId, Prompt = PromptId, Samplers = SamplersId }, cancellationToken).ConfigureAwait(false);
        await LoadGenerationAsync(cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task SaveSamplersAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_profile?.Connection.Samplers is not string id)
            return;

        SamplerPreset samplers = _profile.Samplers with
        {
            Temperature = (double)Temperature,
            MinP = (double)MinP,
            TopP = (double)TopP,
            RepetitionPenalty = (double)RepetitionPenalty,
            ReplyLength = (int)ReplyLength,
            Seed = _profile.Samplers.Seed with { Mode = Enum.TryParse(SeedMode, out SeedMode mode) ? mode : _profile.Samplers.Seed.Mode, Value = (long)SeedValue }
        };

        await Data.Samplers.WriteAsync(id, samplers, cancellationToken).ConfigureAwait(false);
        _profile = _profile with { Samplers = samplers };
    }

    [UICommand]
    public async Task SaveThinkingAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_profile is null)
            return;

        if (_profile.Capabilities.PromptMode == PromptMode.Messages)
        {
            ConnectionProfile updated = _profile.Connection with { Thinking = Thinking };
            await Data.Connections.WriteAsync(_profile.ConnectionId, updated, cancellationToken).ConfigureAwait(false);
            _profile = _profile with { Connection = updated };
            return;
        }

        if (_profile.Connection.Instruct is not string id)
            return;

        ModelFormat format = _profile.Format with { Thought = _profile.Format.Thought with { Enabled = Thinking } };

        await Data.ModelFormats.WriteAsync(id, format, cancellationToken).ConfigureAwait(false);
        _profile = _profile with { Format = format };
    }

    [UICommand]
    public async Task SaveIncludeNamesAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_profile?.Connection.Prompt is not string id)
            return;

        PromptPreset prompt = _profile.Prompt with { IncludeNames = IncludeNames };

        await Data.Prompts.WriteAsync(id, prompt, cancellationToken).ConfigureAwait(false);
        _profile = _profile with { Prompt = prompt };
    }

    [UICommand]
    public async Task SaveContextAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_profile is null)
            return;

        ConnectionProfile connection = _profile.Connection with { ContextLength = _profile.Connection.ContextLength with { Auto = ContextAuto, Value = (int)ContextValue } };

        await Data.Connections.WriteAsync(_profile.ConnectionId, connection, cancellationToken).ConfigureAwait(false);
        _profile = _profile with { Connection = connection };
    }
}
