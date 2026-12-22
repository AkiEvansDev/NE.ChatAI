using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

/// <summary>Tabbed table, dialog, and Markdown schema editor for named blueprints in <c>blueprints/</c> at <c>/blueprint</c>.</summary>
internal sealed partial class BlueprintController : ShellController
{
    public const string SelectId = "chatai-blueprint-select";
    public const string TabsId = "chatai-blueprint-tabs";
    public const string CategoriesTab = "categories";
    public const string TemplateTab = "template";
    public const string DescriptionTab = "description";
    public const string GreetingsTab = "greetings";
    public const string ExamplesTab = "examples";
    public const string GalleryTab = "gallery";
    public const string MoreTab = "more";
    public const string CategorySearchId = "chatai-blueprint-search";
    public const string OptionSearchId = "chatai-blueprint-option-search";
    public const string GallerySearchId = "chatai-blueprint-gallery-search";
    public const string CategoryDialogKey = "chatai-blueprint-category";
    public const string OptionDialogKey = "chatai-blueprint-option";
    public const string MarkdownDialogKey = "chatai-blueprint-markdown";
    public const string RenameDialogKey = "chatai-blueprint-rename";
    public const string DeleteDialogKey = "chatai-blueprint-delete";

    public const string RenameAction = "rename";
    public const string CopyAction = "copy";
    public const string DeleteAction = "delete";

    private string? _editingCategoryId;
    private string? _editingOptionId;
    private string? _renamingId;
    private string? _deletingId;
    private bool _creatingBlueprint;
    private string? _copyingBlueprintId;
    private IReadOnlyDictionary<string, string> _blueprintImageTags = FrozenDictionary<string, string>.Empty;

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> BlueprintOptions { get; } = [];

    [RecursiveMember(false)]
    public RecursiveCollection<MenuItem> BlueprintActions { get; } =
    [
        UIMenuItems.Rename(RenameAction),
        UIMenuItems.Duplicate(CopyAction),
        UIMenuItems.Delete(DeleteAction)
    ];

    [RecursiveMember]
    public partial string? BlueprintId { get; set; }

    [RecursiveMember]
    public partial string BlueprintName { get; set; } = Blueprint.DefaultName;

    [RecursiveMember]
    public partial UIVisibility EditorVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility EmptyVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember]
    public partial UIPhrase? RenameDialogTitle { get; set; } = new("chatai.settings.rename.title");

    [RecursiveMember]
    public partial UIPhrase? RenameDialogAction { get; set; } = new("chatai.settings.rename");

    [RecursiveMember]
    public partial string RenameName { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIPhrase? DeleteQuestion { get; set; }

    [RecursiveMember]
    public partial string Tab { get; set; } = CategoriesTab;

    [RecursiveMember(false)]
    public RecursiveCollection<BlueprintCategoryRow> Categories { get; } = [];

    [RecursiveMember]
    public partial string Template { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string BlueprintDescription { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public RecursiveCollection<GreetingItem> BlueprintGreetings { get; } = [];

    [RecursiveMember]
    public partial string BlueprintExampleMessages { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string? BlueprintGallerySelectionId { get; set; }

    [RecursiveMember(false)]
    public RecursiveCollection<GalleryItem> BlueprintGallery { get; } = [];

    [RecursiveMember]
    public partial PictureSlot BlueprintBackground { get; set; } = new();

    [RecursiveMember]
    public partial string BlueprintAuthorsNote { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public RecursiveCollection<BlueprintDiagnosticRow> ValidationIssues { get; } = [];

    [RecursiveMember]
    public partial UIVisibility ValidationVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial string EditingKey { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string EditingTitle { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string EditingKind { get; set; } = nameof(BlueprintCategoryKind.Variant);

    [RecursiveMember]
    public partial string EditingSection { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string EditingGroup { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string EditingWhen { get; set; } = string.Empty;

    [RecursiveMember]
    public partial bool EditingRequired { get; set; } = true;

    [RecursiveMember]
    public partial bool EditingCustom { get; set; }

    [RecursiveMember]
    public partial string EditingDefaultValue { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string EditingPlaceholder { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string EditingValueTemplate { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string EditingRandomPool { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string EditingSeparator { get; set; } = nameof(BlueprintSeparator.Newline);

    [RecursiveMember]
    public partial decimal EditingRandomMin { get; set; }

    [RecursiveMember]
    public partial decimal EditingRandomMax { get; set; } = 2;

    [RecursiveMember]
    public partial UIVisibility EditingValueVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility EditingMultiVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility EditingOptionsVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember(false)]
    public RecursiveCollection<BlueprintOptionRow> EditingOptions { get; } = [];

    [RecursiveMember]
    public partial string EditingOptionCode { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string EditingOptionLabel { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string EditingOptionWhen { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string EditingOptionDefault { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string EditingOptionText { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public RecursiveCollection<BlueprintOptionPartRow> EditingOptionParts { get; } = [];

    [RecursiveMember]
    public partial string MarkdownDraft { get; set; } = string.Empty;

    protected override async Task OnNavigatedAsync(UINavigationRequest navigation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(navigation);

        var named = navigation.TryGetParameter(AppRoutes.CardParameter, out var id) ? id : null;
        await LoadBlueprintsAsync(named, cancellationToken).ConfigureAwait(false);
    }

    private async Task LoadBlueprintsAsync(string? preferredId, CancellationToken cancellationToken, bool runtimeActive = false, IReadOnlyList<string>? explicitDiagnostics = null)
    {
        DocumentListing<Blueprint> listing = await Data.Blueprints.ListAsync(cancellationToken).ConfigureAwait(false);

        if (runtimeActive)
            await Context.Runtime.InvokeAsync(() => ApplyBlueprints(listing, preferredId, explicitDiagnostics), cancellationToken).ConfigureAwait(false);
        else
            ApplyBlueprints(listing, preferredId, explicitDiagnostics);
    }

    private void ApplyBlueprints(DocumentListing<Blueprint> listing, string? preferredId, IReadOnlyList<string>? explicitDiagnostics)
    {
        Fill(BlueprintOptions, listing);
        StoredDocument<Blueprint>? chosen = FindBlueprint(listing.Items, preferredId)
            ?? FindBlueprint(listing.Items, BlueprintId)
            ?? (listing.Items.Count > 0 ? listing.Items[0] : null);
        ShowBlueprint(chosen, explicitDiagnostics);
    }

    private static StoredDocument<Blueprint>? FindBlueprint(IReadOnlyList<StoredDocument<Blueprint>> items, string? id)
    {
        if (id is null)
            return null;

        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i].Id, id, StringComparison.Ordinal))
                return items[i];
        }

        return null;
    }

    private void ShowBlueprint(StoredDocument<Blueprint>? chosen, IReadOnlyList<string>? explicitDiagnostics = null)
    {
        _editingCategoryId = null;
        _editingOptionId = null;

        if (chosen is null)
        {
            BlueprintId = null;
            BlueprintName = Blueprint.DefaultName;
            _blueprintImageTags = FrozenDictionary<string, string>.Empty;
            Categories.Clear();
            Template = string.Empty;
            BlueprintDescription = string.Empty;
            BlueprintGreetings.Clear();
            BlueprintExampleMessages = string.Empty;
            BlueprintGallery.Clear();
            BlueprintBackground.Show(null);
            BlueprintAuthorsNote = string.Empty;
            ValidationIssues.Clear();
            ValidationVisibility = UIVisibility.Collapsed;
            EditorVisibility = UIVisibility.Collapsed;
            EmptyVisibility = UIVisibility.Visible;
            return;
        }

        BlueprintId = chosen.Id;
        BlueprintName = chosen.Document.Name;
        EditorVisibility = UIVisibility.Visible;
        EmptyVisibility = UIVisibility.Collapsed;
        LoadBlueprint(chosen.Id, chosen.Document, explicitDiagnostics);
    }

    private void LoadBlueprint(string id, Blueprint blueprint, IReadOnlyList<string>? explicitDiagnostics = null)
    {
        BlueprintName = blueprint.Name;
        _blueprintImageTags = blueprint.ImageTags;
        BlueprintDescription = blueprint.Description.TrimEnd('\r', '\n');
        BlueprintGreetings.Clear();

        foreach (var greeting in blueprint.FirstMessages)
        {
            GreetingItem item = new() { Text = greeting.TrimEnd('\r', '\n') };
            item.RefreshHeader();
            BlueprintGreetings.Add(item);
        }

        BlueprintExampleMessages = blueprint.ExampleMessages.TrimEnd('\r', '\n');
        BlueprintAuthorsNote = blueprint.AuthorsNote?.TrimEnd('\r', '\n') ?? string.Empty;
        BlueprintBackground.Show(Pictures.BlueprintBackgroundOf(id));
        ShowBlueprintGallery(id, blueprint.ImageTags);
        Categories.Clear();

        for (var i = 0; i < blueprint.Categories.Count; i++)
        {
            BlueprintCategory category = blueprint.Categories[i];
            BlueprintCategoryRow row = new()
            {
                Key = category.Key,
                Title = category.Title,
                Kind = category.Kind.ToString(),
                Section = category.Section ?? string.Empty,
                RowGroup = category.Group ?? string.Empty,
                When = category.When ?? string.Empty,
                Required = category.Required,
                Custom = category.Custom,
                DefaultValue = category.Default ?? string.Empty,
                Placeholder = category.Placeholder ?? string.Empty,
                ValueTemplate = category.Template ?? string.Empty,
                RandomPool = string.Join(", ", category.Random),
                Separator = category.Separator.ToString(),
                RandomMin = category.RandomMin,
                RandomMax = category.RandomMax
            };

            for (var j = 0; j < category.Options.Count; j++)
            {
                BlueprintOption option = category.Options[j];
                List<BlueprintOptionPartRow> optionParts = [];

                foreach (KeyValuePair<string, string> part in option.EffectiveParts)
                {
                    optionParts.Add(new BlueprintOptionPartRow
                    {
                        PartKey = part.Key,
                        Text = part.Value
                    });
                }

                row.Options.Add(new BlueprintOptionRow
                {
                    OptionId = option.Id,
                    Label = option.Label,
                    When = option.When ?? string.Empty,
                    DefaultValue = option.Default ?? string.Empty,
                    Text = option.Text,
                    Parts = optionParts
                });
            }

            Categories.Add(row);
        }

        Template = blueprint.Template;
        RefreshCategoryRows();
        SetValidationDiagnostics(explicitDiagnostics ?? BlueprintEngine.Validate(blueprint));
    }

    private void ShowBlueprintGallery(string id, IReadOnlyDictionary<string, string>? imageTags)
        => SyncGallery(BlueprintGallery, GalleryPictures.ListBlueprint(Data, id, imageTags), imageId => Pictures.BlueprintGalleryImageOf(id, imageId));

    private void RefreshCategoryRows()
    {
        var fallbackTitle = Context.Translate("chatai.card.untitled") ?? "Untitled";
        var optionFallbackTitle = Context.Translate("chatai.blueprint.option.new") ?? "Option";

        for (var i = 0; i < Categories.Count; i++)
            Categories[i].RefreshPresentation(fallbackTitle, optionFallbackTitle);
    }

    private void SetValidationDiagnostics(IReadOnlyList<string> diagnostics)
    {
        ValidationIssues.Clear();

        for (var i = 0; i < diagnostics.Count; i++)
            ValidationIssues.Add(new BlueprintDiagnosticRow { Message = diagnostics[i] });

        ValidationVisibility = ValidationIssues.Count > 0 ? UIVisibility.Visible : UIVisibility.Collapsed;
    }

    protected override async Task OnExternalDataChangedAsync(DataChangeKind kind, CancellationToken cancellationToken)
    {
        await base.OnExternalDataChangedAsync(kind, cancellationToken).ConfigureAwait(false);

        if ((kind & (DataChangeKind.Cards | DataChangeKind.Settings)) != 0)
            await LoadBlueprintsAsync(BlueprintId, cancellationToken, runtimeActive: true).ConfigureAwait(false);
    }

    [UICommand]
    public async Task<UICommandResult> SelectBlueprintAsync(CancellationToken cancellationToken)
    {
        if (BlueprintId is string id && Slug.IsValidId(id) && await Data.Blueprints.ReadAsync(id, cancellationToken).ConfigureAwait(false) is Blueprint blueprint)
        {
            ShowBlueprint(new StoredDocument<Blueprint>(id, blueprint));

            return UICommandResult.Ok([new PushAddressEffect(new Dictionary<string, object?> { [AppRoutes.CardParameter] = id }), new CloseDialogEffect(OptionDialogKey), new CloseDialogEffect(CategoryDialogKey)]);
        }

        await LoadBlueprintsAsync(null, cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok();
    }

    [UICommand]
    public async Task<UICommandResult> CreateBlueprintAsync(bool copy, CancellationToken cancellationToken)
    {
        _renamingId = null;
        _creatingBlueprint = true;
        _copyingBlueprintId = copy ? BlueprintId : null;
        RenameDialogTitle = new UIPhrase(copy ? UIStandardAction.Duplicate.Title : "chatai.blueprint.new-name");
        RenameDialogAction = new UIPhrase(copy ? UIStandardAction.Duplicate.Title : "chatai.card.create");

        if (copy && BlueprintId is string sourceId && Slug.IsValidId(sourceId) && await Data.Blueprints.ReadAsync(sourceId, cancellationToken).ConfigureAwait(false) is Blueprint source)
        {
            var copyPattern = Context.Translate("chatai.settings.copy-name") ?? "{name} (copy)";
            RenameName = copyPattern.Replace("{name}", source.Name, StringComparison.Ordinal);
        }
        else
        {
            RenameName = string.Empty;
        }

        return UICommandResult.Ok([new OpenDialogEffect(RenameDialogKey)]);
    }

    [UICommand]
    public Task<UICommandResult> BlueprintMenuActionAsync(string action, CancellationToken cancellationToken)
        => action switch
        {
            RenameAction => AskRenameAsync(cancellationToken),
            CopyAction => CreateBlueprintAsync(copy: true, cancellationToken),
            DeleteAction => AskDeleteAsync(cancellationToken),
            _ => Task.FromResult(UICommandResult.Ok())
        };

    [UICommand]
    public async Task<UICommandResult> AskRenameAsync(CancellationToken cancellationToken)
    {
        if (BlueprintId is not string id || !Slug.IsValidId(id) || await Data.Blueprints.ReadAsync(id, cancellationToken).ConfigureAwait(false) is not Blueprint current)
            return UICommandResult.Ok();

        _creatingBlueprint = false;
        _copyingBlueprintId = null;
        _renamingId = id;
        RenameDialogTitle = new UIPhrase("chatai.settings.rename.title");
        RenameDialogAction = new UIPhrase("chatai.settings.rename");
        RenameName = current.Name;

        return UICommandResult.Ok([new OpenDialogEffect(RenameDialogKey)]);
    }

    [UICommand]
    public async Task<UICommandResult> AskDeleteAsync(CancellationToken cancellationToken)
    {
        if (BlueprintId is not string id || !Slug.IsValidId(id) || await Data.Blueprints.ReadAsync(id, cancellationToken).ConfigureAwait(false) is not Blueprint current)
            return UICommandResult.Ok();

        _deletingId = id;
        DeleteQuestion = UIPhrase.Of("chatai.blueprint.delete.question", ("name", current.Name));

        return UICommandResult.Ok([new OpenDialogEffect(DeleteDialogKey)]);
    }

    [UICommand]
    public async Task<UICommandResult> RenameAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        var creating = _creatingBlueprint;
        var copySourceId = _copyingBlueprintId;
        var id = _renamingId;
        var name = RenameName.Trim();

        _creatingBlueprint = false;
        _copyingBlueprintId = null;
        _renamingId = null;

        if (creating)
        {
            Blueprint created;

            if (copySourceId is not null && Slug.IsValidId(copySourceId) && await Data.Blueprints.ReadAsync(copySourceId, cancellationToken).ConfigureAwait(false) is Blueprint source)
            {
                var copyPattern = Context.Translate("chatai.settings.copy-name") ?? "{name} (copy)";
                var chosenName = name.Length > 0 ? name : copyPattern.Replace("{name}", source.Name, StringComparison.Ordinal);
                created = source with { Name = chosenName };
            }
            else
            {
                var chosenName = name.Length > 0 ? name : Context.Translate("chatai.blueprint.new-name") ?? Blueprint.DefaultName;
                created = new Blueprint { Name = chosenName };
            }

            var createdId = await Data.Blueprints.CreateAsync(created, cancellationToken).ConfigureAwait(false);

            if (copySourceId is not null && Slug.IsValidId(copySourceId) && Data.Blueprints.Exists(copySourceId))
                CardPictures.Copy(Data.Blueprints, copySourceId, createdId);

            await LoadBlueprintsAsync(createdId, cancellationToken).ConfigureAwait(false);
            await LoadChatsAsync(cancellationToken, runtimeActive: false).ConfigureAwait(false);

            return UICommandResult.Ok([new CloseDialogEffect(RenameDialogKey), new PushAddressEffect(new Dictionary<string, object?> { [AppRoutes.CardParameter] = createdId })]);
        }

        if (id is not null && name.Length > 0 && Slug.IsValidId(id) && await Data.Blueprints.ReadAsync(id, cancellationToken).ConfigureAwait(false) is Blueprint current)
        {
            var newId = await DocumentRenames.SaveBlueprintAsync(Data, id, current with { Name = name }, cancellationToken).ConfigureAwait(false);
            await LoadBlueprintsAsync(newId, cancellationToken).ConfigureAwait(false);
            await LoadChatsAsync(cancellationToken, runtimeActive: false).ConfigureAwait(false);

            return UICommandResult.Ok([new CloseDialogEffect(RenameDialogKey), new PushAddressEffect(new Dictionary<string, object?> { [AppRoutes.CardParameter] = newId })]);
        }

        return UICommandResult.Ok([new CloseDialogEffect(RenameDialogKey)]);
    }

    [UICommand]
    public async Task<UICommandResult> DeleteAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        var id = _deletingId;
        _deletingId = null;

        if (id is not null && Slug.IsValidId(id))
        {
            _ = Data.Blueprints.Delete(id);

            foreach (StoredDocument<CharacterProfile> stored in KnownProfiles)
            {
                if (string.Equals(stored.Document.Blueprint, id, StringComparison.Ordinal))
                    await Data.Profiles.WriteAsync(stored.Id, stored.Document with { Blueprint = null }, cancellationToken).ConfigureAwait(false);
            }

            await LoadBlueprintsAsync(null, cancellationToken).ConfigureAwait(false);
            await LoadChatsAsync(cancellationToken, runtimeActive: false).ConfigureAwait(false);

            return UICommandResult.Ok([new CloseDialogEffect(DeleteDialogKey), new CloseDialogEffect(OptionDialogKey), new CloseDialogEffect(CategoryDialogKey), new PushAddressEffect(new Dictionary<string, object?> { [AppRoutes.CardParameter] = BlueprintId })]);
        }

        return UICommandResult.Ok([new CloseDialogEffect(DeleteDialogKey)]);
    }

    [UICommand]
    public async Task<UICommandResult> AddCategoryAsync(CancellationToken cancellationToken)
    {
        if (BlueprintId is null)
            return UICommandResult.Ok();

        var index = Categories.Count + 1;
        var baseKey = $"slot-{index.ToString(CultureInfo.InvariantCulture)}";

        while (Categories.Any(cat => string.Equals(cat.Key, baseKey, StringComparison.OrdinalIgnoreCase)))
        {
            index++;
            baseKey = $"slot-{index.ToString(CultureInfo.InvariantCulture)}";
        }

        BlueprintCategoryRow added = new()
        {
            Key = baseKey,
            Title = Context.Translate("chatai.blueprint.category.new") ?? "New category",
            Kind = nameof(BlueprintCategoryKind.Variant),
            Required = true
        };
        added.Options.Add(new BlueprintOptionRow
        {
            OptionId = "option-1",
            Label = $"{Context.Translate("chatai.blueprint.option.new") ?? "Option"} 1"
        });

        Categories.Add(added);
        await SaveBlueprintAsync(cancellationToken).ConfigureAwait(false);
        BindEditingCategory(added);

        return UICommandResult.Ok([new OpenDialogEffect(CategoryDialogKey)]);
    }

    [UICommand]
    public Task SaveBlueprintAsync(CancellationToken cancellationToken)
        => SaveBlueprintCoreAsync(cancellationToken);

    private async Task SaveBlueprintCoreAsync(CancellationToken cancellationToken, string? singleCategoryId = null, bool refreshCategoryOptions = true)
    {
        if (BlueprintId is not string id || !Slug.IsValidId(id))
            return;

        using IDisposable originScope = TrackWriteOrigin();

        for (var i = 0; i < BlueprintGreetings.Count; i++)
            BlueprintGreetings[i].RefreshHeader();

        HashSet<string>? adjustedCategoryIds = singleCategoryId is not null ? [with(StringComparer.Ordinal)] : null;
        Blueprint built = BuildBlueprint(adjustedCategoryIds);

        if (singleCategoryId is null)
        {
            RefreshCategoryRows();
        }
        else
        {
            var fallbackTitle = Context.Translate("chatai.card.untitled") ?? "Untitled";
            var optionFallbackTitle = Context.Translate("chatai.blueprint.option.new") ?? "Option";

            if (Categories.TryGet(singleCategoryId, out BlueprintCategoryRow? targetRow))
                targetRow.RefreshPresentation(fallbackTitle, optionFallbackTitle, refreshOptions: refreshCategoryOptions);

            if (adjustedCategoryIds is not null)
            {
                foreach (var adjustedId in adjustedCategoryIds)
                {
                    if (!string.Equals(adjustedId, singleCategoryId, StringComparison.Ordinal) && Categories.TryGet(adjustedId, out BlueprintCategoryRow? adjustedRow))
                        adjustedRow.RefreshPresentation(fallbackTitle, optionFallbackTitle, refreshOptions: false);
                }
            }
        }

        SetValidationDiagnostics(BlueprintEngine.Validate(built));
        var panelVersionBefore = Data.PanelVersion;
        await Data.Blueprints.WriteAsync(id, built, cancellationToken).ConfigureAwait(false);
        PatchKnownBlueprint(id, built);
        AdvanceLoadedPanelVersion(panelVersionBefore);
    }

    [UICommand]
    public async Task SaveBlueprintBackgroundAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (BlueprintId is not string id || !Slug.IsValidId(id) || await TakePictureAsync(BlueprintBackground, cancellationToken).ConfigureAwait(false) is not var (content, contentType))
            return;

        var panelVersionBefore = Data.PanelVersion;
        await CardPictures.WriteAsync(Data.Blueprints, id, CardPictures.Background, content, contentType, cancellationToken).ConfigureAwait(false);
        BlueprintBackground.Show(Pictures.BlueprintBackgroundOf(id));
        AdvanceLoadedPanelVersion(panelVersionBefore);
        OnCardsLoaded();
    }

    [UICommand]
    public Task RemoveBlueprintBackgroundAsync()
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (BlueprintId is not string id || !Slug.IsValidId(id))
            return Task.CompletedTask;

        var panelVersionBefore = Data.PanelVersion;
        CardPictures.Delete(Data.Blueprints, id, CardPictures.Background);
        BlueprintBackground.Show(Pictures.BlueprintBackgroundOf(id));
        AdvanceLoadedPanelVersion(panelVersionBefore);
        OnCardsLoaded();
        return Task.CompletedTask;
    }

    [UICommand]
    public void AddBlueprintGreeting()
    {
        GreetingItem item = new();
        BlueprintGreetings.Add(item);

        foreach (GreetingItem entry in BlueprintGreetings)
            entry.Expanded = entry.Id == item.Id;
    }

    [UICommand]
    public async Task RemoveBlueprintGreetingAsync(string greetingId, CancellationToken cancellationToken)
    {
        if (!BlueprintGreetings.Remove(greetingId))
            return;

        await SaveBlueprintAsync(cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task UploadBlueprintGalleryAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        var selectionId = BlueprintGallerySelectionId;
        BlueprintGallerySelectionId = null;

        if (BlueprintId is not string id || !Slug.IsValidId(id))
            return;

        List<(string FileName, byte[] Content, string? ContentType)> uploaded = await ReadUploadedPicturesAsync(selectionId, cancellationToken).ConfigureAwait(false);

        if (uploaded.Count == 0)
            return;

        for (var i = 0; i < uploaded.Count; i++)
            _ = await GalleryPictures.WriteBlueprintAsync(Data, id, uploaded[i].FileName, uploaded[i].Content, uploaded[i].ContentType, cancellationToken).ConfigureAwait(false);

        await RefreshBlueprintGalleryAsync(id, cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshBlueprintGalleryAsync(string id, CancellationToken cancellationToken)
    {
        Blueprint? blueprint = await Data.Blueprints.ReadAsync(id, cancellationToken).ConfigureAwait(false);
        _blueprintImageTags = blueprint?.ImageTags ?? FrozenDictionary<string, string>.Empty;
        ShowBlueprintGallery(id, _blueprintImageTags);
    }

    [UICommand]
    public async Task ReplaceBlueprintGalleryAsync(string imageId, CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (BlueprintId is not string id || !Slug.IsValidId(id) || !BlueprintGallery.TryGet(imageId, out GalleryItem? item))
            return;

        List<(string FileName, byte[] Content, string? ContentType)> uploaded = await ReadUploadedPicturesAsync(item.TakeReplaceUpload(), cancellationToken).ConfigureAwait(false);

        if (uploaded.Count == 0)
            return;

        if (await GalleryPictures.ReplaceBlueprintAsync(Data, id, imageId, uploaded[0].Content, uploaded[0].ContentType, cancellationToken).ConfigureAwait(false) is not null)
            item.Preview = Pictures.BlueprintGalleryImageOf(id, imageId);
    }

    [UICommand]
    public async Task<UICommandResult> BlueprintGalleryActionAsync(string action, string imageId, CancellationToken cancellationToken)
    {
        if (BlueprintId is not string id || !Slug.IsValidId(id))
            return UICommandResult.Ok();

        if (action == GalleryTagAction && BlueprintGallery.TryGet(imageId, out GalleryItem? item))
            return OpenBlueprintGalleryTagDialog(id, imageId, item.Tag);

        if (action == GalleryDeleteAction)
        {
            using IDisposable originScope = TrackWriteOrigin();
            await GalleryPictures.DeleteBlueprintAsync(Data, id, imageId, cancellationToken).ConfigureAwait(false);
            _ = BlueprintGallery.Remove(imageId);
            Blueprint? refreshed = await Data.Blueprints.ReadAsync(id, cancellationToken).ConfigureAwait(false);
            _blueprintImageTags = refreshed?.ImageTags ?? FrozenDictionary<string, string>.Empty;
        }

        return UICommandResult.Ok();
    }

    protected override Task OnBlueprintGalleryChangedAsync(string blueprintId, CancellationToken cancellationToken)
        => string.Equals(BlueprintId, blueprintId, StringComparison.Ordinal)
            ? RefreshBlueprintGalleryAsync(blueprintId, cancellationToken)
            : Task.CompletedTask;

    private Blueprint BuildBlueprint(HashSet<string>? adjustedCategoryIds = null)
    {
        List<BlueprintCategory> categories = [with(Categories.Count)];
        HashSet<string> usedKeys = [with(StringComparer.OrdinalIgnoreCase)];

        for (var i = 0; i < Categories.Count; i++)
        {
            BlueprintCategoryRow row = Categories[i];
            var previousKey = row.Key;
            var normalizedKey = BlueprintEngine.NormalizeKey(row.Key);

            if (normalizedKey.Length == 0 || BlueprintEngine.IsReservedKey(normalizedKey))
                normalizedKey = BlueprintEngine.NormalizeKey(Slug.Of(row.Title));

            if (normalizedKey.Length == 0 || BlueprintEngine.IsReservedKey(normalizedKey))
                normalizedKey = $"slot-{(i + 1).ToString(CultureInfo.InvariantCulture)}";

            var uniqueKey = normalizedKey;
            var suffix = 2;

            while (!usedKeys.Add(uniqueKey))
            {
                uniqueKey = $"{normalizedKey}-{suffix.ToString(CultureInfo.InvariantCulture)}";
                suffix++;
            }

            if (!string.Equals(previousKey, uniqueKey, StringComparison.Ordinal))
            {
                row.Key = uniqueKey;
                _ = adjustedCategoryIds?.Add(row.Id);
            }
            BlueprintCategoryKind kind = BlueprintCategoryRow.ParseKind(row.Kind);
            var isName = string.Equals(uniqueKey, BlueprintEngine.NameKey, StringComparison.OrdinalIgnoreCase);
            var min = Math.Max(0, (int)row.RandomMin);
            var max = Math.Max(min, (int)row.RandomMax);
            row.RandomMin = min;
            row.RandomMax = max;

            List<BlueprintOption> options = [];

            if (kind != BlueprintCategoryKind.Value)
            {
                HashSet<string> usedOptionIds = [with(StringComparer.OrdinalIgnoreCase)];

                for (var j = 0; j < row.Options.Count; j++)
                {
                    BlueprintOptionRow optRow = row.Options[j];
                    var baseOptId = BlueprintEngine.NormalizeKey(optRow.OptionId, allowLeadingDigit: true);

                    if (baseOptId.Length == 0)
                        baseOptId = BlueprintEngine.NormalizeKey(Slug.Of(optRow.Label), allowLeadingDigit: true);

                    if (baseOptId.Length == 0)
                        baseOptId = $"option-{(j + 1).ToString(CultureInfo.InvariantCulture)}";

                    var uniqueOptId = baseOptId;
                    var optSuffix = 2;

                    while (!usedOptionIds.Add(uniqueOptId))
                    {
                        uniqueOptId = $"{baseOptId}-{optSuffix.ToString(CultureInfo.InvariantCulture)}";
                        optSuffix++;
                    }

                    optRow.OptionId = uniqueOptId;
                    Dictionary<string, string>? optionParts = null;

                    for (var k = 0; k < optRow.Parts.Count; k++)
                    {
                        var partKey = BlueprintEngine.NormalizeKey(optRow.Parts[k].PartKey);
                        var partText = TrimOptionBlock(optRow.Parts[k].Text);

                        if (partKey.Length == 0 || partText is null)
                            continue;

                        optionParts ??= [with(StringComparer.OrdinalIgnoreCase)];
                        optionParts[partKey] = optionParts.TryGetValue(partKey, out var existingPart)
                            ? $"{existingPart}\n{partText}"
                            : partText;
                    }

                    options.Add(new BlueprintOption
                    {
                        Id = uniqueOptId,
                        Label = string.IsNullOrWhiteSpace(optRow.Label) ? uniqueOptId : optRow.Label.Trim(),
                        When = NullIfBlank(optRow.When),
                        Default = NullIfBlank(optRow.DefaultValue),
                        Text = optRow.Text.Trim('\r', '\n'),
                        Parts = optionParts
                    });
                }
            }

            categories.Add(new BlueprintCategory
            {
                Key = uniqueKey,
                Title = string.IsNullOrWhiteSpace(row.Title) ? uniqueKey : row.Title.Trim(),
                Kind = isName ? BlueprintCategoryKind.Value : kind,
                Section = NullIfBlank(row.Section),
                Group = isName ? null : NullIfBlank(row.RowGroup),
                When = isName ? null : NullIfBlank(row.When),
                Required = isName || row.Required,
                Custom = !isName && kind != BlueprintCategoryKind.Value && row.Custom,
                Default = kind == BlueprintCategoryKind.Value ? NullIfBlank(row.DefaultValue) : null,
                Placeholder = kind == BlueprintCategoryKind.Value ? NullIfBlank(row.Placeholder) : null,
                Template = kind == BlueprintCategoryKind.Value ? NullIfBlank(row.ValueTemplate) : null,
                Random = kind == BlueprintCategoryKind.Value
                    ? [.. row.RandomPool.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
                    : [],
                Separator = BlueprintCategoryRow.ParseSeparator(row.Separator),
                RandomMin = min,
                RandomMax = max,
                Options = options
            });
        }

        string[] greetings =
        [
            .. BlueprintGreetings
                .Select(static g => g.Text.TrimEnd('\r', '\n'))
                .Where(static text => !string.IsNullOrWhiteSpace(text))
        ];

        return new Blueprint
        {
            Name = string.IsNullOrWhiteSpace(BlueprintName) ? Blueprint.DefaultName : BlueprintName.Trim(),
            Description = BlueprintDescription.TrimEnd('\r', '\n'),
            FirstMessages = greetings,
            ExampleMessages = BlueprintExampleMessages.TrimEnd('\r', '\n'),
            AuthorsNote = NullIfBlank(BlueprintAuthorsNote),
            ImageTags = _blueprintImageTags,
            Categories = categories,
            Template = Template.Trim('\r', '\n')
        };
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? TrimOptionBlock(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim('\r', '\n');

        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }
}
