using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.WatchOrder.Models;
using Jellyfin.Plugin.WatchOrder.Parsing;
using Jellyfin.Plugin.WatchOrder.Services;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.WatchOrder.Tests;

/// <summary>
/// Episode entries can name the episode's own ids (<c>episodeProviderIds</c>), so they don't depend on episode
/// numbering, which differs between sources: Stargate SG-1's pilot is one episode on some and two on others, which
/// shifts every number after it. Orders without them match by number, exactly as before.
/// </summary>
public sealed class EpisodeIdTests
{
    private readonly InMemoryLibrary _library = new();
    private readonly Series _sg1;
    private readonly List<Episode> _season1;

    public EpisodeIdTests()
    {
        _sg1 = _library.Show("Stargate SG-1", 1997, ("Tvdb", "72449"), ("Imdb", "tt0118480"));
        _season1 = _library.Episodes(_sg1, 1, Enumerable.Range(1, 21));
    }

    private static string Entry(int season, int episode, string? episodeIds = null)
        => $$"""{ "type": "episode", "series": "Stargate SG-1", "year": 1997, "season": {{season}}, "episode": {{episode}}, "providerIds": { "Tvdb": "72449" }{{(episodeIds is null ? string.Empty : $", \"episodeProviderIds\": {episodeIds}")}} }""";

    private ResolvedWatchOrder Resolve(params string[] entries)
    {
        var json = "{ \"id\": \"t\", \"name\": \"T\", \"entries\": [" + string.Join(",", entries) + "] }";
        Assert.True(WatchOrderParser.TryParse(json, out var definition, out var errors), string.Join("; ", errors));
        return new WatchOrderResolver(_library).Resolve(definition!, allowTitle: true);
    }

    private Episode Ep(int number) => _season1.Single(e => e.IndexNumber == number);

    [Fact]
    public void TheEpisodesOwnId_PicksIt_WhereverItsNumbered()
    {
        // The order's source calls it S01E17; this library numbers it E16 (its pilot is one episode).
        Ep(16).SetProviderId("Tvdb", "85860");
        var step = Assert.Single(Resolve(Entry(1, 17, """{ "Tvdb": "85860" }""")).Steps);
        Assert.Equal(Ep(16).Id, step.ItemId);
        Assert.Equal(MatchStatus.Matched, step.Status);
    }

    [Fact]
    public void AnyOneOfTheEpisodesIds_IsEnough_InAnyCase()
    {
        Ep(16).SetProviderId("Imdb", "tt0709157");
        Assert.Equal(Ep(16).Id, Assert.Single(Resolve(Entry(1, 17, """{ "TVDB": "999", "imdb": "tt0709157" }""")).Steps).ItemId);
    }

    [Fact]
    public void WithoutEpisodeIdsInTheLibrary_TheNumberIsUsed()
    {
        // The library has no episode ids at all (not yet scanned by that provider), so nothing contradicts the number.
        Assert.Equal(Ep(17).Id, Assert.Single(Resolve(Entry(1, 17, """{ "Tvdb": "85860" }""")).Steps).ItemId);
    }

    [Fact]
    public void AnEpisodeKnownToBeADifferentOne_IsntMatchedByItsNumber()
    {
        // E17 here is a different episode (its TVDB id differs), and the wanted one isn't in the library.
        Ep(17).SetProviderId("Tvdb", "85861");
        var step = Assert.Single(Resolve(Entry(1, 17, """{ "Tvdb": "85860" }""")).Steps);
        Assert.Null(step.ItemId);
        Assert.Equal(MatchStatus.Missing, step.Status);
    }

    [Fact]
    public void AnIdOfAnotherKind_DoesntContradict()
    {
        // E17 only has an IMDb id; the entry only names a TVDB one. Neither says it's a different episode.
        Ep(17).SetProviderId("Imdb", "tt0709157");
        Assert.Equal(Ep(17).Id, Assert.Single(Resolve(Entry(1, 17, """{ "Tvdb": "85860" }""")).Steps).ItemId);
    }

    [Fact]
    public void SeveralWithTheSameId_TheOneAtTheEntrysNumberWins()
    {
        // A two-part pilot can share one IMDb id.
        Ep(1).SetProviderId("Imdb", "tt0709143");
        Ep(2).SetProviderId("Imdb", "tt0709143");
        Assert.Equal(Ep(2).Id, Assert.Single(Resolve(Entry(1, 2, """{ "Imdb": "tt0709143" }""")).Steps).ItemId);
        Assert.Equal(Ep(1).Id, Assert.Single(Resolve(Entry(1, 5, """{ "Imdb": "tt0709143" }""")).Steps).ItemId);
    }

    [Fact]
    public void TheEpisodesId_CanBeInAnotherSeason()
    {
        // DVD and air order can disagree about seasons too.
        var season2 = _library.Episodes(_sg1, 2, Enumerable.Range(1, 3));
        season2[0].SetProviderId("Tvdb", "85900");
        Assert.Equal(season2[0].Id, Assert.Single(Resolve(Entry(1, 22, """{ "Tvdb": "85900" }""")).Steps).ItemId);
    }

    [Fact]
    public void EpisodeIds_OnlyLookInsideTheMatchedSeries()
    {
        var other = _library.Show("Stargate Atlantis", 2004, ("Tvdb", "70851"));
        _library.Episodes(other, 1, new[] { 1 })[0].SetProviderId("Tvdb", "85860");
        var step = Assert.Single(Resolve(Entry(1, 17, """{ "Tvdb": "85860" }""")).Steps);
        Assert.Equal(Ep(17).Id, step.ItemId);
    }

    [Fact]
    public void OrdersWithoutEpisodeIds_MatchByNumber_AsBefore()
    {
        Ep(17).SetProviderId("Tvdb", "85861");
        Assert.Equal(Ep(17).Id, Assert.Single(Resolve(Entry(1, 17)).Steps).ItemId);
    }

    [Fact]
    public void EpisodeIds_AddNoLibraryQueries_HoweverLongTheOrder()
    {
        // Episode ids are matched against the episodes already fetched for the series (one indexed query per
        // series), never looked up one by one or across the library: those lookups read through every item and
        // were behind the slow checks and heavy disk use fixed in 1.2.1 and 1.2.2.
        var atlantis = _library.Show("Stargate Atlantis", 2004, ("Tvdb", "70851"));
        var atlantisEps = _library.Episodes(atlantis, 1, Enumerable.Range(1, 20));
        for (var n = 1; n <= 21; n++)
        {
            Ep(n).SetProviderId("Tvdb", $"sg1-{n}");
        }

        for (var n = 1; n <= 20; n++)
        {
            atlantisEps[n - 1].SetProviderId("Tvdb", $"sga-{n}");
        }

        var entries = Enumerable.Range(1, 21).Select(n => Entry(1, n, $$"""{ "Tvdb": "sg1-{{n}}" }"""))
            .Concat(Enumerable.Range(1, 20).Select(n => $$"""{ "type": "episode", "series": "Stargate Atlantis", "season": 1, "episode": {{n}}, "providerIds": { "Tvdb": "70851" }, "episodeProviderIds": { "Tvdb": "sga-{{n}}" } }"""))
            .ToArray();

        var resolved = Resolve(entries);

        Assert.Equal(41, resolved.Steps.Count(s => s.ItemId is not null));
        Assert.Equal(2, _library.EpisodeLookups);
        Assert.Equal(1, _library.SeriesLookups);
        Assert.Equal(0, _library.FilmLookups);
    }

    [Fact]
    public void EpisodeIds_AreOnlyForSingleEpisodes()
    {
        var json = """{ "id": "t", "name": "T", "entries": [ { "type": "season", "series": "Stargate SG-1", "season": 1, "episodeProviderIds": { "Tvdb": "1" } } ] }""";
        Assert.False(WatchOrderParser.TryParse(json, out _, out var errors));
        Assert.Contains(errors, e => e.Contains("episodeProviderIds only applies to a single episode", StringComparison.Ordinal));
    }

    [Fact]
    public void EpisodeIds_AreKeptWhenSaved_AndLeftOutWhenThereAreNone()
    {
        var json = "{ \"id\": \"t\", \"name\": \"T\", \"entries\": [" + Entry(1, 17, """{ "tvdb": "85860", "TmdbCollection": "1" }""") + "," + Entry(1, 18) + "] }";
        Assert.True(WatchOrderParser.TryParse(json, out var definition, out var errors), string.Join("; ", errors));

        var saved = JsonNode.Parse(JsonSerializer.Serialize(definition, WatchOrderParser.JsonOptions))!;
        var ids = saved["entries"]![0]!["episodeProviderIds"]!.AsObject();
        Assert.Equal("85860", (string?)ids["Tvdb"]);
        Assert.Single(ids);
        Assert.Null(saved["entries"]![1]!["episodeProviderIds"]);
    }

    [Fact]
    public void AnOrderWithoutEpisodeIds_IsSavedExactlyAsBefore_SoCopiesDontCountAsEdited()
    {
        var json = "{ \"id\": \"t\", \"name\": \"T\", \"entries\": [" + Entry(1, 17) + "] }";
        Assert.True(WatchOrderParser.TryParse(json, out var definition, out _));
        Assert.DoesNotContain("episodeProviderIds", JsonSerializer.Serialize(definition, WatchOrderParser.JsonOptions), StringComparison.OrdinalIgnoreCase);
    }
}
