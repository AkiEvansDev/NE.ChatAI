using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;

namespace NE.ChatAI.Controllers;

internal sealed partial class BlueprintController
{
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
        var optionId = $"option-{index.ToString(CultureInfo.InvariantCulture)}";

        while (category.Options.Any(opt => string.Equals(opt.OptionId, optionId, StringComparison.OrdinalIgnoreCase)))
        {
            index++;
            optionId = $"option-{index.ToString(CultureInfo.InvariantCulture)}";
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
        var fallback = "section-1";

        while (current.Contains(fallback))
        {
            index++;
            fallback = $"section-{index.ToString(CultureInfo.InvariantCulture)}";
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
}
