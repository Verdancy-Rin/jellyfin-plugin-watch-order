using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.WatchOrder.Models;
using Jellyfin.Plugin.WatchOrder.Services;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.WatchOrder.Tests;

/// <summary>
/// Orders imported from a link are checked there for a newer version, and updated only when an admin asks: an order
/// edited here is never replaced without their say-so, and a link that breaks or changes order is reported, not
/// followed.
/// </summary>
public sealed class OrderUpdatesTests : IDisposable
{
    private const string Link = "https://example.com/orders/friday.json";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wo-updates-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _web = new(StringComparer.Ordinal);
    private readonly List<string> _fetched = new();
    private readonly WatchOrderService _service;
    private readonly OrderOriginStore _origins;
    private readonly OrderUpdates _updates;

    public OrderUpdatesTests()
    {
        var store = new WatchOrderStore(new Paths(_dir), NullLogger<WatchOrderStore>.Instance);
        _service = new WatchOrderService(store, new WatchOrderResolver(new InMemoryLibrary()), NullLogger<WatchOrderService>.Instance);
        _origins = new OrderOriginStore(Path.Combine(_dir, "origins.json"), NullLogger<OrderOriginStore>.Instance);
        var links = new OrderLinks(new Factory(new Handler(_web, _fetched)));
        _updates = new OrderUpdates(_service, _origins, links, NullLogger<OrderUpdates>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private static string File(int version, string id = "friday", string? source = null, params string[] titles)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            ["id"] = id,
            ["name"] = "Friday film club",
            ["version"] = version,
            ["source"] = source,
            ["entries"] = (titles.Length == 0 ? new[] { "Alien" } : titles).Select(t => new { type = "movie", title = t }).ToArray()
        });

    private void Publish(int version, string id = "friday", string? source = null, string url = Link, params string[] titles)
        => _web[url] = (HttpStatusCode.OK, File(version, id, source, titles));

    /// <summary>Imports an order from the link, as the dashboard does.</summary>
    private void Import(int version, params string[] titles)
    {
        Publish(version, titles: titles);
        Assert.True(Parsing.WatchOrderParser.TryParse(_web[Link].Body, out var definition, out _));
        _service.Save(definition!);
        _origins.Set(Stored()!, "Link", Link);
    }

    private WatchOrderDefinition? Stored() => _service.GetDefinitions().FirstOrDefault(d => d.Id == "friday");

    [Fact]
    public async Task Check_FindsANewerVersion_AndRemembersIt()
    {
        Import(1);
        Publish(2);

        var origin = await _updates.CheckAsync("friday", default);

        Assert.NotNull(origin);
        Assert.True(origin!.LinkUpdateAvailable);
        Assert.Equal((1, 2), (origin.Version, origin.LatestVersion!.Value));
        Assert.NotNull(origin.CheckedAt);
        Assert.Null(origin.CheckError);
        Assert.Equal(new[] { Link }, _fetched);
    }

    [Fact]
    public async Task Check_SameVersion_IsNoUpdate_EvenIfTheFileChanged()
    {
        // Authors raise the version when they publish a change; an unversioned tweak isn't offered.
        Import(3);
        Publish(3, titles: new[] { "Alien", "Aliens" });

        var origin = await _updates.CheckAsync("friday", default);

        Assert.False(origin!.LinkUpdateAvailable);
        Assert.Equal(3, origin.LatestVersion);
    }

    [Fact]
    public async Task Check_ABrokenLink_IsReported_AndKeepsTheLastKnownVersion()
    {
        Import(1);
        Publish(2);
        await _updates.CheckAsync("friday", default);

        _web[Link] = (HttpStatusCode.NotFound, "gone");
        var origin = await _updates.CheckAsync("friday", default);

        Assert.Contains("404", origin!.CheckError, StringComparison.Ordinal);
        Assert.Equal(2, origin.LatestVersion);
        Assert.True(origin.LinkUpdateAvailable);
    }

    [Theory]
    [InlineData("another-order", "different order")]
    [InlineData(null, "isn't a valid order")]
    public async Task Check_ALinkThatNoLongerHasThisOrder_IsReported(string? id, string message)
    {
        Import(1);
        _web[Link] = (HttpStatusCode.OK, id is null ? "{ \"id\": \"friday\", \"entries\": \"nope\" }" : File(2, id));

        var origin = await _updates.CheckAsync("friday", default);

        Assert.Contains(message, origin!.CheckError, StringComparison.Ordinal);
        Assert.False(origin.LinkUpdateAvailable);
    }

    [Fact]
    public async Task Check_OnlyOrdersImportedFromALink()
    {
        Import(1);
        var builtHere = new WatchOrderDefinition { Id = "mine", Name = "Mine", Entries = { new WatchOrderEntry { Type = WatchOrderEntryType.Movie, Title = "Heat" } } };
        _service.Save(builtHere);
        var readyMade = new WatchOrderDefinition { Id = "bundled", Name = "Bundled", Entries = { new WatchOrderEntry { Type = WatchOrderEntryType.Movie, Title = "Heat" } } };
        _service.Save(readyMade);
        _origins.Set(Stored(readyMade.Id)!, "ReadyMade", null);
        Publish(2);

        Assert.Null(await _updates.CheckAsync("mine", default));
        Assert.Null(await _updates.CheckAsync("bundled", default));
        var summary = await _updates.CheckAllAsync(null, default);

        Assert.Equal(new OrderUpdateSummary(1, 1, 0), summary);
        Assert.Equal(new[] { Link }, _fetched);
    }

    [Fact]
    public async Task CheckAll_SkipsAnOrderThatWasDeleted()
    {
        Import(1);
        _service.Delete("friday");

        Assert.Equal(new OrderUpdateSummary(0, 0, 0), await _updates.CheckAllAsync(null, default));
        Assert.Empty(_fetched);
    }

    [Fact]
    public async Task Update_ReplacesTheOrder_WithTheNewVersion()
    {
        Import(1);
        Publish(2, titles: new[] { "Alien", "Aliens" });

        var result = await _updates.UpdateAsync("friday", replaceEdits: false, default);

        Assert.Equal(new OrderUpdateResult("Updated", 2), result);
        Assert.Equal(new[] { "Alien", "Aliens" }, Stored()!.Entries.Select(e => e.Title));
        var origin = _origins.Get("friday")!;
        Assert.Equal((2, "Link", Link), (origin.Version, origin.Kind, origin.Url));
        Assert.False(origin.LinkUpdateAvailable);
        Assert.False(OrderOriginStore.IsEdited(origin, Stored()!));
    }

    [Fact]
    public async Task Update_AnEditedCopy_AsksFirst_ThenReplacesIt()
    {
        Import(1);
        var edited = Stored()!;
        edited.Name = "Our Friday films";
        _service.Save(edited);
        Publish(2, titles: new[] { "Alien", "Aliens" });

        var asked = await _updates.UpdateAsync("friday", replaceEdits: false, default);
        Assert.Equal(new OrderUpdateResult("Edited", 2), asked);
        Assert.Equal("Our Friday films", Stored()!.Name);

        var replaced = await _updates.UpdateAsync("friday", replaceEdits: true, default);
        Assert.Equal("Updated", replaced.State);
        Assert.Equal("Friday film club", Stored()!.Name);
    }

    [Fact]
    public async Task Update_WhenNothingIsNewer_ChangesNothing()
    {
        Import(2);
        Publish(2, titles: new[] { "Something else" });

        Assert.Equal(new OrderUpdateResult("UpToDate", 2), await _updates.UpdateAsync("friday", replaceEdits: true, default));
        Assert.Equal(new[] { "Alien" }, Stored()!.Entries.Select(e => e.Title));
    }

    [Fact]
    public async Task Update_WhenTheLinkFails_ChangesNothing()
    {
        Import(1);
        _web.Remove(Link);

        var result = await _updates.UpdateAsync("friday", replaceEdits: false, default);

        Assert.Equal("Failed", result.State);
        Assert.NotNull(result.Error);
        Assert.Equal(1, _origins.Get("friday")!.Version);
    }

    [Fact]
    public async Task Update_NotFromALink_IsRefused()
        => Assert.Equal("NotLinked", (await _updates.UpdateAsync("nothing-here", false, default)).State);

    [Fact]
    public async Task AnOrderThatSaysWhereItsPublished_IsCheckedThereAfterUpdating()
    {
        // The author moved the file and said so in "source": the next checks follow it.
        const string moved = "https://github.com/someone/orders/blob/main/friday.json";
        Import(1);
        Publish(2, source: moved);
        await _updates.UpdateAsync("friday", false, default);
        Assert.Equal(moved, _origins.Get("friday")!.Url);

        Publish(3, source: moved, url: "https://raw.githubusercontent.com/someone/orders/main/friday.json");
        var origin = await _updates.CheckAsync("friday", default);

        Assert.Equal(3, origin!.LatestVersion);
        Assert.Equal("https://raw.githubusercontent.com/someone/orders/main/friday.json", _fetched[^1]);
    }

    /// <summary>Imports an order from a file (or pasted), as the dashboard does.</summary>
    private bool ImportFile(int version, string? source)
    {
        Assert.True(Parsing.WatchOrderParser.TryParse(File(version, source: source), out var definition, out _));
        _service.Save(definition!);
        return _updates.RememberImport(Stored()!, fromUrl: null);
    }

    [Fact]
    public async Task AFileNamingItsSource_IsCheckedThere()
    {
        const string source = "https://example.org/friday.json";
        Assert.True(ImportFile(1, source));
        var origin = _origins.Get("friday")!;
        Assert.Equal(("File", source), (origin.Kind, origin.Url));

        Publish(2, source: source, url: source);
        Assert.True((await _updates.CheckAsync("friday", default))!.LinkUpdateAvailable);
        Assert.Equal(new OrderUpdateSummary(1, 1, 0), await _updates.CheckAllAsync(null, default));

        var result = await _updates.UpdateAsync("friday", false, default);
        Assert.Equal(new OrderUpdateResult("Updated", 2), result);
        Assert.Equal(("File", source, 2), (_origins.Get("friday")!.Kind, _origins.Get("friday")!.Url, _origins.Get("friday")!.Version));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://example.org/friday.json")]
    [InlineData("https://192.168.1.10/friday.json")]
    [InlineData("https://localhost/friday.json")]
    public async Task AFileWithoutAValidSource_IsAPlainImport_NeverChecked(string? source)
    {
        Assert.False(ImportFile(1, source));
        Assert.Null(_origins.Get("friday"));
        Assert.Null(await _updates.CheckAsync("friday", default));
        Assert.Equal(new OrderUpdateSummary(0, 0, 0), await _updates.CheckAllAsync(null, default));
        Assert.Equal("NotLinked", (await _updates.UpdateAsync("friday", true, default)).State);
        Assert.Empty(_fetched);
    }

    [Fact]
    public void AFileWithoutASource_ReplacingALinkedOrder_StopsTheChecks()
    {
        // A plain file import is a fresh start: the order no longer comes from the link it replaced.
        Import(1);
        Assert.False(ImportFile(2, source: null));
        Assert.Null(_origins.Get("friday"));
    }

    [Fact]
    public void ALinkImport_StillRemembersTheLink_WithOrWithoutASource()
    {
        Import(1);
        Assert.True(_updates.RememberImport(Stored()!, Link));
        Assert.Equal(("Link", Link), (_origins.Get("friday")!.Kind, _origins.Get("friday")!.Url));
    }

    [Theory]
    [InlineData("https://example.org/a.json", "https://example.org/a.json")]
    [InlineData("not a link", Link)]
    [InlineData(null, Link)]
    [InlineData("http://example.org/a.json", Link)]
    [InlineData("https://localhost/a.json", Link)]
    [InlineData("https://127.0.0.1/a.json", Link)]
    [InlineData("https://192.168.1.10/a.json", Link)]
    [InlineData("https://10.0.0.5/a.json", Link)]
    [InlineData("https://172.20.0.1/a.json", Link)]
    [InlineData("https://169.254.169.254/latest", Link)]
    [InlineData("https://[::1]/a.json", Link)]
    [InlineData("https://[fd00::1]/a.json", Link)]
    [InlineData("https://nas/a.json", Link)]
    [InlineData("https://nas.local/a.json", Link)]
    [InlineData("https://8.8.8.8/a.json", "https://8.8.8.8/a.json")]
    public void LinkFor_UsesTheSourceOnlyWhenItsAWebLink(string? source, string expected)
        => Assert.Equal(expected, OrderUpdates.LinkFor(new WatchOrderDefinition { Id = "x", Source = source }, Link));

    [Fact]
    public async Task ChecksAreSaved_WithoutTheWorkedOutFlag()
    {
        Import(1);
        Publish(2);
        await _updates.CheckAsync("friday", default);

        var json = System.IO.File.ReadAllText(Path.Combine(_dir, "origins.json"));
        Assert.Contains("\"LatestVersion\": 2", json, StringComparison.Ordinal);
        Assert.DoesNotContain("LinkUpdateAvailable", json, StringComparison.Ordinal);

        var reread = new OrderOriginStore(Path.Combine(_dir, "origins.json"), NullLogger<OrderOriginStore>.Instance).Get("friday")!;
        Assert.True(reread.LinkUpdateAvailable);
    }

    private WatchOrderDefinition? Stored(string id) => _service.GetDefinitions().FirstOrDefault(d => d.Id == id);

    private sealed class Handler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _web;
        private readonly List<string> _fetched;

        public Handler(Dictionary<string, (HttpStatusCode Status, string Body)> web, List<string> fetched)
        {
            _web = web;
            _fetched = fetched;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            _fetched.Add(url);
            var (status, body) = _web.TryGetValue(url, out var page) ? page : (HttpStatusCode.NotFound, "not found");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private sealed class Factory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public Factory(HttpMessageHandler handler) => _handler = handler;

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class Paths : IApplicationPaths
    {
        public Paths(string root) => ProgramDataPath = root;

        public string ProgramDataPath { get; }

        public string WebPath => ProgramDataPath;

        public string ProgramSystemPath => ProgramDataPath;

        public string DataPath => ProgramDataPath;

        public string ImageCachePath => ProgramDataPath;

        public string PluginsPath => ProgramDataPath;

        public string PluginConfigurationsPath => Path.Combine(ProgramDataPath, "plugins");

        public string LogDirectoryPath => ProgramDataPath;

        public string ConfigurationDirectoryPath => ProgramDataPath;

        public string SystemConfigurationFilePath => ProgramDataPath;

        public string CachePath => ProgramDataPath;

        public string TempDirectory => ProgramDataPath;

        public string VirtualDataPath => ProgramDataPath;

        public string TrickplayPath => ProgramDataPath;

        public string BackupPath => ProgramDataPath;

        public void MakeSanityCheckOrThrow()
        {
        }

        public void CreateAndCheckMarker(string path, string markerName, bool recursive = false)
        {
        }
    }
}
