using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Settings;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Characters;

/// <summary>A tag known to the application: its name, its colour (none when drawn plain), and how many cards carry it.</summary>
public sealed record KnownTag(string Name, string? Color, int Count = 0);

/// <summary>Lists, adds, recolours, renames and deletes card tags across every card kind, matching names case-insensitively.</summary>
public static class TagCatalog
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    /// <summary>Orders distinct <paramref name="tags"/> by persisted catalog order first, then alphabetically.</summary>
    public static IReadOnlyList<string> Order(IEnumerable<string> tags, IReadOnlyList<TagStyle> styles)
    {
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(styles);

        Dictionary<string, string> present = [with(Names)];

        foreach (var tag in tags)
            _ = present.TryAdd(tag, tag);

        if (present.Count <= 1)
            return [.. present.Values];

        List<string> ordered = [with(present.Count)];
        HashSet<string> placed = [with(Names)];

        for (var i = 0; i < styles.Count; i++)
        {
            if (present.TryGetValue(styles[i].Name, out var carried) && placed.Add(carried))
                ordered.Add(carried);
        }

        if (ordered.Count < present.Count)
        {
            List<string> rest = [];

            foreach (var tag in present.Values)
            {
                if (placed.Add(tag))
                    rest.Add(tag);
            }

            rest.Sort(StringComparer.CurrentCultureIgnoreCase);
            ordered.AddRange(rest);
        }

        return ordered;
    }

    /// <summary>Merges <paramref name="incoming"/> tag styles into <paramref name="current"/> case-insensitively while preserving order.</summary>
    public static IReadOnlyList<TagStyle> MergeStyles(IReadOnlyList<TagStyle> current, IReadOnlyList<TagStyle> incoming, bool preferIncomingColor = false)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(incoming);

        List<string> order = [with(current.Count + incoming.Count)];
        Dictionary<string, TagStyle> merged = [with(Names)];

        for (var i = 0; i < current.Count; i++)
        {
            TagStyle tag = current[i];

            if (string.IsNullOrWhiteSpace(tag.Name))
                continue;

            if (merged.TryGetValue(tag.Name, out TagStyle? existing))
            {
                if (existing.Color is null && tag.Color is not null)
                    merged[tag.Name] = new TagStyle(existing.Name, tag.Color);
            }
            else
            {
                merged[tag.Name] = tag;
                order.Add(tag.Name);
            }
        }

        for (var i = 0; i < incoming.Count; i++)
        {
            TagStyle tag = incoming[i];

            if (string.IsNullOrWhiteSpace(tag.Name))
                continue;

            if (merged.TryGetValue(tag.Name, out TagStyle? existing))
            {
                var color = preferIncomingColor ? tag.Color ?? existing.Color : existing.Color ?? tag.Color;
                merged[tag.Name] = new TagStyle(existing.Name, color);
            }
            else
            {
                merged[tag.Name] = tag;
                order.Add(tag.Name);
            }
        }

        List<TagStyle> result = [with(order.Count)];

        for (var i = 0; i < order.Count; i++)
            result.Add(merged[order[i]]);

        return result;
    }

    /// <summary>Every tag known across all cards, in persisted catalog order followed by unstyled carried tags alphabetically.</summary>
    public static async Task<IReadOnlyList<KnownTag>> ListAsync(DataFolder data, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string> carried = await CarriedAsync(data, cancellationToken).ConfigureAwait(false);

        return Compose(settings.Tags, carried);
    }

    /// <summary>Combines persisted <paramref name="styles"/> (in order) with <paramref name="carried"/> card tags (alphabetically after styled entries).</summary>
    public static IReadOnlyList<KnownTag> Compose(IReadOnlyList<TagStyle> styles, IEnumerable<string> carried)
    {
        ArgumentNullException.ThrowIfNull(styles);
        ArgumentNullException.ThrowIfNull(carried);

        List<string> styledOrder = [with(styles.Count)];
        Dictionary<string, KnownTag> known = [with(Names)];

        foreach (TagStyle style in styles)
        {
            if (known.TryAdd(style.Name, new KnownTag(style.Name, style.Color)))
                styledOrder.Add(style.Name);
        }

        List<string> unstyled = [];

        foreach (var tag in carried)
        {
            if (known.TryGetValue(tag, out KnownTag? existing))
            {
                known[tag] = existing with { Count = existing.Count + 1 };
            }
            else
            {
                known[tag] = new KnownTag(tag, null, 1);
                unstyled.Add(tag);
            }
        }

        unstyled.Sort(StringComparer.CurrentCultureIgnoreCase);
        List<KnownTag> result = [with(styledOrder.Count + unstyled.Count)];

        for (var i = 0; i < styledOrder.Count; i++)
            result.Add(known[styledOrder[i]]);

        for (var i = 0; i < unstyled.Count; i++)
            result.Add(known[unstyled[i]]);

        return result;
    }

    private static async Task<IReadOnlyList<string>> CarriedAsync(DataFolder data, CancellationToken cancellationToken)
        =>
        [
            .. await TagsOfAsync(data.Characters, cancellationToken).ConfigureAwait(false),
            .. await TagsOfAsync(data.Profiles, cancellationToken).ConfigureAwait(false),
            .. await TagsOfAsync(data.Personas, cancellationToken).ConfigureAwait(false),
            .. await TagsOfAsync(data.Worlds, cancellationToken).ConfigureAwait(false)
        ];

    private static async Task<IReadOnlyList<string>> TagsOfAsync<T>(DocumentStore<T> store, CancellationToken cancellationToken) where T : Card
    {
        DocumentListing<T> cards = await store.ListAsync(cancellationToken).ConfigureAwait(false);

        return [.. cards.Items.SelectMany(static stored => stored.Document.Tags.Distinct(Names))];
    }

    /// <summary>Makes a tag no card carries yet; one already known is left as it is.</summary>
    public static async Task<bool> AddAsync(DataFolder data, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        name = name.Trim();

        if (name.Length == 0 || (await ListAsync(data, cancellationToken).ConfigureAwait(false)).Any(tag => Names.Equals(tag.Name, name)))
            return false;

        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        await data.WriteSettingsAsync(settings with { Tags = [.. settings.Tags, new TagStyle(name, null)] }, cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <summary>Keeps <paramref name="color"/> as the tag's colour while preserving its catalog order; none, and it is drawn plain.</summary>
    public static async Task SetColorAsync(DataFolder data, string name, string? color, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        name = name.Trim();

        if (name.Length == 0)
            return;

        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<TagStyle> styles = settings.Tags;
        List<TagStyle> updated = [with(styles.Count + 1)];
        var replaced = false;

        for (var i = 0; i < styles.Count; i++)
        {
            if (Names.Equals(styles[i].Name, name))
            {
                if (!replaced)
                {
                    updated.Add(new TagStyle(styles[i].Name, color));
                    replaced = true;
                }
            }
            else
            {
                updated.Add(styles[i]);
            }
        }

        if (!replaced)
            updated.Add(new TagStyle(name, color));

        await data.WriteSettingsAsync(settings with { Tags = updated }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Renames <paramref name="from"/> to <paramref name="to"/> across all cards and styles, preserving order or merging when <paramref name="to"/> already exists.</summary>
    public static async Task<bool> RenameAsync(DataFolder data, string from, string to, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        from = from.Trim();
        to = to.Trim();

        if (from.Length == 0 || to.Length == 0 || string.Equals(from, to, StringComparison.Ordinal))
            return false;

        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<TagStyle> styles = settings.Tags;
        TagStyle? source = styles.FirstOrDefault(style => Names.Equals(style.Name, from));

        if (source is null && !(await CarriedAsync(data, cancellationToken).ConfigureAwait(false)).Contains(from, Names))
            return false;

        TagStyle? target = styles.FirstOrDefault(style => Names.Equals(style.Name, to) && !Names.Equals(style.Name, from));
        TagStyle renamed = new(to, target?.Color ?? source?.Color);
        List<TagStyle> updated = [with(styles.Count + 1)];
        var placed = false;

        for (var i = 0; i < styles.Count; i++)
        {
            TagStyle style = styles[i];

            if (target is not null)
            {
                if (Names.Equals(style.Name, from))
                    continue;

                if (Names.Equals(style.Name, to))
                {
                    if (!placed)
                    {
                        updated.Add(renamed);
                        placed = true;
                    }

                    continue;
                }
            }
            else if (Names.Equals(style.Name, from))
            {
                if (!placed)
                {
                    updated.Add(renamed);
                    placed = true;
                }

                continue;
            }

            updated.Add(style);
        }

        if (!placed)
            updated.Add(renamed);

        await data.WriteSettingsAsync(settings with { Tags = updated }, cancellationToken).ConfigureAwait(false);
        await RetagAllAsync(data, from, to, cancellationToken).ConfigureAwait(false);

        return true;
    }

    private static async Task RetagAllAsync(DataFolder data, string from, string? to, CancellationToken cancellationToken)
    {
        await RetagAsync(data.Characters, from, to, cancellationToken).ConfigureAwait(false);
        await RetagAsync(data.Profiles, from, to, cancellationToken).ConfigureAwait(false);
        await RetagAsync(data.Personas, from, to, cancellationToken).ConfigureAwait(false);
        await RetagAsync(data.Worlds, from, to, cancellationToken).ConfigureAwait(false);
    }

    private static async Task RetagAsync<T>(DocumentStore<T> store, string from, string? to, CancellationToken cancellationToken) where T : Card
    {
        DocumentListing<T> cards = await store.ListAsync(cancellationToken).ConfigureAwait(false);

        foreach (StoredDocument<T> stored in cards.Items)
        {
            if (!stored.Document.Tags.Contains(from, Names))
                continue;

            IEnumerable<string> tags = stored.Document.Tags
                .Select(tag => Names.Equals(tag, from) || (to is not null && Names.Equals(tag, to)) ? to : tag)
                .OfType<string>()
                .Distinct(Names);

            await store.WriteAsync(stored.Id, stored.Document with { Tags = [.. tags] }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Moves <paramref name="name"/> to <paramref name="targetIndex"/> in catalog order.</summary>
    public static async Task<bool> MoveAsync(DataFolder data, string name, int targetIndex, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        name = name.Trim();

        if (name.Length == 0)
            return false;

        IReadOnlyList<KnownTag> current = await ListAsync(data, cancellationToken).ConfigureAwait(false);
        var fromIndex = -1;

        for (var i = 0; i < current.Count; i++)
        {
            if (Names.Equals(current[i].Name, name))
            {
                fromIndex = i;
                break;
            }
        }

        if (fromIndex < 0)
            return false;

        var bounded = Math.Clamp(targetIndex, 0, current.Count - 1);

        if (fromIndex == bounded)
            return false;

        List<TagStyle> reordered = [.. current.Select(static tag => new TagStyle(tag.Name, tag.Color))];
        TagStyle moved = reordered[fromIndex];
        reordered.RemoveAt(fromIndex);
        reordered.Insert(bounded, moved);

        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        await data.WriteSettingsAsync(settings with { Tags = reordered }, cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <summary>Takes a tag off every card that carries it and forgets its colour.</summary>
    public static async Task DeleteAsync(DataFolder data, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        name = name.Trim();

        if (name.Length == 0)
            return;

        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        await data.WriteSettingsAsync(settings with { Tags = [.. settings.Tags.Where(style => !Names.Equals(style.Name, name))] }, cancellationToken).ConfigureAwait(false);
        await RetagAllAsync(data, name, null, cancellationToken).ConfigureAwait(false);
    }
}
