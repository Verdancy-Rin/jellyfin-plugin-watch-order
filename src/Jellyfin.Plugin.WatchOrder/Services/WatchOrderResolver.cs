using Jellyfin.Data.Enums;
using Jellyfin.Plugin.WatchOrder.Models;
using Jellyfin.Plugin.WatchOrder.Parsing;
using System.Diagnostics;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WatchOrder.Services;

/// <summary>
/// Matches the steps of an order to items in the Jellyfin library.
/// Matching order: provider ids first, then (if enabled) title + year.
/// </summary>
public class WatchOrderResolver
{
    private readonly ILibraryLookup _library;
    private readonly ILogger? _logger;

    public WatchOrderResolver(ILibraryLookup library)
    {
        _library = library;
    }

    /// <summary>Initializes a new instance of the <see cref="WatchOrderResolver"/> class, with logging.</summary>
    /// <param name="library">The library lookups.</param>
    /// <param name="logger">The logger.</param>
    public WatchOrderResolver(ILibraryLookup library, ILogger<WatchOrderResolver> logger)
    {
        _library = library;
        _logger = logger;
    }

    /// <summary>
    /// Resolves a definition against the library.
    /// </summary>
    /// <param name="definition">A valid definition.</param>
    /// <returns>The resolved order.</returns>
    public ResolvedWatchOrder Resolve(WatchOrderDefinition definition)
        => Resolve(definition, Plugin.Instance?.Configuration.AllowTitleMatching ?? true);

    /// <summary>
    /// Resolves a definition against the library.
    /// </summary>
    /// <param name="definition">A valid definition.</param>
    /// <param name="allowTitle">Whether entries may fall back to matching on title and year.</param>
    /// <returns>The resolved order.</returns>
    public ResolvedWatchOrder Resolve(WatchOrderDefinition definition, bool allowTitle)
    {
        var timer = Stopwatch.StartNew();
        var resolved = ResolveSteps(definition, allowTitle);
        SlowLog.Took(
            _logger,
            timer,
            "Matching {Order} against the library ({Entries} entries, {Found} of {Steps} films and episodes found)",
            definition.Name,
            definition.Entries.Count,
            resolved.Steps.Count(s => s.ItemId is not null),
            resolved.Steps.Count);
        return resolved;
    }

    private ResolvedWatchOrder ResolveSteps(WatchOrderDefinition definition, bool allowTitle)
    {
        var resolved = new ResolvedWatchOrder
        {
            Id = definition.Id,
            Name = definition.Name,
            Description = definition.Description,
            ResolvedAtUtc = DateTime.UtcNow
        };

        // Series are often referenced many times in one order; look each one up once, and fetch each one's episodes
        // once too (a long anime order can name hundreds of episodes of the same series).
        var seriesCache = new Dictionary<string, (BaseItem? Item, MatchStatus Status)>(StringComparer.OrdinalIgnoreCase);
        var episodeCache = new Dictionary<Guid, List<BaseItem>>();

        // Every film and series the order names by provider id, fetched in one go per kind: Jellyfin reads through the
        // whole library for each provider-id query, so one per entry is very slow on a big library.
        var steps = WatchOrderParser.Expand(definition);
        var byId = new Dictionary<BaseItemKind, IReadOnlyList<BaseItem>>
        {
            [BaseItemKind.Movie] = FetchByProviderIds(BaseItemKind.Movie, steps.Where(s => s.Type == WatchOrderEntryType.Movie)),
            [BaseItemKind.Series] = FetchByProviderIds(BaseItemKind.Series, steps.Where(s => s.Type != WatchOrderEntryType.Movie))
        };

        // Which series each step belongs to (the library's series id when it's there, else the order's name), for
        // making sections automatically; null for films.
        var seriesKeys = new List<string?>();
        var named = new List<OrderSection>();
        var lastEntry = -1;

        foreach (var step in steps)
        {
            var entry = step.EntryIndex < definition.Entries.Count ? definition.Entries[step.EntryIndex] : null;
            var optional = (entry?.Optional ?? false, entry is { Optional: true, Recommended: true });
            if (step.EntryIndex != lastEntry && entry?.Section is { } heading && !string.IsNullOrWhiteSpace(heading))
            {
                named.Add(new OrderSection { Name = heading.Trim(), FirstPosition = resolved.Steps.Count + 1 });
            }

            lastEntry = step.EntryIndex;
            var countBefore = resolved.Steps.Count;
            switch (step.Type)
            {
                case WatchOrderEntryType.Movie:
                {
                    var (item, status) = FindTopLevel(BaseItemKind.Movie, step.Title, step.Year, step.ProviderIds, allowTitle, byId);
                    Add(resolved, step, step.Label, item, status, optional);
                    break;
                }

                case WatchOrderEntryType.Episode:
                {
                    var (series, status) = FindSeries(step, allowTitle, seriesCache, byId);
                    var episode = series is null ? null : FindEpisode(series, step, episodeCache);
                    Add(resolved, step, step.Label, episode, episode is null ? MatchStatus.Missing : status, optional);
                    break;
                }

                case WatchOrderEntryType.Season:
                {
                    var (series, status) = FindSeries(step, allowTitle, seriesCache, byId);
                    var episodes = series is null ? new List<BaseItem>() : FindEpisodes(series, step.Season!.Value, null, episodeCache);

                    if (episodes.Count == 0)
                    {
                        // Keep a placeholder so the gap is visible in the UI.
                        Add(resolved, step, step.Label, null, MatchStatus.Missing, optional);
                    }

                    foreach (var ep in episodes)
                    {
                        Add(resolved, step, $"{step.Title} S{step.Season:00}E{ep.IndexNumber:00}", ep, status, optional);
                    }

                    break;
                }
            }

            string? key = null;
            if (step.Type != WatchOrderEntryType.Movie)
            {
                var (series, _) = FindSeries(step, allowTitle, seriesCache, byId);
                key = series is not null ? series.Id.ToString("N") : "name:" + (step.Title ?? string.Empty).Trim().ToUpperInvariant();
            }

            for (var i = countBefore; i < resolved.Steps.Count; i++)
            {
                seriesKeys.Add(key);
            }
        }

        AssignSections(resolved, named, seriesKeys);

        if (definition.Image is { HasItem: true } image)
        {
            var kind = image.Type == "series" ? BaseItemKind.Series : BaseItemKind.Movie;
            var ids = new WatchOrderEntry { ProviderIds = image.ProviderIds ?? new Dictionary<string, string>() }.ProviderIds;
            var imageById = new Dictionary<BaseItemKind, IReadOnlyList<BaseItem>>
            {
                [kind] = ids.Count == 0 ? Array.Empty<BaseItem>() : _library.FindByProviderIds(kind, ids.ToList())
            };
            resolved.ImageItemId = FindTopLevel(kind, image.Title, image.Year, ids, allowTitle, imageById).Item?.Id;
        }

        return resolved;
    }

    /// <summary>
    /// Puts each step in a section: the ones the order names; failing that, one per run of a series when the order
    /// is a few long runs of different series (films join the run they're in); failing that, one section with no
    /// heading.
    /// </summary>
    /// <param name="order">The resolved order.</param>
    /// <param name="named">The sections the order names, with their first positions.</param>
    /// <param name="seriesKeys">For each step, which series it's from; null for films.</param>
    internal static void AssignSections(ResolvedWatchOrder order, List<OrderSection> named, IReadOnlyList<string?> seriesKeys)
    {
        var steps = order.Steps;
        var sections = new List<OrderSection>();
        var starts = new List<int>(); // 0-based step index where each section starts

        if (named.Count > 0)
        {
            if (named[0].FirstPosition > 1)
            {
                sections.Add(new OrderSection { Name = null, FirstPosition = 1 });
                starts.Add(0);
            }

            foreach (var section in named)
            {
                // Two headings on entries with nothing between them: the later one wins.
                if (starts.Count > 0 && starts[^1] == section.FirstPosition - 1)
                {
                    sections.RemoveAt(sections.Count - 1);
                    starts.RemoveAt(starts.Count - 1);
                }

                sections.Add(section);
                starts.Add(section.FirstPosition - 1);
            }
        }
        else if (AutomaticSections(steps, seriesKeys) is { } runs)
        {
            foreach (var (start, name) in runs)
            {
                sections.Add(new OrderSection { Name = name, FirstPosition = start + 1 });
                starts.Add(start);
            }

            order.SectionsAutomatic = true;
        }
        else
        {
            sections.Add(new OrderSection { Name = null, FirstPosition = 1 });
            starts.Add(0);
        }

        for (var s = 0; s < sections.Count; s++)
        {
            var end = s + 1 < starts.Count ? starts[s + 1] : steps.Count;
            sections[s].StepCount = end - starts[s];
            for (var i = starts[s]; i < end; i++)
            {
                steps[i].SectionIndex = s;
            }
        }

        order.Sections = sections;
    }

    private static List<(int Start, string Name)>? AutomaticSections(List<ResolvedStep> steps, IReadOnlyList<string?> seriesKeys)
    {
        const int MaxSections = 12;
        var episodes = seriesKeys.Count(k => k is not null);
        if (steps.Count == 0 || episodes * 2 < steps.Count)
        {
            return null; // mostly films: there's no run of series to split on
        }

        var runs = new List<(int Start, string Key, string Name)>();
        for (var i = 0; i < steps.Count; i++)
        {
            if (seriesKeys[i] is not { } key || (runs.Count > 0 && runs[^1].Key == key))
            {
                continue;
            }

            if (runs.Any(r => r.Key == key) || runs.Count == MaxSections)
            {
                return null; // a series comes back after another one: the order hops between them
            }

            // A run starts at its first episode, or at the start of the order for the first run, so films before
            // a series' first episode stay with the run before.
            runs.Add((runs.Count == 0 ? 0 : i, key, steps[i].Series ?? steps[i].Label));
        }

        return runs.Count < 2 ? null : runs.Select(r => (r.Start, r.Name)).ToList();
    }

    /// <summary>
    /// Gets the name to show for a step: "Series: Episode title" for an episode with a title, otherwise the label.
    /// </summary>
    /// <param name="label">The step's label, e.g. <c>Andor S01E03</c>.</param>
    /// <param name="seriesTitle">The series name from the order, used if the library item has none.</param>
    /// <param name="item">The matched library item, if any.</param>
    /// <returns>The name to show.</returns>
    public static string DisplayNameFor(string label, string? seriesTitle, BaseItem? item)
    {
        if (item is MediaBrowser.Controller.Entities.TV.Episode episode && !string.IsNullOrWhiteSpace(episode.Name))
        {
            var series = string.IsNullOrWhiteSpace(episode.SeriesName) ? seriesTitle : episode.SeriesName;
            return string.IsNullOrWhiteSpace(series) ? episode.Name : $"{series}: {episode.Name}";
        }

        return label;
    }

    private static void Add(ResolvedWatchOrder order, WatchOrderStep step, string label, BaseItem? item, MatchStatus status, (bool Optional, bool Recommended) optional)
    {
        order.Steps.Add(new ResolvedStep
        {
            Position = order.Steps.Count + 1,
            EntryIndex = step.EntryIndex,
            Label = label,
            DisplayName = DisplayNameFor(label, step.Title, item),
            ItemId = item?.Id,
            Status = item is null ? MatchStatus.Missing : status,
            Note = step.Note,
            Optional = optional.Optional,
            Recommended = optional.Recommended,
            Kind = step.Type == WatchOrderEntryType.Movie ? "Movie" : "Episode",
            Series = step.Type == WatchOrderEntryType.Movie ? null : (item as MediaBrowser.Controller.Entities.TV.Episode)?.SeriesName is { Length: > 0 } name ? name : step.Title,
            Season = step.Season,
            Episode = step.Type == WatchOrderEntryType.Season ? item?.IndexNumber : step.Episode,
            SeriesId = item is MediaBrowser.Controller.Entities.TV.Episode { SeriesId: var seriesId } && seriesId != Guid.Empty ? seriesId : null,
            SeasonId = item is MediaBrowser.Controller.Entities.TV.Episode { SeasonId: var seasonId } && seasonId != Guid.Empty ? seasonId : null
        });
    }

    private (BaseItem? Item, MatchStatus Status) FindSeries(
        WatchOrderStep step,
        bool allowTitle,
        Dictionary<string, (BaseItem? Item, MatchStatus Status)> cache,
        Dictionary<BaseItemKind, IReadOnlyList<BaseItem>> byId)
    {
        var key = string.Join('|', step.ProviderIds.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}")) + "|" + step.Title + "|" + step.Year;
        if (!cache.TryGetValue(key, out var hit))
        {
            hit = FindTopLevel(BaseItemKind.Series, step.Title, step.Year, step.ProviderIds, allowTitle, byId);
            cache[key] = hit;
        }

        return hit;
    }

    private (BaseItem? Item, MatchStatus Status) FindTopLevel(
        BaseItemKind kind,
        string? title,
        int? year,
        IReadOnlyDictionary<string, string> providerIds,
        bool allowTitle,
        Dictionary<BaseItemKind, IReadOnlyList<BaseItem>> byId)
    {
        if (providerIds.Count > 0)
        {
            // Any one id matching is enough, as with Jellyfin's own lookup.
            var match = byId[kind].FirstOrDefault(i => providerIds.Any(p => CachedLibraryLookup.HasProviderId(i, p)));

            if (match is not null)
            {
                return (match, MatchStatus.Matched);
            }
        }

        if (allowTitle && !string.IsNullOrWhiteSpace(title))
        {
            var candidates = _library.FindByName(kind, title);

            // Prefer an exact year match; allow +/-1 because release and first-air years often disagree between sources.
            var byTitle = candidates.FirstOrDefault(c => year is null || c.ProductionYear == year)
                ?? candidates.FirstOrDefault(c => year is not null && c.ProductionYear is not null && Math.Abs(c.ProductionYear.Value - year.Value) <= 1);

            if (byTitle is not null)
            {
                return (byTitle, MatchStatus.MatchedByTitle);
            }
        }

        return (null, MatchStatus.Missing);
    }

    /// <summary>
    /// Looks up the films and series of several orders by provider id in one query per kind. With
    /// <see cref="CachedLibraryLookup"/> in front of the library, resolving each order afterwards finds them all
    /// remembered, rather than reading through the library once per order.
    /// </summary>
    /// <param name="definitions">The orders.</param>
    public void Prefetch(IEnumerable<WatchOrderDefinition> definitions)
    {
        var steps = definitions.SelectMany(WatchOrderParser.Expand).ToList();
        FetchByProviderIds(BaseItemKind.Movie, steps.Where(s => s.Type == WatchOrderEntryType.Movie));
        FetchByProviderIds(BaseItemKind.Series, steps.Where(s => s.Type != WatchOrderEntryType.Movie));
    }

    private IReadOnlyList<BaseItem> FetchByProviderIds(BaseItemKind kind, IEnumerable<WatchOrderStep> steps)
    {
        var pairs = steps.SelectMany(s => s.ProviderIds).Distinct().ToList();
        return pairs.Count == 0 ? Array.Empty<BaseItem>() : _library.FindByProviderIds(kind, pairs);
    }

    /// <summary>
    /// Finds an episode step's episode. With the episode's own ids, the library episode that has one of them wins,
    /// wherever it's numbered. Otherwise it's the one at the step's season and episode number, unless that episode
    /// has an id of the same kind that differs: numbering differs between sources (a pilot counted as one episode or
    /// two, DVD and air order), so an episode known to be a different one is never matched by its number.
    /// </summary>
    private BaseItem? FindEpisode(BaseItem series, WatchOrderStep step, Dictionary<Guid, List<BaseItem>> cache)
    {
        var numbered = FindEpisodes(series, step.Season!.Value, step.Episode, cache);
        if (step.EpisodeProviderIds is not { Count: > 0 } wanted)
        {
            return numbered.FirstOrDefault();
        }

        bool Same(string? id, string value) => string.Equals(id, value, StringComparison.OrdinalIgnoreCase);
        var byId = FindEpisodes(series, null, null, cache)
            .Where(e => wanted.Any(w => IdOf(e, w.Key) is { } id && Same(id, w.Value)))
            .ToList();
        if (byId.Count > 0)
        {
            // Several with the same id (a two-part pilot sharing one IMDb id, say): the one at the step's number, if it's among them.
            return byId.FirstOrDefault(e => e.ParentIndexNumber == step.Season && e.IndexNumber == step.Episode) ?? byId[0];
        }

        return numbered.FirstOrDefault(e => !wanted.Any(w => IdOf(e, w.Key) is { } id && !Same(id, w.Value)));
    }

    private static string? IdOf(BaseItem item, string provider)
    {
        foreach (var (key, value) in item.ProviderIds ?? new Dictionary<string, string>())
        {
            if (string.Equals(key, provider, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private List<BaseItem> FindEpisodes(BaseItem series, int? season, int? episode, Dictionary<Guid, List<BaseItem>> cache)
    {
        if (!cache.TryGetValue(series.Id, out var all))
        {
            all = _library.FindEpisodes(series).ToList();
            cache[series.Id] = all;
        }

        return all
            .Where(e => (season is null || e.ParentIndexNumber == season) && (episode is null || e.IndexNumber == episode))
            .OrderBy(e => e.ParentIndexNumber ?? int.MaxValue)
            .ThenBy(e => e.IndexNumber ?? int.MaxValue)
            .ToList();
    }
}
