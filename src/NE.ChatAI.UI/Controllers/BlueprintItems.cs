using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NE.ChatAI.Characters;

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
