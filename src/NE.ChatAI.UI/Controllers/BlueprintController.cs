using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

/// <summary>One schema validation message surfaced on <c>/blueprint</c>.</summary>
internal sealed partial class BlueprintDiagnosticRow : RecursiveObservable, IBindableItem, IContentItem
{
    [RecursiveMember(false)]
    public string Id { get; } = Guid.CreateVersion7().ToString("N", CultureInfo.InvariantCulture);

    public bool IsContent => true;

    [RecursiveMember]
    public partial string Message { get; set; } = string.Empty;
}

/// <summary>One editable <c>[&lt;key&gt;]</c> prompt sub-block inside a <see cref="BlueprintOptionRow"/> on <c>/blueprint</c>.</summary>
internal sealed partial class BlueprintOptionPartRow : RecursiveObservable, IBindableItem, IContentItem
{
    [RecursiveMember(false)]
    public string Id { get; init; } = Guid.CreateVersion7().ToString("N", CultureInfo.InvariantCulture);

    public bool IsContent => true;

    [RecursiveMember]
    public partial string PartKey { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string Text { get; set; } = string.Empty;

    public BlueprintOptionPartRow Clone()
        => new()
        {
            Id = Id,
            PartKey = PartKey,
            Text = Text
        };
}

/// <summary>One editable choice inside a <see cref="BlueprintCategoryRow"/> on <c>/blueprint</c>.</summary>
internal sealed partial class BlueprintOptionRow : RecursiveObservable, IBindableItem, IContentItem
{
    [RecursiveMember(false)]
    public string Id { get; init; } = Guid.CreateVersion7().ToString("N", CultureInfo.InvariantCulture);

    public bool IsContent => true;

    [RecursiveMember]
    public partial string Header { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string Summary { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string SearchText { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string OptionId { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public string Label { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public string When { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public string DefaultValue { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public string Text { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public List<BlueprintOptionPartRow> Parts { get; init; } = [];

    public BlueprintOptionRow Clone()
        => new()
        {
            Id = Id,
            Header = Header,
            Summary = Summary,
            SearchText = SearchText,
            OptionId = OptionId,
            Label = Label,
            When = When,
            DefaultValue = DefaultValue,
            Text = Text,
            Parts = [.. Parts.Select(static part => part.Clone())]
        };

    public void CopyFrom(BlueprintOptionRow source)
    {
        Header = source.Header;
        Summary = source.Summary;
        SearchText = source.SearchText;
        OptionId = source.OptionId;
        Label = source.Label;
        When = source.When;
        DefaultValue = source.DefaultValue;
        Text = source.Text;
        Parts.Clear();

        for (var i = 0; i < source.Parts.Count; i++)
            Parts.Add(source.Parts[i].Clone());
    }

    public void RefreshPresentation(string fallbackTitle)
    {
        Header = !string.IsNullOrWhiteSpace(Label)
            ? Label.Trim()
            : !string.IsNullOrWhiteSpace(OptionId)
                ? OptionId.Trim()
                : fallbackTitle;

        List<string> details = [];

        if (!string.IsNullOrWhiteSpace(DefaultValue))
            details.Add($"default: {DefaultValue.Trim()}");

        if (!string.IsNullOrWhiteSpace(When))
            details.Add($"when: {When.Trim()}");

        var fallbackPartText = string.Empty;
        HashSet<string> seenPartKeys = [with(StringComparer.OrdinalIgnoreCase)];

        for (var i = 0; i < Parts.Count; i++)
        {
            var normalized = BlueprintEngine.NormalizeKey(Parts[i].PartKey);

            if (normalized.Length == 0 || string.IsNullOrWhiteSpace(Parts[i].Text))
                continue;

            if (seenPartKeys.Add(normalized))
                details.Add(BlueprintMarkdown.FormatPartHeader(normalized));

            if (fallbackPartText.Length == 0)
                fallbackPartText = Parts[i].Text;
        }

        var snippet = FirstLineSnippet(Text);

        if (snippet.Length == 0)
            snippet = FirstLineSnippet(fallbackPartText);

        if (snippet.Length > 0)
            details.Add(snippet);

        Summary = string.Join(" · ", details);
        SearchText = $"{Header} {OptionId} {Summary}";
    }

    private static string FirstLineSnippet(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        foreach (var rawLine in raw.Split('\n'))
        {
            var trimmed = rawLine.Trim();

            if (trimmed.Length == 0)
                continue;

            return trimmed.Length <= 56 ? trimmed : $"{trimmed[..56]}...";
        }

        return string.Empty;
    }
}

/// <summary>One editable category entry in the <c>/blueprint</c> table.</summary>
internal sealed partial class BlueprintCategoryRow : RecursiveObservable, IBindableItem, IContentItem
{
    [RecursiveMember(false)]
    public string Id { get; } = Guid.CreateVersion7().ToString("N", CultureInfo.InvariantCulture);

    public bool IsContent => true;

    [RecursiveMember]
    public partial string Header { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string MacroTag { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string KindSummary { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string Summary { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string SearchText { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public string Key { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public string Title { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public string Kind { get; set; } = nameof(BlueprintCategoryKind.Variant);

    [RecursiveMember(false)]
    public string Section { get; set; } = string.Empty;

    // Named RowGroup rather than Group so TableComponent never treats category rows as grouped items.
    [RecursiveMember(false)]
    public string RowGroup { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public string When { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public bool Required { get; set; } = true;

    [RecursiveMember(false)]
    public bool Custom { get; set; }

    [RecursiveMember(false)]
    public string DefaultValue { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public string Placeholder { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public string ValueTemplate { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public string RandomPool { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public string Separator { get; set; } = nameof(BlueprintSeparator.Newline);

    [RecursiveMember(false)]
    public decimal RandomMin { get; set; }

    [RecursiveMember(false)]
    public decimal RandomMax { get; set; } = 2;

    [RecursiveMember(false)]
    public List<BlueprintOptionRow> Options { get; } = [];

    public void RefreshPresentation(string fallbackTitle, string optionFallbackTitle, bool refreshOptions = true)
    {
        if (refreshOptions)
        {
            for (var j = 0; j < Options.Count; j++)
                Options[j].RefreshPresentation(optionFallbackTitle);
        }

        BlueprintCategoryKind parsedKind = ParseKind(Kind);
        Header = !string.IsNullOrWhiteSpace(Title) ? Title.Trim() : !string.IsNullOrWhiteSpace(Key) ? Key.Trim() : fallbackTitle;
        MacroTag = !string.IsNullOrWhiteSpace(Key) ? $"{{{{{Key.Trim()}}}}}" : string.Empty;
        KindSummary = parsedKind switch
        {
            BlueprintCategoryKind.Value => "value",
            BlueprintCategoryKind.Multi => $"multi · {Options.Count}",
            _ => $"single · {Options.Count}"
        };

        List<string> details = [];

        if (!string.IsNullOrWhiteSpace(Section))
            details.Add(Section.Trim());

        if (!string.IsNullOrWhiteSpace(RowGroup))
            details.Add($"group: {RowGroup.Trim()}");

        if (parsedKind != BlueprintCategoryKind.Value)
        {
            HashSet<string> seenParts = [with(StringComparer.OrdinalIgnoreCase)];

            for (var j = 0; j < Options.Count; j++)
            {
                List<BlueprintOptionPartRow> optionParts = Options[j].Parts;

                for (var k = 0; k < optionParts.Count; k++)
                {
                    var partKey = BlueprintEngine.NormalizeKey(optionParts[k].PartKey);

                    if (partKey.Length > 0 && !string.IsNullOrWhiteSpace(optionParts[k].Text) && seenParts.Add(partKey))
                        details.Add(BlueprintMarkdown.FormatPartHeader(partKey));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(When))
            details.Add($"when: {When.Trim()}");

        Summary = string.Join(" · ", details);
        SearchText = $"{Header} {Key} {Section} {RowGroup} {When}";
    }

    public static BlueprintCategoryKind ParseKind(string? raw)
        => Enum.TryParse(raw, ignoreCase: true, out BlueprintCategoryKind parsed) ? parsed : BlueprintCategoryKind.Variant;

    public static BlueprintSeparator ParseSeparator(string? raw)
        => Enum.TryParse(raw, ignoreCase: true, out BlueprintSeparator parsed) ? parsed : BlueprintSeparator.Newline;
}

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

    [RecursiveMember]
    public partial string BlueprintPostHistoryInstructions { get; set; } = string.Empty;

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
            BlueprintPostHistoryInstructions = string.Empty;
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
        BlueprintPostHistoryInstructions = blueprint.PostHistoryInstructions?.TrimEnd('\r', '\n') ?? string.Empty;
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
        var baseKey = $"slot_{index.ToString(CultureInfo.InvariantCulture)}";

        while (Categories.Any(cat => string.Equals(cat.Key, baseKey, StringComparison.OrdinalIgnoreCase)))
        {
            index++;
            baseKey = $"slot_{index.ToString(CultureInfo.InvariantCulture)}";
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
            OptionId = "option_1",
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
                normalizedKey = $"slot_{(i + 1).ToString(CultureInfo.InvariantCulture)}";

            var uniqueKey = normalizedKey;
            var suffix = 2;

            while (!usedKeys.Add(uniqueKey))
            {
                uniqueKey = $"{normalizedKey}_{suffix.ToString(CultureInfo.InvariantCulture)}";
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
                        baseOptId = $"option_{(j + 1).ToString(CultureInfo.InvariantCulture)}";

                    var uniqueOptId = baseOptId;
                    var optSuffix = 2;

                    while (!usedOptionIds.Add(uniqueOptId))
                    {
                        uniqueOptId = $"{baseOptId}_{optSuffix.ToString(CultureInfo.InvariantCulture)}";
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
            PostHistoryInstructions = NullIfBlank(BlueprintPostHistoryInstructions),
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

    private void BindEditingCategory(BlueprintCategoryRow row)
    {
        _editingCategoryId = row.Id;
        _editingOptionId = null;
        EditingKey = row.Key;
        EditingTitle = row.Title;
        EditingKind = row.Kind;
        EditingSection = row.Section;
        EditingGroup = row.RowGroup;
        EditingWhen = row.When;
        EditingRequired = row.Required;
        EditingCustom = row.Custom;
        EditingDefaultValue = row.DefaultValue;
        EditingPlaceholder = row.Placeholder;
        EditingValueTemplate = row.ValueTemplate;
        EditingRandomPool = row.RandomPool;
        EditingSeparator = row.Separator;
        EditingRandomMin = row.RandomMin;
        EditingRandomMax = row.RandomMax;
        RefreshEditingKindVisibilities();
        SyncEditingOptions(row);
    }

    private void RefreshEditingKindVisibilities()
    {
        BlueprintCategoryKind parsedKind = BlueprintCategoryRow.ParseKind(EditingKind);
        EditingValueVisibility = parsedKind == BlueprintCategoryKind.Value ? UIVisibility.Visible : UIVisibility.Collapsed;
        EditingMultiVisibility = parsedKind == BlueprintCategoryKind.Multi ? UIVisibility.Visible : UIVisibility.Collapsed;
        EditingOptionsVisibility = parsedKind != BlueprintCategoryKind.Value ? UIVisibility.Visible : UIVisibility.Collapsed;
    }

    private void SyncEditingOptions(BlueprintCategoryRow row, bool refreshOptionPresentations = true)
    {
        var optionFallback = Context.Translate("chatai.blueprint.option.new") ?? "Option";
        HashSet<string> kept = [with(StringComparer.Ordinal)];

        for (var i = 0; i < row.Options.Count; i++)
            _ = kept.Add(row.Options[i].Id);

        for (var i = EditingOptions.Count - 1; i >= 0; i--)
        {
            if (!kept.Contains(EditingOptions[i].Id))
                _ = EditingOptions.Remove(EditingOptions[i].Id);
        }

        for (var i = 0; i < row.Options.Count; i++)
        {
            BlueprintOptionRow source = row.Options[i];

            if (refreshOptionPresentations)
                source.RefreshPresentation(optionFallback);

            if (EditingOptions.TryGet(source.Id, out BlueprintOptionRow? existing))
            {
                existing.CopyFrom(source);

                if (!string.Equals(EditingOptions[i].Id, source.Id, StringComparison.Ordinal))
                    _ = EditingOptions.Move(source.Id, i);
            }
            else
            {
                EditingOptions.Insert(i, source.Clone());
            }
        }
    }

    [UICommand]
    public UICommandResult EditCategory(string categoryId)
    {
        if (!Categories.TryGet(categoryId, out BlueprintCategoryRow? row))
            return UICommandResult.Ok();

        BindEditingCategory(row);

        return UICommandResult.Ok([new OpenDialogEffect(CategoryDialogKey)]);
    }

    [UICommand]
    public async Task SaveEditingCategoryAsync(CancellationToken cancellationToken)
    {
        if (_editingCategoryId is null || !Categories.TryGet(_editingCategoryId, out BlueprintCategoryRow? row))
            return;

        row.Key = EditingKey;
        row.Title = EditingTitle;
        row.Kind = EditingKind;
        row.Section = EditingSection;
        row.RowGroup = EditingGroup;
        row.When = EditingWhen;
        row.Required = EditingRequired;
        row.Custom = EditingCustom;
        row.DefaultValue = EditingDefaultValue;
        row.Placeholder = EditingPlaceholder;
        row.ValueTemplate = EditingValueTemplate;
        row.RandomPool = EditingRandomPool;
        row.Separator = EditingSeparator;
        row.RandomMin = EditingRandomMin;
        row.RandomMax = EditingRandomMax;
        RefreshEditingKindVisibilities();

        await SaveBlueprintCoreAsync(cancellationToken, singleCategoryId: row.Id, refreshCategoryOptions: false).ConfigureAwait(false);
        EditingKey = row.Key;
        EditingRandomMin = row.RandomMin;
        EditingRandomMax = row.RandomMax;

        if (EditingOptions.Count != row.Options.Count)
            SyncEditingOptions(row, refreshOptionPresentations: false);
    }

    [UICommand]
    public async Task<UICommandResult> RemoveCategoryAsync(string categoryId, CancellationToken cancellationToken)
    {
        if (!Categories.Remove(categoryId))
            return UICommandResult.Ok();

        await SaveBlueprintAsync(cancellationToken).ConfigureAwait(false);

        if (string.Equals(_editingCategoryId, categoryId, StringComparison.Ordinal))
        {
            _editingCategoryId = null;
            _editingOptionId = null;

            return UICommandResult.Ok([new CloseDialogEffect(OptionDialogKey), new CloseDialogEffect(CategoryDialogKey)]);
        }

        return UICommandResult.Ok();
    }

    [UICommand]
    public async Task MoveCategoryAsync(string categoryId, int index, CancellationToken cancellationToken)
    {
        if (Categories.Count <= 1 || !Categories.TryGet(categoryId, out _))
            return;

        var target = Math.Clamp(index, 0, Categories.Count - 1);
        _ = Categories.Move(categoryId, target);
        await SaveBlueprintAsync(cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task<UICommandResult> OpenNewOptionDialogAsync(CancellationToken cancellationToken)
    {
        if (_editingCategoryId is null || !Categories.TryGet(_editingCategoryId, out BlueprintCategoryRow? category))
            return UICommandResult.Ok();

        BlueprintOptionRow added = CreateNextOptionRow(category);
        category.Options.Add(added);
        var optionFallback = Context.Translate("chatai.blueprint.option.new") ?? "Option";
        added.RefreshPresentation(optionFallback);
        await SaveBlueprintCoreAsync(cancellationToken, singleCategoryId: category.Id, refreshCategoryOptions: false).ConfigureAwait(false);
        added.RefreshPresentation(optionFallback);
        SyncEditingOptions(category, refreshOptionPresentations: false);
        BindEditingOption(added);

        return UICommandResult.Ok([new OpenDialogEffect(OptionDialogKey)]);
    }

    private BlueprintOptionRow CreateNextOptionRow(BlueprintCategoryRow category)
    {
        var index = category.Options.Count + 1;
        var optionId = $"option_{index.ToString(CultureInfo.InvariantCulture)}";

        while (category.Options.Any(opt => string.Equals(opt.OptionId, optionId, StringComparison.OrdinalIgnoreCase)))
        {
            index++;
            optionId = $"option_{index.ToString(CultureInfo.InvariantCulture)}";
        }

        return new BlueprintOptionRow
        {
            OptionId = optionId,
            Label = $"{Context.Translate("chatai.blueprint.option.new") ?? "Option"} {index.ToString(CultureInfo.InvariantCulture)}"
        };
    }

    private void BindEditingOption(BlueprintOptionRow option)
    {
        _editingOptionId = option.Id;
        EditingOptionCode = option.OptionId;
        EditingOptionLabel = option.Label;
        EditingOptionWhen = option.When;
        EditingOptionDefault = option.DefaultValue;
        EditingOptionText = option.Text;
        EditingOptionParts.Clear();

        for (var i = 0; i < option.Parts.Count; i++)
            EditingOptionParts.Add(option.Parts[i].Clone());
    }

    [UICommand]
    public UICommandResult EditOption(string optionId)
    {
        if (_editingCategoryId is null || !Categories.TryGet(_editingCategoryId, out BlueprintCategoryRow? category))
            return UICommandResult.Ok();

        var index = IndexOfOption(category.Options, optionId);

        if (index < 0)
            return UICommandResult.Ok();

        BindEditingOption(category.Options[index]);

        return UICommandResult.Ok([new OpenDialogEffect(OptionDialogKey)]);
    }

    private static int IndexOfOption(List<BlueprintOptionRow> options, string optionId)
    {
        for (var i = 0; i < options.Count; i++)
        {
            if (string.Equals(options[i].Id, optionId, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    [UICommand]
    public void AddEditingOptionPart()
        => EditingOptionParts.Add(new BlueprintOptionPartRow { PartKey = SuggestNextPartKey() });

    private string SuggestNextPartKey(string? excludePartId = null)
    {
        HashSet<string> current = [with(StringComparer.OrdinalIgnoreCase)];

        for (var i = 0; i < EditingOptionParts.Count; i++)
        {
            if (excludePartId is not null && string.Equals(EditingOptionParts[i].Id, excludePartId, StringComparison.Ordinal))
                continue;

            var normalized = BlueprintEngine.NormalizeKey(EditingOptionParts[i].PartKey);

            if (normalized.Length > 0)
                _ = current.Add(normalized);
        }

        for (var i = 0; i < Categories.Count; i++)
        {
            BlueprintCategoryRow category = Categories[i];

            for (var j = 0; j < category.Options.Count; j++)
            {
                List<BlueprintOptionPartRow> optionParts = category.Options[j].Parts;

                for (var k = 0; k < optionParts.Count; k++)
                {
                    var candidate = BlueprintEngine.NormalizeKey(optionParts[k].PartKey);

                    if (candidate.Length > 0 && !current.Contains(candidate))
                        return candidate;
                }
            }
        }

        var index = 1;
        var fallback = "section_1";

        while (current.Contains(fallback))
        {
            index++;
            fallback = $"section_{index.ToString(CultureInfo.InvariantCulture)}";
        }

        return fallback;
    }

    [UICommand]
    public async Task RemoveEditingOptionPartAsync(string partId, CancellationToken cancellationToken)
    {
        if (!EditingOptionParts.Remove(partId))
            return;

        await SaveEditingOptionAsync(cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task SaveEditingOptionAsync(CancellationToken cancellationToken)
    {
        if (_editingCategoryId is null
            || _editingOptionId is null
            || !Categories.TryGet(_editingCategoryId, out BlueprintCategoryRow? category))
        {
            return;
        }

        var index = IndexOfOption(category.Options, _editingOptionId);

        if (index < 0)
            return;

        BlueprintOptionRow option = category.Options[index];
        option.OptionId = EditingOptionCode;
        option.Label = EditingOptionLabel;
        option.When = EditingOptionWhen;
        option.DefaultValue = EditingOptionDefault;
        option.Text = EditingOptionText;
        option.Parts.Clear();

        for (var i = 0; i < EditingOptionParts.Count; i++)
        {
            BlueprintOptionPartRow part = EditingOptionParts[i];
            var normalized = BlueprintEngine.NormalizeKey(part.PartKey);

            if (normalized.Length == 0)
                normalized = SuggestNextPartKey(part.Id);

            if (!string.Equals(part.PartKey, normalized, StringComparison.Ordinal))
                part.PartKey = normalized;

            option.Parts.Add(part.Clone());
        }

        var optionFallback = Context.Translate("chatai.blueprint.option.new") ?? "Option";
        option.RefreshPresentation(optionFallback);
        var codeBeforeBuild = option.OptionId;
        await SaveBlueprintCoreAsync(cancellationToken, singleCategoryId: category.Id, refreshCategoryOptions: false).ConfigureAwait(false);

        if (!string.Equals(codeBeforeBuild, option.OptionId, StringComparison.Ordinal))
            option.RefreshPresentation(optionFallback);

        EditingOptionCode = option.OptionId;

        if (EditingOptions.TryGet(option.Id, out BlueprintOptionRow? editingRow))
            editingRow.CopyFrom(option);
        else
            SyncEditingOptions(category, refreshOptionPresentations: false);
    }

    [UICommand]
    public async Task MoveEditingOptionAsync(string optionId, int index, CancellationToken cancellationToken)
    {
        if (_editingCategoryId is null || !Categories.TryGet(_editingCategoryId, out BlueprintCategoryRow? category))
            return;

        var currentIndex = IndexOfOption(category.Options, optionId);

        if (currentIndex < 0 || category.Options.Count <= 1)
            return;

        var target = Math.Clamp(index, 0, category.Options.Count - 1);

        if (currentIndex == target)
            return;

        BlueprintOptionRow moved = category.Options[currentIndex];
        category.Options.RemoveAt(currentIndex);
        category.Options.Insert(target, moved);
        _ = EditingOptions.Move(optionId, target);
        await SaveBlueprintAsync(cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task<UICommandResult> RemoveEditingOptionAsync(string optionId, CancellationToken cancellationToken)
    {
        if (_editingCategoryId is null || !Categories.TryGet(_editingCategoryId, out BlueprintCategoryRow? category))
            return UICommandResult.Ok();

        var index = IndexOfOption(category.Options, optionId);

        if (index < 0)
            return UICommandResult.Ok();

        category.Options.RemoveAt(index);
        _ = EditingOptions.Remove(optionId);
        await SaveBlueprintCoreAsync(cancellationToken, singleCategoryId: category.Id, refreshCategoryOptions: false).ConfigureAwait(false);

        if (string.Equals(_editingOptionId, optionId, StringComparison.Ordinal))
        {
            _editingOptionId = null;

            return UICommandResult.Ok([new CloseDialogEffect(OptionDialogKey)]);
        }

        return UICommandResult.Ok();
    }

    [UICommand]
    public async Task<UICommandResult> CloseOptionDialogAsync(CancellationToken cancellationToken)
    {
        await SaveEditingOptionAsync(cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok([new CloseDialogEffect(OptionDialogKey)]);
    }

    [UICommand]
    public async Task GenerateDefaultTemplateAsync(CancellationToken cancellationToken)
    {
        List<string> partOrder = [];
        Dictionary<string, int> lastCategoryForPart = [with(StringComparer.OrdinalIgnoreCase)];

        for (var i = 0; i < Categories.Count; i++)
        {
            BlueprintCategoryRow row = Categories[i];
            var key = BlueprintEngine.NormalizeKey(row.Key);

            if (key.Length == 0 || string.Equals(key, BlueprintEngine.NameKey, StringComparison.OrdinalIgnoreCase))
                continue;

            if (BlueprintCategoryRow.ParseKind(row.Kind) == BlueprintCategoryKind.Value)
                continue;

            for (var j = 0; j < row.Options.Count; j++)
            {
                List<BlueprintOptionPartRow> optionParts = row.Options[j].Parts;

                for (var k = 0; k < optionParts.Count; k++)
                {
                    var partKey = BlueprintEngine.NormalizeKey(optionParts[k].PartKey);

                    if (partKey.Length == 0 || string.IsNullOrWhiteSpace(optionParts[k].Text))
                        continue;

                    if (!lastCategoryForPart.ContainsKey(partKey))
                        partOrder.Add(partKey);

                    lastCategoryForPart[partKey] = i;
                }
            }
        }

        StringBuilder builder = new("# {{char}}");

        for (var i = 0; i < Categories.Count; i++)
        {
            var key = BlueprintEngine.NormalizeKey(Categories[i].Key);

            if (key.Length == 0 || string.Equals(key, BlueprintEngine.NameKey, StringComparison.OrdinalIgnoreCase))
                continue;

            _ = builder
                .Append("\n\n{{#if ")
                .Append(key)
                .Append("}}{{")
                .Append(key)
                .Append("}}{{/if}}");

            for (var p = 0; p < partOrder.Count; p++)
            {
                var partKey = partOrder[p];

                if (lastCategoryForPart[partKey] == i)
                {
                    _ = builder
                        .Append("\n{{#if ")
                        .Append(partKey)
                        .Append("}}\n\n")
                        .Append(BlueprintMarkdown.FormatPartHeader(partKey))
                        .Append("\n{{")
                        .Append(partKey)
                        .Append("}}{{/if}}");
                }
            }
        }

        Template = builder.ToString();
        await SaveBlueprintAsync(cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public UICommandResult OpenMarkdownDialog()
    {
        MarkdownDraft = BlueprintId is null ? string.Empty : BlueprintMarkdown.Format(BuildBlueprint());

        return UICommandResult.Ok([new OpenDialogEffect(MarkdownDialogKey)]);
    }

    [UICommand]
    public async Task<UICommandResult> ApplyMarkdownAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        IReadOnlyList<string> diagnostics = BlueprintMarkdown.Validate(MarkdownDraft);
        Blueprint parsed = BlueprintMarkdown.Parse(MarkdownDraft);
        string savedId;

        if (BlueprintId is string currentId && Slug.IsValidId(currentId) && await Data.Blueprints.ReadAsync(currentId, cancellationToken).ConfigureAwait(false) is Blueprint existing)
        {
            var keptName = string.Equals(parsed.Name, Blueprint.DefaultName, StringComparison.Ordinal) && !MarkdownDraft.TrimStart().StartsWith("# Blueprint |", StringComparison.OrdinalIgnoreCase)
                ? BlueprintName
                : parsed.Name;
            Blueprint updated = existing with
            {
                Name = keptName,
                Categories = parsed.Categories,
                Template = parsed.Template
            };
            savedId = await DocumentRenames.SaveBlueprintAsync(Data, currentId, updated, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            savedId = await Data.Blueprints.CreateAsync(parsed, cancellationToken).ConfigureAwait(false);
        }

        await LoadBlueprintsAsync(savedId, cancellationToken, explicitDiagnostics: diagnostics).ConfigureAwait(false);
        await LoadChatsAsync(cancellationToken, runtimeActive: false).ConfigureAwait(false);

        return UICommandResult.Ok([new CloseDialogEffect(MarkdownDialogKey), new PushAddressEffect(new Dictionary<string, object?> { [AppRoutes.CardParameter] = savedId }), new ShowNotificationEffect("chatai.blueprint.markdown.applied", UIColorStyle.Success)]);
    }
}
