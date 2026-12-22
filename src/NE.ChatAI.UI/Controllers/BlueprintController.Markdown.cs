using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

internal sealed partial class BlueprintController
{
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
