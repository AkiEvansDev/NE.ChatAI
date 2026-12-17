using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Prompts;
using NE.ChatAI.Settings;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

/// <summary>One inline <c>{{value}}</c> parameter field rendered under a selected blueprint option.</summary>
internal sealed partial class ProfileParamItem : RecursiveObservable, IBindableItem, IContentItem
{
    [RecursiveMember(false)]
    public required string Id { get; init; }

    public bool IsContent => true;

    [RecursiveMember]
    public partial string Title { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string Placeholder { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string Value { get; set; } = string.Empty;
}

/// <summary>One reactive category row rendered inside a profile editor or chat-start assembly dialog.</summary>
internal sealed partial class ProfileFieldItem : RecursiveObservable, IBindableItem, IContentItem
{
    public const string SectionVariant = "section";
    public const string ValueVariant = "value";
    public const string SingleVariant = "single";
    public const string SingleExtraVariant = "single-extra";
    public const string MultiVariant = "multi";
    public const string MultiExtraVariant = "multi-extra";

    public static readonly UIResponsive<UIGridPlacement> Span24 = UIResponsive<UIGridPlacement>.Create(new UIGridPlacement(1, 1, 24, 1));
    public static readonly UIResponsive<UIGridPlacement> Span12 = UIResponsive<UIGridPlacement>.Create(new UIGridPlacement(1, 1, 24, 1), md: new UIGridPlacement(1, 1, 12, 1));
    public static readonly UIResponsive<UIGridPlacement> Span8 = UIResponsive<UIGridPlacement>.Create(new UIGridPlacement(1, 1, 24, 1), md: new UIGridPlacement(1, 1, 8, 1));
    public static readonly UIResponsive<UIGridPlacement> Span6 = UIResponsive<UIGridPlacement>.Create(new UIGridPlacement(1, 1, 24, 1), md: new UIGridPlacement(1, 1, 6, 1));

    [RecursiveMember(false)]
    public required string Id { get; init; }

    public bool IsContent => true;

    [RecursiveMember(false)]
    public bool IsSection { get; set; }

    [RecursiveMember(false)]
    public BlueprintCategoryKind Kind { get; set; }

    [RecursiveMember]
    public partial string TemplateKind { get; set; } = SingleVariant;

    [RecursiveMember]
    public partial UIResponsive<UIGridPlacement> Placement { get; set; } = Span24;

    [RecursiveMember]
    public partial string SectionTitle { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string Title { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string Placeholder { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string TextValue { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility RandomVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial string SelectedOption { get; set; } = string.Empty;

    [RecursiveMember]
    public partial IReadOnlyList<string> SelectedOptions { get; set; } = [];

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> Options { get; } = [];

    [RecursiveMember]
    public partial UIVisibility ParamsVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember(false)]
    public RecursiveCollection<ProfileParamItem> Params { get; } = [];

    [RecursiveMember]
    public partial UIVisibility CustomVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial string CustomNote { get; set; } = string.Empty;
}

/// <summary>Dynamic blueprint profile form state shared by the profile card editor and the new-profile constructor dialog.</summary>
internal abstract partial class ShellController
{
    public const string BlueprintStartDialogKey = "chatai-blueprint-start";
    public const string ProfilePreviewDialogKey = "chatai-profile-preview";
    public const string OptionalNoneOption = "__none__";

    private enum ProfileFormMode
    {
        CardEditor,
        CreateProfile
    }

    private ProfileFormMode _profileFormMode;
    private string? _activeProfileBlueprintId;
    private string _compiledProfileSheet = string.Empty;
    private Dictionary<string, BlueprintSelection> _profileSelections = [with(StringComparer.OrdinalIgnoreCase)];
    private (byte[] Content, string? ContentType)? _startAvatarData;

    [RecursiveMember(false)]
    public RecursiveCollection<ProfileFieldItem> CardProfileFields { get; } = [];

    [RecursiveMember(false)]
    public RecursiveCollection<ProfileFieldItem> StartProfileFields { get; } = [];

    [RecursiveMember]
    public partial string ProfilePreview { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility ProfileConfiguredVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility ProfileUnconfiguredVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember]
    public partial UIVisibility ProfileBlueprintPickerVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial PictureSlot StartAvatar { get; set; } = new();

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> StartPersonaOptions { get; } = [];

    [RecursiveMember]
    public partial string StartPersonaId { get; set; } = InheritedPersona;

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> StartWorldOptions { get; } = [];

    [RecursiveMember]
    public partial string StartWorldId { get; set; } = NoWorld;

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> StartBlueprintOptions { get; } = [];

    [RecursiveMember]
    public partial string StartBlueprintId { get; set; } = NoBlueprint;

    [RecursiveMember]
    public partial string StartProfileName { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility StartNameRandomVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIPhrase? StartTokens { get; set; }

    protected void ShowProfileCard(CharacterProfile profile)
    {
        _profileFormMode = ProfileFormMode.CardEditor;
        _activeProfileBlueprintId = profile.Blueprint ?? FindKnownBlueprint(null).Id;
        _profileSelections = CloneSelections(profile.Values);
        CardProfileFields.Clear();
        RebuildProfileFields(profile.Name);
    }

    private (string? Id, Blueprint Blueprint) ActiveFormBlueprint()
    {
        var preferred = _profileFormMode == ProfileFormMode.CardEditor
            ? (CardBlueprintId != NoBlueprint && !string.IsNullOrWhiteSpace(CardBlueprintId) ? CardBlueprintId : _activeProfileBlueprintId)
            : (StartBlueprintId != NoBlueprint && !string.IsNullOrWhiteSpace(StartBlueprintId) ? StartBlueprintId : _activeProfileBlueprintId);

        return FindKnownBlueprint(preferred);
    }

    private static Dictionary<string, BlueprintSelection> CloneSelections(IReadOnlyDictionary<string, BlueprintSelection>? source)
    {
        Dictionary<string, BlueprintSelection> copy = [with(StringComparer.OrdinalIgnoreCase)];

        if (source is null)
            return copy;

        foreach (KeyValuePair<string, BlueprintSelection> pair in source)
            copy[pair.Key] = pair.Value;

        return copy;
    }

    private void RebuildProfileFields(string currentName)
    {
        (var bpId, Blueprint blueprint) = ActiveFormBlueprint();
        _activeProfileBlueprintId = bpId;
        ProfileBlueprintPickerVisibility = KnownBlueprints.Count > 1 ? UIVisibility.Visible : UIVisibility.Collapsed;
        var hasNameCategory = blueprint.HasNameCategory;
        var configured = blueprint.Categories.Any(static cat => !string.Equals(cat.Key, BlueprintEngine.NameKey, StringComparison.OrdinalIgnoreCase))
            || !string.IsNullOrWhiteSpace(blueprint.Template);
        ProfileConfiguredVisibility = configured ? UIVisibility.Visible : UIVisibility.Collapsed;
        ProfileUnconfiguredVisibility = configured ? UIVisibility.Collapsed : UIVisibility.Visible;
        StartNameRandomVisibility = hasNameCategory && HasRandomNames(blueprint) ? UIVisibility.Visible : UIVisibility.Collapsed;

        List<BlueprintCategory> editableCategories =
        [
            .. blueprint.Categories.Where(static cat =>
                cat.Key.Length > 0
                && !BlueprintEngine.IsReservedKey(cat.Key)
                && !string.Equals(cat.Key, BlueprintEngine.NameKey, StringComparison.OrdinalIgnoreCase))
        ];

        CompiledBlueprint compiled = BlueprintEngine.Compile(blueprint, currentName, _profileSelections);
        List<BlueprintCategory> activeCategories =
        [
            .. editableCategories.Where(cat => compiled.ActiveCategories.Contains(cat.Key))
        ];

        List<(string Id, UIResponsive<UIGridPlacement> Placement, string SectionTitle, BlueprintCategory? Category)> desiredRows = [];
        string? lastVisibleSection = null;
        var sectionIndex = 0;
        var index = 0;

        while (index < activeCategories.Count)
        {
            BlueprintCategory first = activeCategories[index];
            var section = first.Section?.Trim() ?? string.Empty;
            var group = first.Group?.Trim() ?? string.Empty;
            var runEnd = index + 1;

            if (group.Length > 0)
            {
                while (runEnd < activeCategories.Count)
                {
                    BlueprintCategory next = activeCategories[runEnd];
                    var nextSection = next.Section?.Trim() ?? string.Empty;
                    var nextGroup = next.Group?.Trim() ?? string.Empty;

                    if (!string.Equals(section, nextSection, StringComparison.Ordinal)
                        || !string.Equals(group, nextGroup, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    runEnd++;
                }
            }

            if (section.Length > 0 && !string.Equals(section, lastVisibleSection, StringComparison.Ordinal))
            {
                lastVisibleSection = section;
                sectionIndex++;
                desiredRows.Add(($"__section__{sectionIndex}", ProfileFieldItem.Span24, section, null));
            }

            var runCount = runEnd - index;
            UIResponsive<UIGridPlacement> placement = runCount switch
            {
                1 => ProfileFieldItem.Span24,
                2 => ProfileFieldItem.Span12,
                3 => ProfileFieldItem.Span8,
                _ => ProfileFieldItem.Span6
            };

            for (var r = index; r < runEnd; r++)
                desiredRows.Add((activeCategories[r].Key, placement, string.Empty, activeCategories[r]));

            index = runEnd;
        }

        RecursiveCollection<ProfileFieldItem> fields = ActiveProfileFields();
        HashSet<string> keptIds = [with(StringComparer.Ordinal), .. desiredRows.Select(static item => item.Id)];

        for (var i = fields.Count - 1; i >= 0; i--)
        {
            if (!keptIds.Contains(fields[i].Id))
                _ = fields.Remove(fields[i].Id);
        }

        for (var i = 0; i < desiredRows.Count; i++)
        {
            (var rowId, UIResponsive<UIGridPlacement> placement, var sectionHeading, BlueprintCategory? category) = desiredRows[i];
            var isNew = !fields.TryGet(rowId, out ProfileFieldItem? row);
            row ??= new ProfileFieldItem { Id = rowId };
            row.Placement = placement;

            if (category is null)
            {
                row.IsSection = true;
                row.TemplateKind = ProfileFieldItem.SectionVariant;
                row.SectionTitle = sectionHeading;
                row.RandomVisibility = UIVisibility.Collapsed;
                row.ParamsVisibility = UIVisibility.Collapsed;
                row.CustomVisibility = UIVisibility.Collapsed;
                row.Options.Clear();
                row.Params.Clear();
            }
            else
            {
                IReadOnlySet<string> validOptionIds = compiled.ActiveOptions.TryGetValue(category.Key, out IReadOnlySet<string>? set)
                    ? set
                    : System.Collections.Frozen.FrozenSet<string>.Empty;
                BlueprintSelection? selection = LookupProfileSelection(category.Key);
                PopulateProfileFieldRow(row, category, selection, validOptionIds);
            }

            if (isNew)
                fields.Insert(i, row);
            else if (!string.Equals(fields[i].Id, rowId, StringComparison.Ordinal))
                _ = fields.Move(rowId, i);
        }

        _compiledProfileSheet = compiled.Text;
        Blueprint? effectiveBlueprint = bpId is not null || blueprint.IsConfigured ? blueprint : null;
        CharacterProfile previewProfile = new()
        {
            Name = currentName,
            Blueprint = bpId,
            Description = compiled.Text,
            Values = _profileSelections
        };
        ResolvedChatBlueprint resolved = BlueprintEngine.ResolveProfile(effectiveBlueprint, previewProfile, profileId: null, AppName, bpId);
        var rawSheet = resolved.Macros.TryGetValue(BlueprintEngine.BlueprintMacro, out var sheet) ? sheet : compiled.Text;
        var rawExamples = resolved.Character?.ExampleMessages?.Trim('\r', '\n') ?? string.Empty;
        ProfilePreview = Macros.RenderText(CombineProfilePreview(rawSheet, rawExamples), resolved.CharacterName, ResolveProfileFormUserName(), resolved.Macros);
        var estimated = ApproximateTokenCounter.Estimate(ProfilePreview);
        StartTokens = UIPhrase.Of("chatai.card.tokens", ("tokens", estimated));
    }

    private static string CombineProfilePreview(string sheet, string examples)
    {
        if (sheet.Length == 0)
            return examples;

        if (examples.Length == 0)
            return sheet;

        return examples.StartsWith("## ", StringComparison.Ordinal)
            ? $"{sheet}\n\n{examples}"
            : $"{sheet}\n\n## Examples\n\n{examples}";
    }

    private string ResolveProfileFormUserName()
    {
        var selectedPersonaId = _profileFormMode == ProfileFormMode.CreateProfile ? StartPersonaId : CardPersonaId;
        var primaryPersonaId = selectedPersonaId != InheritedPersona && !string.IsNullOrWhiteSpace(selectedPersonaId)
            ? selectedPersonaId
            : null;

        return ResolvePersonaUserName(primaryPersonaId);
    }

    private static bool HasRandomNames(Blueprint blueprint)
        => blueprint.Categories.Any(static cat => string.Equals(cat.Key, BlueprintEngine.NameKey, StringComparison.OrdinalIgnoreCase) && cat.Random.Count > 0);

    private RecursiveCollection<ProfileFieldItem> ActiveProfileFields()
        => _profileFormMode == ProfileFormMode.CreateProfile ? StartProfileFields : CardProfileFields;

    private BlueprintSelection? LookupProfileSelection(string key)
    {
        if (_profileSelections.TryGetValue(key, out BlueprintSelection? direct))
            return direct;

        foreach (KeyValuePair<string, BlueprintSelection> pair in _profileSelections)
        {
            if (BlueprintEngine.KeysMatch(pair.Key, key))
                return pair.Value;
        }

        return null;
    }

    private static void PopulateProfileFieldRow(ProfileFieldItem row, BlueprintCategory category, BlueprintSelection? selection, IReadOnlySet<string> validOptionIds)
    {
        var hasExtras = category.Kind != BlueprintCategoryKind.Value
            && (category.Custom || category.Options.Any(static opt => opt.HasValueInput));
        row.IsSection = false;
        row.Kind = category.Kind;
        row.TemplateKind = category.Kind switch
        {
            BlueprintCategoryKind.Value => ProfileFieldItem.ValueVariant,
            BlueprintCategoryKind.Multi => hasExtras ? ProfileFieldItem.MultiExtraVariant : ProfileFieldItem.MultiVariant,
            _ => hasExtras ? ProfileFieldItem.SingleExtraVariant : ProfileFieldItem.SingleVariant
        };
        row.SectionTitle = string.Empty;
        row.Title = string.IsNullOrWhiteSpace(category.Title) ? category.Key : category.Title;
        row.Placeholder = category.Placeholder ?? category.Default ?? string.Empty;
        row.RandomVisibility = category.Kind == BlueprintCategoryKind.Value && category.Random.Count > 0 ? UIVisibility.Visible : UIVisibility.Collapsed;
        row.CustomVisibility = category.Kind != BlueprintCategoryKind.Value && category.Custom ? UIVisibility.Visible : UIVisibility.Collapsed;
        row.CustomNote = selection?.Custom ?? string.Empty;

        if (category.Kind == BlueprintCategoryKind.Value)
        {
            row.TextValue = selection is not null ? selection.Value ?? string.Empty : category.Default ?? string.Empty;
            row.Options.Clear();
            row.Params.Clear();
            row.ParamsVisibility = UIVisibility.Collapsed;
            return;
        }

        List<BlueprintOption> activeOptions =
        [
            .. category.Options.Where(opt => opt.Id.Length > 0 && validOptionIds.Contains(opt.Id))
        ];
        SyncOptionItems(row.Options, category, activeOptions);

        List<BlueprintOption> chosenForParams = [];

        if (category.Kind == BlueprintCategoryKind.Variant)
        {
            var chosenId = selection?.Value ?? string.Empty;
            BlueprintOption? matched = activeOptions.FirstOrDefault(opt => string.Equals(opt.Id, chosenId, StringComparison.OrdinalIgnoreCase))
                ?? activeOptions.FirstOrDefault(opt => BlueprintEngine.OptionIdsMatch(opt.Id, chosenId));

            if (matched is null && category.Required && activeOptions.Count > 0)
                matched = activeOptions[0];

            row.SelectedOption = matched?.Id ?? OptionalNoneOption;

            if (matched is { HasValueInput: true })
                chosenForParams.Add(matched);
        }
        else
        {
            IReadOnlyList<string> selectedList = selection?.Selected ?? [];
            string[] filtered =
            [
                .. activeOptions
                    .Where(opt => selectedList.Any(sel => BlueprintEngine.OptionIdsMatch(sel, opt.Id)))
                    .Select(static opt => opt.Id)
            ];
            row.SelectedOptions = filtered;

            for (var i = 0; i < activeOptions.Count; i++)
            {
                if (activeOptions[i].HasValueInput && filtered.Contains(activeOptions[i].Id, StringComparer.OrdinalIgnoreCase))
                    chosenForParams.Add(activeOptions[i]);
            }
        }

        SyncParamItems(row.Params, chosenForParams, selection);
        row.ParamsVisibility = row.Params.Count > 0 ? UIVisibility.Visible : UIVisibility.Collapsed;
    }

    private static void SyncOptionItems(RecursiveCollection<OptionItem> target, BlueprintCategory category, List<BlueprintOption> options)
    {
        List<(string Id, string Title, bool IsContent)> desired = [with(options.Count + 1)];

        if (category.Kind == BlueprintCategoryKind.Variant && !category.Required)
            desired.Add((OptionalNoneOption, "—", true));

        for (var i = 0; i < options.Count; i++)
        {
            BlueprintOption opt = options[i];
            desired.Add((opt.Id, string.IsNullOrWhiteSpace(opt.Label) ? opt.Id : opt.Label, true));
        }

        HashSet<string> kept = [with(StringComparer.Ordinal), .. desired.Select(static item => item.Id)];

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!kept.Contains(target[i].Id))
                _ = target.Remove(target[i].Id);
        }

        for (var i = 0; i < desired.Count; i++)
        {
            (var id, var title, var isContent) = desired[i];

            if (target.TryGet(id, out OptionItem? existing))
            {
                existing.Title = title;

                if (!string.Equals(target[i].Id, id, StringComparison.Ordinal))
                    _ = target.Move(id, i);
            }
            else
            {
                target.Insert(i, new OptionItem { Id = id, Title = title, IsContent = isContent });
            }
        }
    }

    private static void SyncParamItems(RecursiveCollection<ProfileParamItem> target, List<BlueprintOption> options, BlueprintSelection? selection)
    {
        HashSet<string> kept = [with(StringComparer.Ordinal), .. options.Select(static opt => opt.Id)];

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!kept.Contains(target[i].Id))
                _ = target.Remove(target[i].Id);
        }

        for (var i = 0; i < options.Count; i++)
        {
            BlueprintOption option = options[i];
            var savedValue = LookupOptionInput(selection, option.Id) ?? option.Default ?? string.Empty;
            var title = string.IsNullOrWhiteSpace(option.Label) ? option.Id : option.Label;

            if (target.TryGet(option.Id, out ProfileParamItem? existing))
            {
                existing.Title = title;
                existing.Placeholder = option.Default ?? string.Empty;
                existing.Value = savedValue;

                if (!string.Equals(target[i].Id, option.Id, StringComparison.Ordinal))
                    _ = target.Move(option.Id, i);
            }
            else
            {
                target.Insert(i, new ProfileParamItem
                {
                    Id = option.Id,
                    Title = title,
                    Placeholder = option.Default ?? string.Empty,
                    Value = savedValue
                });
            }
        }
    }

    private static string? LookupOptionInput(BlueprintSelection? selection, string optionId)
    {
        if (selection?.Inputs is null)
            return null;

        if (selection.Inputs.TryGetValue(optionId, out var direct))
            return direct;

        foreach (KeyValuePair<string, string> pair in selection.Inputs)
        {
            if (BlueprintEngine.OptionIdsMatch(pair.Key, optionId))
                return pair.Value;
        }

        return null;
    }

    private void CaptureSelectionsFromRows()
    {
        foreach (ProfileFieldItem row in ActiveProfileFields())
        {
            if (row.IsSection)
                continue;

            BlueprintSelection? previous = LookupProfileSelection(row.Id);
            Dictionary<string, string>? mergedInputs = previous?.Inputs is not null
                ? new Dictionary<string, string>(previous.Inputs, StringComparer.OrdinalIgnoreCase)
                : null;

            foreach (ProfileParamItem param in row.Params)
            {
                mergedInputs ??= [with(StringComparer.OrdinalIgnoreCase)];
                mergedInputs[param.Id] = param.Value.Trim();
            }

            var custom = row.CustomVisibility == UIVisibility.Visible && !string.IsNullOrWhiteSpace(row.CustomNote)
                ? row.CustomNote.Trim()
                : null;

            if (row.Kind == BlueprintCategoryKind.Value)
            {
                _profileSelections[row.Id] = new BlueprintSelection { Value = row.TextValue.Trim() };
            }
            else if (row.Kind == BlueprintCategoryKind.Variant)
            {
                var value = string.IsNullOrWhiteSpace(row.SelectedOption) || row.SelectedOption == OptionalNoneOption ? null : row.SelectedOption;

                if (!string.IsNullOrWhiteSpace(previous?.Value)
                    && row.Options.Count > 0
                    && !row.Options.Any(opt => string.Equals(opt.Id, previous.Value, StringComparison.OrdinalIgnoreCase))
                    && string.Equals(value, row.Options[0].Id, StringComparison.OrdinalIgnoreCase))
                {
                    value = previous.Value;
                }

                _profileSelections[row.Id] = new BlueprintSelection { Value = value, Inputs = mergedInputs, Custom = custom };
            }
            else
            {
                IReadOnlyList<string>? selected = row.SelectedOptions.Count > 0 ? [.. row.SelectedOptions] : null;
                _profileSelections[row.Id] = new BlueprintSelection { Selected = selected, Inputs = mergedInputs, Custom = custom };
            }
        }
    }

    private string CurrentProfileFormName()
        => _profileFormMode == ProfileFormMode.CreateProfile ? StartProfileName : CardName;

    [UICommand]
    public async Task UpdateProfileFieldAsync(CancellationToken cancellationToken)
    {
        if (_profileFormMode == ProfileFormMode.CardEditor)
        {
            await SaveCardAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        CaptureSelectionsFromRows();
        RebuildProfileFields(StartProfileName);
    }

    [UICommand]
    public async Task ChangeProfileBlueprintAsync(CancellationToken cancellationToken)
    {
        if (_profileFormMode != ProfileFormMode.CardEditor)
            return;

        _activeProfileBlueprintId = CardBlueprintId == NoBlueprint || string.IsNullOrWhiteSpace(CardBlueprintId) ? null : CardBlueprintId;
        await SaveCardAsync(cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task RandomizeProfileFormAsync(CancellationToken cancellationToken)
    {
        (_, Blueprint blueprint) = ActiveFormBlueprint();
        var keepName = (_profileFormMode == ProfileFormMode.CardEditor && !string.IsNullOrWhiteSpace(CardName)) || !blueprint.HasNameCategory
            ? CurrentProfileFormName()
            : null;
        (var randomName, Dictionary<string, BlueprintSelection> values) = BlueprintEngine.Randomize(blueprint, RandomNumberGenerator.GetInt32, keepName);
        _profileSelections = values;

        if (_profileFormMode == ProfileFormMode.CreateProfile)
        {
            if (blueprint.HasNameCategory && !string.IsNullOrWhiteSpace(randomName))
                StartProfileName = randomName;

            RebuildProfileFields(StartProfileName);
            return;
        }

        if (string.IsNullOrWhiteSpace(CardName) && !string.IsNullOrWhiteSpace(randomName))
            CardName = randomName;

        RebuildProfileFields(CardName);
        await SaveCardAsync(cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public void RandomizeStartName()
    {
        (_, Blueprint blueprint) = ActiveFormBlueprint();
        BlueprintCategory? nameCat = blueprint.Categories.FirstOrDefault(static cat => string.Equals(cat.Key, BlueprintEngine.NameKey, StringComparison.OrdinalIgnoreCase));

        if (nameCat is not { Random.Count: > 0 })
            return;

        StartProfileName = nameCat.Random[RandomNumberGenerator.GetInt32(nameCat.Random.Count)].Trim();
        RebuildProfileFields(CurrentProfileFormName());
    }

    [UICommand]
    public async Task RandomizeProfileFieldAsync(string fieldKey, CancellationToken cancellationToken)
    {
        (_, Blueprint blueprint) = ActiveFormBlueprint();
        BlueprintCategory? category = blueprint.Categories.FirstOrDefault(cat => string.Equals(cat.Key, fieldKey, StringComparison.OrdinalIgnoreCase));

        if (category is not { Kind: BlueprintCategoryKind.Value, Random.Count: > 0 })
            return;

        CaptureSelectionsFromRows();
        var picked = category.Random[RandomNumberGenerator.GetInt32(category.Random.Count)].Trim();
        _profileSelections[category.Key] = new BlueprintSelection { Value = picked };

        if (_profileFormMode == ProfileFormMode.CardEditor)
        {
            if (CardProfileFields.TryGet(category.Key, out ProfileFieldItem? editedRow))
                editedRow.TextValue = picked;

            await SaveCardAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        RebuildProfileFields(StartProfileName);
    }

    protected UICommandResult OpenCreateProfileDialog(string? preferredBlueprintId = null)
    {
        StartBlueprintOptions.Clear();

        foreach (StoredDocument<Blueprint> stored in KnownBlueprints.OrderBy(static stored => stored.Document.Name, StringComparer.CurrentCultureIgnoreCase))
            StartBlueprintOptions.Add(new OptionItem { Id = stored.Id, Title = stored.Document.Name, IsContent = true });

        StartPersonaOptions.Clear();
        StartPersonaOptions.Add(new OptionItem { Id = InheritedPersona, Title = "chatai.character.persona.default" });

        foreach (StoredDocument<Persona> stored in KnownPersonas.OrderBy(static stored => stored.Document.Name, StringComparer.CurrentCultureIgnoreCase))
            StartPersonaOptions.Add(new OptionItem { Id = stored.Id, Title = stored.Document.Name, IsContent = true });

        StartPersonaId = InheritedPersona;

        StartWorldOptions.Clear();
        StartWorldOptions.Add(new OptionItem { Id = NoWorld, Title = "chatai.card.world.none" });

        foreach (StoredDocument<World> stored in KnownWorlds.OrderBy(static stored => stored.Document.Name, StringComparer.CurrentCultureIgnoreCase))
            StartWorldOptions.Add(new OptionItem { Id = stored.Id, Title = stored.Document.Name, IsContent = true });

        StartWorldId = NoWorld;
        _startAvatarData = null;
        StartAvatar.Show(null);
        PrepareNewProfileTags();

        (var bpId, Blueprint blueprint) = FindKnownBlueprint(preferredBlueprintId ?? ActiveBlueprintId);
        _activeProfileBlueprintId = bpId;
        StartBlueprintId = bpId ?? NoBlueprint;
        _profileFormMode = ProfileFormMode.CreateProfile;

        (var randomName, Dictionary<string, BlueprintSelection> initialValues) = blueprint.IsConfigured
            ? BlueprintEngine.Randomize(blueprint, RandomNumberGenerator.GetInt32)
            : (string.Empty, BlueprintEngine.CreateDefaultSelections(blueprint));
        StartProfileName = DefaultStartProfileName(blueprint, randomName);
        _profileSelections = initialValues;
        StartProfileFields.Clear();
        RebuildProfileFields(StartProfileName);

        return UICommandResult.Ok([new OpenDialogEffect(BlueprintStartDialogKey)]);
    }

    [UICommand]
    public async Task SelectStartAvatarAsync(CancellationToken cancellationToken)
    {
        if (await TakePictureAsync(StartAvatar, cancellationToken).ConfigureAwait(false) is not var (content, contentType))
            return;

        _startAvatarData = (content, contentType);
        StartAvatar.Show(Pictures.SavePreviewImage(content, contentType));
    }

    private string DefaultStartProfileName(Blueprint blueprint, string randomName)
    {
        if (blueprint.HasNameCategory)
            return !string.IsNullOrWhiteSpace(randomName) ? randomName : Context.Translate("chatai.profile.new-name") ?? "Profile";

        return !string.IsNullOrWhiteSpace(blueprint.Name)
            ? blueprint.Name
            : Context.Translate("chatai.profile.new-name") ?? Blueprint.DefaultName;
    }

    [UICommand]
    public void SelectStartBlueprint()
    {
        _activeProfileBlueprintId = StartBlueprintId == NoBlueprint || string.IsNullOrWhiteSpace(StartBlueprintId) ? null : StartBlueprintId;
        (_, Blueprint blueprint) = ActiveFormBlueprint();
        (var randomName, Dictionary<string, BlueprintSelection> values) = blueprint.IsConfigured
            ? BlueprintEngine.Randomize(blueprint, RandomNumberGenerator.GetInt32)
            : (string.Empty, BlueprintEngine.CreateDefaultSelections(blueprint));
        StartProfileName = DefaultStartProfileName(blueprint, randomName);
        _profileSelections = values;
        StartProfileFields.Clear();
        RebuildProfileFields(StartProfileName);
    }

    [UICommand]
    public void UpdateStartProfileName()
        => RebuildProfileFields(StartProfileName);

    [UICommand]
    public async Task<UICommandResult> ConfirmBlueprintStartAsync(CancellationToken cancellationToken)
    {
        if (IsGenerating)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        CaptureSelectionsFromRows();
        using IDisposable originScope = TrackWriteOrigin();
        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        (var blueprintId, Blueprint? blueprint) = await BlueprintEngine.ResolveBlueprintAsync(Data, _activeProfileBlueprintId, cancellationToken).ConfigureAwait(false);
        var name = StartProfileName.Trim();

        if (name.Length == 0)
        {
            if (blueprint?.HasNameCategory != false)
                return Notify("chatai.profile.name-required", UIColorStyle.Warning);

            name = DefaultStartProfileName(blueprint, string.Empty);
        }

        Dictionary<string, BlueprintSelection> selections = CloneSelections(_profileSelections);
        CompiledBlueprint compiled = BlueprintEngine.Compile(blueprint, name, selections);
        var selectedPersona = StartPersonaId != InheritedPersona && Slug.IsValidId(StartPersonaId) && KnownPersonas.Any(stored => stored.Id == StartPersonaId)
            ? StartPersonaId
            : null;
        var selectedWorld = StartWorldId != NoWorld && Slug.IsValidId(StartWorldId) && KnownWorlds.Any(stored => stored.Id == StartWorldId)
            ? StartWorldId
            : null;
        var profileId = await Data.Profiles.CreateAsync(new CharacterProfile
        {
            Name = name,
            Tags = [.. CardTags.Distinct(StringComparer.OrdinalIgnoreCase)],
            Blueprint = blueprintId,
            Persona = selectedPersona,
            World = selectedWorld,
            Description = compiled.Text,
            Values = selections
        }, cancellationToken).ConfigureAwait(false);

        if (_startAvatarData is (var avatarBytes, var avatarType))
        {
            _startAvatarData = null;
            await CardPictures.WriteAsync(Data.Profiles, profileId, CardPictures.Avatar, avatarBytes, avatarType, cancellationToken).ConfigureAwait(false);
        }

        var chatId = await Chats.StartProfileAsync(profileId, settings.Persona, cancellationToken).ConfigureAwait(false);
        await LoadChatsAsync(cancellationToken).ConfigureAwait(false);
        await OnCardChangedAsync(cancellationToken).ConfigureAwait(false);

        _panelCharacterId = null;
        _panelProfileId = profileId;
        _panelShowingList = false;
        PanelList = ProfilesList;
        ShowTagFilter();
        ShowCards();
        ShowPanelCharacter();

        if (chatId is null)
            return UICommandResult.Ok([new CloseDialogEffect(BlueprintStartDialogKey)]);

        UICommandResult shown = await ShowChatAsync(chatId, cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok([new CloseDialogEffect(BlueprintStartDialogKey), .. shown.Effects]);
    }
}
