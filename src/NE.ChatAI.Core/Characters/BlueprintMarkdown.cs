using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NE.ChatAI.Characters;

/// <summary>Parses and formats <see cref="Blueprint"/> schemas in the structured <c>blueprint.md</c> Markdown format.</summary>
public static class BlueprintMarkdown
{
    private const string BlueprintHeading = "# Blueprint";
    private const string TemplateHeading = "# Template";

    /// <summary>Parses a structured <c>blueprint.md</c> document into a <see cref="Blueprint"/>.</summary>
    public static Blueprint Parse(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);

        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        var lines = normalized.Split('\n');
        var blueprintName = Blueprint.DefaultName;
        List<BlueprintCategory> categories = [];
        var template = string.Empty;
        var index = 0;

        while (index < lines.Length)
        {
            var line = lines[index].Trim();

            if (line.Length == 0)
            {
                index++;
                continue;
            }

            if (TryReadBlueprintHeading(line, out var parsedName))
            {
                blueprintName = parsedName;
                index++;
                continue;
            }

            if (line.Equals(TemplateHeading, StringComparison.OrdinalIgnoreCase))
            {
                index++;
                template = ReadTemplateSection(lines, ref index);
                break;
            }

            if (line.StartsWith("## ", StringComparison.Ordinal) && !line.StartsWith("### ", StringComparison.Ordinal))
            {
                if (ReadCategory(lines, ref index) is BlueprintCategory category)
                    categories.Add(category);

                continue;
            }

            index++;
        }

        return new Blueprint
        {
            Name = blueprintName,
            Categories = categories,
            Template = template
        };
    }

    /// <summary>Tests whether a trimmed line inside an option body is a named sub-block marker (<c>[&lt;key&gt;]</c>).</summary>
    public static bool TryParsePartHeader(ReadOnlySpan<char> trimmedLine, out string rawKey, out string normalizedKey)
    {
        rawKey = string.Empty;
        normalizedKey = string.Empty;

        if (trimmedLine.Length < 3 || trimmedLine[0] != '[' || trimmedLine[^1] != ']')
            return false;

        ReadOnlySpan<char> inner = trimmedLine[1..^1].Trim();

        if (inner.IsEmpty || !IsAsciiLetter(inner[0]))
            return false;

        for (var i = 1; i < inner.Length; i++)
        {
            var ch = inner[i];

            if (!IsAsciiLetter(ch) && ch is not (>= '0' and <= '9') and not '_' and not '-')
                return false;
        }

        rawKey = inner.ToString();
        normalizedKey = BlueprintEngine.NormalizeKey(rawKey);

        return normalizedKey.Length > 0;
    }

    /// <summary>Formats a normalized part key as its canonical Markdown bracket marker (<c>[Key]</c>).</summary>
    public static string FormatPartHeader(string partKey)
    {
        var normalized = BlueprintEngine.NormalizeKey(partKey);

        return normalized.Length == 0
            ? "[]"
            : $"[{char.ToUpperInvariant(normalized[0])}{normalized[1..]}]";
    }

    private static bool IsAsciiLetter(char ch)
        => ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');

    private static bool TryReadBlueprintHeading(ReadOnlySpan<char> trimmed, out string name)
    {
        name = Blueprint.DefaultName;

        if (trimmed.Equals(BlueprintHeading.AsSpan(), StringComparison.OrdinalIgnoreCase))
            return true;

        var pipe = trimmed.IndexOf('|');

        if (pipe < 0 || !trimmed[..pipe].Trim().Equals(BlueprintHeading.AsSpan(), StringComparison.OrdinalIgnoreCase))
            return false;

        var candidate = trimmed[(pipe + 1)..].Trim().ToString();
        name = candidate.Length > 0 ? candidate : Blueprint.DefaultName;

        return true;
    }

    private static string ReadTemplateSection(string[] lines, ref int index)
    {
        while (index < lines.Length && string.IsNullOrWhiteSpace(lines[index]))
            index++;

        if (index >= lines.Length)
            return string.Empty;

        var first = lines[index].Trim();

        if (first.StartsWith("```", StringComparison.Ordinal))
        {
            var fenceLength = 0;

            while (fenceLength < first.Length && first[fenceLength] == '`')
                fenceLength++;

            var closingFence = new string('`', fenceLength);
            index++;
            List<string> fencedLines = [];

            while (index < lines.Length)
            {
                var candidate = lines[index].Trim();

                if (candidate.StartsWith(closingFence, StringComparison.Ordinal) && candidate.AsSpan(fenceLength).Trim().IsEmpty)
                {
                    index++;
                    break;
                }

                fencedLines.Add(lines[index]);
                index++;
            }

            return string.Join('\n', fencedLines).Trim('\r', '\n');
        }

        List<string> rawLines = [];

        while (index < lines.Length)
        {
            rawLines.Add(lines[index]);
            index++;
        }

        return string.Join('\n', rawLines).Trim('\r', '\n');
    }

    private static BlueprintCategory? ReadCategory(string[] lines, ref int index)
    {
        (var rawKey, var rawTitle) = SplitHeader(lines[index].AsSpan(3));
        var key = BlueprintEngine.NormalizeKey(rawKey);
        var title = rawTitle.Length > 0 ? rawTitle : rawKey;
        index++;

        BlueprintCategoryKind kind = BlueprintCategoryKind.Variant;
        var hasExplicitRequired = false;
        var required = false;
        var custom = false;
        string? section = null;
        string? group = null;
        string? when = null;
        string? defaultValue = null;
        string? placeholder = null;
        string? template = null;
        List<string> random = [];
        BlueprintSeparator separator = BlueprintSeparator.Newline;
        var randomMin = 0;
        var randomMax = 2;

        while (index < lines.Length)
        {
            var line = lines[index].Trim();

            if (line.Length == 0)
            {
                index++;
                continue;
            }

            if (line[0] == '#')
                break;

            _ = TryReadCategoryProperty(
                line,
                ref kind,
                ref section,
                ref group,
                ref when,
                ref required,
                ref hasExplicitRequired,
                ref custom,
                ref defaultValue,
                ref placeholder,
                ref template,
                random,
                ref separator,
                ref randomMin,
                ref randomMax);

            index++;
        }

        if (!hasExplicitRequired)
            required = string.Equals(key, BlueprintEngine.NameKey, StringComparison.OrdinalIgnoreCase) || kind == BlueprintCategoryKind.Variant;
        else if (string.Equals(key, BlueprintEngine.NameKey, StringComparison.OrdinalIgnoreCase))
            required = true;

        List<BlueprintOption> options = [];

        while (index < lines.Length)
        {
            var trimmed = lines[index].Trim();

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                if (ReadOption(lines, ref index) is BlueprintOption option)
                    options.Add(option);

                continue;
            }

            if (trimmed.StartsWith("## ", StringComparison.Ordinal) || trimmed.Equals(TemplateHeading, StringComparison.OrdinalIgnoreCase))
                break;

            index++;
        }

        if (key.Length == 0)
            return null;

        return new BlueprintCategory
        {
            Key = key,
            Title = title,
            Kind = kind,
            Section = section,
            Group = group,
            When = when,
            Required = required,
            Custom = kind != BlueprintCategoryKind.Value && custom,
            Default = defaultValue,
            Placeholder = placeholder,
            Template = template,
            Random = random,
            Separator = separator,
            RandomMin = randomMin,
            RandomMax = randomMax,
            Options = kind == BlueprintCategoryKind.Value ? [] : options
        };
    }

    private static (string Key, string Title) SplitHeader(ReadOnlySpan<char> header)
    {
        var pipe = header.IndexOf('|');

        if (pipe < 0)
        {
            var single = header.Trim().ToString();

            return (single, single);
        }

        return (header[..pipe].Trim().ToString(), header[(pipe + 1)..].Trim().ToString());
    }

    private static bool TryReadCategoryProperty(string line, ref BlueprintCategoryKind kind, ref string? section, ref string? group, ref string? when, ref bool required, ref bool hasExplicitRequired, ref bool custom, ref string? defaultValue, ref string? placeholder, ref string? template, List<string> random, ref BlueprintSeparator separator, ref int randomMin, ref int randomMax)
    {
        var colon = line.IndexOf(':', StringComparison.Ordinal);

        if (colon <= 0)
            return false;

        var prop = line[..colon].Trim();
        var value = line[(colon + 1)..].Trim();

        switch (prop.ToLowerInvariant())
        {
            case "type":
            case "kind":
                kind = ParseKind(value);
                return true;

            case "section":
                section = NullIfEmpty(value);
                return true;

            case "group":
                group = NullIfEmpty(value);
                return true;

            case "when":
                when = NullIfEmpty(value);
                return true;

            case "required":
                required = ParseBool(value, fallback: true);
                hasExplicitRequired = true;
                return true;

            case "custom":
                custom = ParseBool(value, fallback: false);
                return true;

            case "default":
                defaultValue = NullIfEmpty(value);
                return true;

            case "placeholder":
                placeholder = NullIfEmpty(value);
                return true;

            case "template":
                template = NullIfEmpty(value);
                return true;

            case "random":
                random.Clear();

                foreach (var piece in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (piece.Length > 0)
                        random.Add(piece);
                }

                return true;

            case "separator":
                separator = ParseSeparator(value);
                return true;

            case "randomcount":
                ParseRange(value, out randomMin, out randomMax);
                return true;

            default:
                return false;
        }
    }

    private static BlueprintCategoryKind ParseKind(string value)
        => value.ToLowerInvariant() switch
        {
            "value" or "text" or "input" => BlueprintCategoryKind.Value,
            "multi" or "tags" => BlueprintCategoryKind.Multi,
            _ => BlueprintCategoryKind.Variant
        };

    private static string? NullIfEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool ParseBool(string value, bool fallback)
        => bool.TryParse(value, out var parsed) ? parsed : fallback;

    private static BlueprintSeparator ParseSeparator(string value)
        => value.ToLowerInvariant() switch
        {
            "blankline" or "paragraph" => BlueprintSeparator.Blankline,
            "comma" => BlueprintSeparator.Comma,
            "space" => BlueprintSeparator.Space,
            _ => BlueprintSeparator.Newline
        };

    private static void ParseRange(string value, out int min, out int max)
    {
        var dots = value.IndexOf("..", StringComparison.Ordinal);

        if (dots >= 0)
        {
            var parsedMin = int.TryParse(value.AsSpan(0, dots).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lo) ? Math.Max(0, lo) : 0;
            var parsedMax = int.TryParse(value.AsSpan(dots + 2).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hi) ? Math.Max(parsedMin, hi) : Math.Max(parsedMin, 2);
            min = parsedMin;
            max = parsedMax;
            return;
        }

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exact))
        {
            min = Math.Max(0, exact);
            max = min;
            return;
        }

        min = 0;
        max = 2;
    }

    private static BlueprintOption? ReadOption(string[] lines, ref int index)
    {
        (var rawId, var rawLabel) = SplitHeader(lines[index].AsSpan(4));
        var id = BlueprintEngine.NormalizeKey(rawId, allowLeadingDigit: true);
        var label = rawLabel.Length > 0 ? rawLabel : rawId;
        index++;

        string? when = null;
        string? defaultValue = null;

        while (index < lines.Length)
        {
            var candidate = lines[index].Trim();

            if (candidate.StartsWith("when:", StringComparison.OrdinalIgnoreCase))
            {
                when = NullIfEmpty(candidate[5..]);
                index++;
                continue;
            }

            if (candidate.StartsWith("default:", StringComparison.OrdinalIgnoreCase))
            {
                defaultValue = NullIfEmpty(candidate[8..]);
                index++;
                continue;
            }

            break;
        }

        List<string> textLines = [];
        List<(string Key, List<string> Lines)> partSections = [];
        HashSet<string> seenParts = [with(StringComparer.OrdinalIgnoreCase)];
        List<string> currentLines = textLines;

        while (index < lines.Length)
        {
            var peek = lines[index].Trim();

            if (peek.StartsWith("### ", StringComparison.Ordinal)
                || peek.StartsWith("## ", StringComparison.Ordinal)
                || peek.Equals(TemplateHeading, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (TryParsePartHeader(peek, out _, out var partKey) && seenParts.Add(partKey))
            {
                List<string> sectionLines = [];
                partSections.Add((partKey, sectionLines));
                currentLines = sectionLines;
                index++;
                continue;
            }

            currentLines.Add(lines[index]);
            index++;
        }

        if (id.Length == 0)
            return null;

        Dictionary<string, string>? parts = null;

        for (var i = 0; i < partSections.Count; i++)
        {
            (var partKey, List<string> sectionLines) = partSections[i];
            var trimmedBody = NullIfEmpty(TrimBlankLines(sectionLines));

            if (trimmedBody is not null)
            {
                parts ??= [];
                parts[partKey] = trimmedBody;
            }
        }

        return new BlueprintOption
        {
            Id = id,
            Label = label,
            Text = TrimBlankLines(textLines),
            Parts = parts,
            When = when,
            Default = defaultValue
        };
    }

    private static string TrimBlankLines(List<string> lines)
    {
        var start = 0;

        while (start < lines.Count && string.IsNullOrWhiteSpace(lines[start]))
            start++;

        var end = lines.Count - 1;

        while (end >= start && string.IsNullOrWhiteSpace(lines[end]))
            end--;

        if (start > end)
            return string.Empty;

        StringBuilder builder = new();

        for (var i = start; i <= end; i++)
        {
            if (i > start)
                _ = builder.Append('\n');

            _ = builder.Append(lines[i].TrimEnd());
        }

        return builder.ToString();
    }

    /// <summary>Formats <paramref name="blueprint"/> into canonical <c>blueprint.md</c> Markdown.</summary>
    public static string Format(Blueprint blueprint)
    {
        ArgumentNullException.ThrowIfNull(blueprint);

        StringBuilder builder = new();
        _ = builder.Append(BlueprintHeading);

        if (!string.IsNullOrWhiteSpace(blueprint.Name) && !string.Equals(blueprint.Name.Trim(), Blueprint.DefaultName, StringComparison.Ordinal))
            _ = builder.Append(" | ").Append(blueprint.Name.Trim());

        _ = builder.Append('\n');

        for (var i = 0; i < blueprint.Categories.Count; i++)
        {
            BlueprintCategory category = blueprint.Categories[i];
            _ = builder.Append("\n## ").Append(category.Key);

            if (!string.IsNullOrWhiteSpace(category.Title) && !string.Equals(category.Title, category.Key, StringComparison.Ordinal))
                _ = builder.Append(" | ").Append(category.Title.Trim());

            _ = builder.Append("\ntype: ").Append(FormatKind(category.Kind)).Append('\n');

            if (!string.IsNullOrWhiteSpace(category.Section))
                _ = builder.Append("section: ").Append(category.Section.Trim()).Append('\n');

            if (!string.IsNullOrWhiteSpace(category.Group))
                _ = builder.Append("group: ").Append(category.Group.Trim()).Append('\n');

            if (!string.IsNullOrWhiteSpace(category.When))
                _ = builder.Append("when: ").Append(category.When.Trim()).Append('\n');

            var defaultRequired = string.Equals(category.Key, BlueprintEngine.NameKey, StringComparison.OrdinalIgnoreCase) || category.Kind == BlueprintCategoryKind.Variant;

            if (category.Required != defaultRequired || string.Equals(category.Key, BlueprintEngine.NameKey, StringComparison.OrdinalIgnoreCase))
                _ = builder.Append("required: ").Append(category.Required ? "true" : "false").Append('\n');

            if (category.Kind == BlueprintCategoryKind.Value)
            {
                if (!string.IsNullOrWhiteSpace(category.Default))
                    _ = builder.Append("default: ").Append(category.Default.Trim()).Append('\n');

                if (!string.IsNullOrWhiteSpace(category.Placeholder))
                    _ = builder.Append("placeholder: ").Append(category.Placeholder.Trim()).Append('\n');

                if (!string.IsNullOrWhiteSpace(category.Template))
                    _ = builder.Append("template: ").Append(category.Template.Trim()).Append('\n');

                if (category.Random.Count > 0)
                    _ = builder.Append("random: ").Append(string.Join(", ", category.Random)).Append('\n');

                continue;
            }

            if (category.Kind == BlueprintCategoryKind.Multi)
            {
                _ = builder.Append("separator: ").Append(FormatSeparator(category.Separator)).Append('\n');

                if (category.RandomMin != 0 || category.RandomMax != 2)
                {
                    _ = builder
                        .Append("randomCount: ")
                        .Append(category.RandomMin.ToString(CultureInfo.InvariantCulture))
                        .Append("..")
                        .Append(category.RandomMax.ToString(CultureInfo.InvariantCulture))
                        .Append('\n');
                }
            }

            if (category.Custom)
                _ = builder.Append("custom: true\n");

            for (var j = 0; j < category.Options.Count; j++)
            {
                BlueprintOption option = category.Options[j];
                _ = builder.Append("\n### ").Append(option.Id);

                if (!string.IsNullOrWhiteSpace(option.Label) && !string.Equals(option.Label, option.Id, StringComparison.Ordinal))
                    _ = builder.Append(" | ").Append(option.Label.Trim());

                _ = builder.Append('\n');

                if (!string.IsNullOrWhiteSpace(option.When))
                    _ = builder.Append("when: ").Append(option.When.Trim()).Append('\n');

                if (!string.IsNullOrWhiteSpace(option.Default))
                    _ = builder.Append("default: ").Append(option.Default.Trim()).Append('\n');

                if (!string.IsNullOrWhiteSpace(option.Text))
                    _ = builder.Append(option.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n')).Append('\n');

                foreach (KeyValuePair<string, string> part in option.EffectiveParts)
                {
                    if (string.IsNullOrWhiteSpace(part.Value))
                        continue;

                    _ = builder
                        .Append(FormatPartHeader(part.Key))
                        .Append('\n')
                        .Append(part.Value.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n'))
                        .Append('\n');
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(blueprint.Template))
        {
            var normalizedTemplate = blueprint.Template.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n');
            var fence = normalizedTemplate.Contains("```", StringComparison.Ordinal) ? "````" : "```";
            _ = builder
                .Append("\n# Template\n\n")
                .Append(fence)
                .Append("markdown\n")
                .Append(normalizedTemplate)
                .Append('\n')
                .Append(fence)
                .Append('\n');
        }

        return builder.ToString();
    }

    private static string FormatKind(BlueprintCategoryKind kind)
        => kind switch
        {
            BlueprintCategoryKind.Value => "value",
            BlueprintCategoryKind.Multi => "multi",
            _ => "single"
        };

    private static string FormatSeparator(BlueprintSeparator separator)
        => separator switch
        {
            BlueprintSeparator.Blankline => "blankline",
            BlueprintSeparator.Comma => "comma",
            BlueprintSeparator.Space => "space",
            _ => "newline"
        };

    /// <summary>Validates raw <c>blueprint.md</c> syntax (unrecognized <c>type:</c>, duplicate <c>[&lt;part&gt;]</c> markers) together with <see cref="BlueprintEngine.Validate"/>.</summary>
    public static IReadOnlyList<string> Validate(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);

        List<string> diagnostics = [];
        ValidateRawLines(markdown, diagnostics);

        Blueprint parsed = Parse(markdown);
        IReadOnlyList<string> structural = BlueprintEngine.Validate(parsed);

        for (var i = 0; i < structural.Count; i++)
        {
            if (!diagnostics.Contains(structural[i]))
                diagnostics.Add(structural[i]);
        }

        return diagnostics;
    }

    private static void ValidateRawLines(string markdown, List<string> diagnostics)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string? currentCategory = null;
        string? currentOption = null;
        var inCategoryHeader = false;
        Dictionary<string, int> partMarkerCounts = [with(StringComparer.OrdinalIgnoreCase)];

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();

            if (trimmed.Equals(TemplateHeading, StringComparison.OrdinalIgnoreCase))
                break;

            if (trimmed.StartsWith("## ", StringComparison.Ordinal) && !trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                (var rawKey, _) = SplitHeader(lines[i].Trim().AsSpan(3));
                currentCategory = BlueprintEngine.NormalizeKey(rawKey);

                if (currentCategory.Length == 0)
                    currentCategory = rawKey;

                currentOption = null;
                inCategoryHeader = true;
                partMarkerCounts.Clear();
                continue;
            }

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                (var rawId, _) = SplitHeader(lines[i].Trim().AsSpan(4));
                currentOption = BlueprintEngine.NormalizeKey(rawId, allowLeadingDigit: true);

                if (currentOption.Length == 0)
                    currentOption = rawId;

                inCategoryHeader = false;
                partMarkerCounts.Clear();
                continue;
            }

            if (inCategoryHeader && currentCategory is not null)
            {
                var colon = trimmed.IndexOf(':', StringComparison.Ordinal);

                if (colon > 0)
                {
                    var prop = trimmed[..colon].Trim();
                    var value = trimmed[(colon + 1)..].Trim();

                    if ((prop.Equals("type", StringComparison.OrdinalIgnoreCase) || prop.Equals("kind", StringComparison.OrdinalIgnoreCase))
                        && !IsRecognizedKind(value))
                    {
                        diagnostics.Add($"Category '{currentCategory}' has unrecognized type '{value}' (expected 'value', 'single', 'variant', or 'multi').");
                    }
                }

                continue;
            }

            if (currentOption is not null && TryParsePartHeader(trimmed, out var rawPart, out var partKey))
            {
                var nextCount = partMarkerCounts.TryGetValue(partKey, out var count) ? count + 1 : 1;
                partMarkerCounts[partKey] = nextCount;

                if (nextCount == 2)
                    diagnostics.Add($"Option '{currentCategory}.{currentOption}' contains multiple '[{rawPart}]' section markers.");
            }
        }
    }

    private static bool IsRecognizedKind(string value)
        => value.Equals("value", StringComparison.OrdinalIgnoreCase)
            || value.Equals("single", StringComparison.OrdinalIgnoreCase)
            || value.Equals("variant", StringComparison.OrdinalIgnoreCase)
            || value.Equals("multi", StringComparison.OrdinalIgnoreCase);
}
