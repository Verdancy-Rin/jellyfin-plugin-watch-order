namespace Jellyfin.Plugin.WatchOrder.Models;

/// <summary>
/// The kind of thing a <see cref="WatchOrderEntry"/> points at.
/// </summary>
public enum WatchOrderEntryType
{
    /// <summary>A single film.</summary>
    Movie,

    /// <summary>A single episode of a series.</summary>
    Episode,

    /// <summary>A contiguous range of episodes within one season (<c>from</c>..<c>to</c>).</summary>
    Episodes,

    /// <summary>Every episode of one season, in episode-number order.</summary>
    Season
}

/// <summary>
/// One line of a watch order as written in JSON. Range and season entries
/// expand into several <see cref="WatchOrderStep"/>s.
/// </summary>
public sealed class WatchOrderEntry
{
    /// <summary>Gets or sets the entry type.</summary>
    public WatchOrderEntryType Type { get; set; }

    /// <summary>Gets or sets the film title (for <see cref="WatchOrderEntryType.Movie"/>).</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets the release or first-air year, used to disambiguate title matches.</summary>
    public int? Year { get; set; }

    /// <summary>Gets or sets the series name (for episode, range and season entries).</summary>
    public string? Series { get; set; }

    /// <summary>Gets or sets the season number. Season 0 is specials.</summary>
    public int? Season { get; set; }

    /// <summary>Gets or sets the episode number (for <see cref="WatchOrderEntryType.Episode"/>).</summary>
    public int? Episode { get; set; }

    /// <summary>Gets or sets the first episode of a range (inclusive).</summary>
    public int? From { get; set; }

    /// <summary>Gets or sets the last episode of a range (inclusive).</summary>
    public int? To { get; set; }

    private static readonly string[] _knownProviders = { "Tmdb", "Imdb", "Tvdb", "TvMaze", "AniDB", "AniList" };

    private Dictionary<string, string> _providerIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets provider ids for the film, or for the series when the entry is an episode type.
    /// Keys are case-insensitive in the file and are normalised to Jellyfin's provider names
    /// (<c>Tmdb</c>, <c>Imdb</c>, <c>Tvdb</c>, ...), because Jellyfin's provider-id lookup is case-sensitive.
    /// </summary>
    public Dictionary<string, string> ProviderIds
    {
        get => _providerIds;
        set => _providerIds = Normalise(value);
    }

    private Dictionary<string, string> _episodeProviderIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets the episode's own provider ids, for an <see cref="WatchOrderEntryType.Episode"/> entry (e.g. its
    /// TVDB and IMDb episode ids). When the library's episodes have them, they pick the episode, so the entry doesn't
    /// depend on episode numbering, which can differ between sources (DVD and air order, a pilot counted as one episode
    /// or two). Older plugin versions keep the field but match by season and episode number.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, string> EpisodeProviderIds
    {
        get => _episodeProviderIds;
        set => _episodeProviderIds = Normalise(value);
    }

    /// <summary>
    /// Gets or sets <see cref="EpisodeProviderIds"/> as written in the file: left out when there are none, so orders
    /// without them are saved exactly as before (and their copies don't count as edited).
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("episodeProviderIds")]
    public Dictionary<string, string>? EpisodeProviderIdsInFile
    {
        get => _episodeProviderIds.Count > 0 ? _episodeProviderIds : null;
        set => _episodeProviderIds = Normalise(value);
    }

    /// <summary>
    /// Case-insensitive keys, normalised to Jellyfin's provider names; blank ids and collection ids left out.
    /// System.Text.Json assigns a fresh dictionary, which would drop the case-insensitive comparer.
    /// </summary>
    private static Dictionary<string, string> Normalise(Dictionary<string, string>? value)
    {
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, id) in value ?? new Dictionary<string, string>())
        {
            // Collection ids (e.g. TmdbCollection) are shared by every film in a collection,
            // and Jellyfin matches on *any* id, so they would match the wrong film.
            if (string.IsNullOrWhiteSpace(id) || key.Contains("Collection", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var canonical = _knownProviders.FirstOrDefault(p => p.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? key;
            ids[canonical] = id.Trim();
        }

        return ids;
    }

    /// <summary>Gets or sets an optional note shown beside the entry, e.g. "Filler, but sets up the finale".</summary>
    public string? Note { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the entry is optional (filler, a spin-off, a side story).
    /// Each user chooses per order whether to skip optional entries; skipped ones don't count towards progress
    /// and are never queued or autoplayed.
    /// </summary>
    public bool Optional { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether an optional entry is recommended: filler or a side story that's worth
    /// watching. Viewers can skip optional entries but keep the recommended ones. Only applies to optional entries;
    /// older plugin versions treat recommended entries as plain optional ones.
    /// </summary>
    public bool Recommended { get; set; }

    /// <summary>
    /// Gets or sets the heading of a section that starts at this entry, e.g. "Phase Two". Everything from here until
    /// the next entry with a section is in it. Older plugin versions ignore it.
    /// </summary>
    public string? Section { get; set; }

    /// <summary>Gets or sets fields this version of the plugin doesn't know; kept as they are.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? Extra { get; set; }
}
