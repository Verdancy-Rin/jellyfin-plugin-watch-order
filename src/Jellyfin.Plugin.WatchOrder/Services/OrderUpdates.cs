using System.Diagnostics;
using Jellyfin.Plugin.WatchOrder.Models;
using Jellyfin.Plugin.WatchOrder.Parsing;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WatchOrder.Services;

/// <summary>What happened when an order was updated from its link.</summary>
/// <param name="State">
/// <c>Updated</c>; <c>UpToDate</c> (the link has nothing newer); <c>Edited</c> (the copy here has been edited, so
/// updating needs the admin's go-ahead); <c>NotLinked</c> (no such order, or it wasn't imported from a link); or
/// <c>Failed</c> (see <paramref name="Error"/>).
/// </param>
/// <param name="Version">The version at the link, when it could be read.</param>
/// <param name="Error">Why it failed, for the admin.</param>
public sealed record OrderUpdateResult(string State, int? Version = null, string? Error = null);

/// <summary>How a check of every linked order went.</summary>
/// <param name="Checked">How many links were checked.</param>
/// <param name="Available">How many orders have a newer version at their link.</param>
/// <param name="Failed">How many links couldn't be checked.</param>
public sealed record OrderUpdateSummary(int Checked, int Available, int Failed);

/// <summary>
/// Checks orders imported from a link, or from a file that names where it's published (<c>source</c>), for a newer
/// version there, and updates them on request. Nothing changes until an admin chooses to update, and an order edited
/// here is only replaced when they say so.
/// </summary>
public class OrderUpdates
{
    private readonly WatchOrderService _service;
    private readonly OrderOriginStore _origins;
    private readonly OrderLinks _links;
    private readonly ILogger<OrderUpdates> _logger;
    private readonly SemaphoreSlim _checking = new(1, 1);

    public OrderUpdates(WatchOrderService service, OrderOriginStore origins, OrderLinks links, ILogger<OrderUpdates> logger)
    {
        _service = service;
        _origins = origins;
        _links = links;
        _logger = logger;
    }

    /// <summary>
    /// Gets the link to keep checking an order at: where the file says its latest copy is published, when that's a
    /// public https link, else the link it was fetched from. The file's author chooses <c>source</c>, so it's never
    /// followed to plain http or to this server's own network (localhost, private and link-local addresses).
    /// </summary>
    /// <param name="definition">The order as fetched.</param>
    /// <param name="fetchedFrom">The link it was fetched from.</param>
    /// <returns>The link.</returns>
    public static string LinkFor(WatchOrderDefinition definition, string fetchedFrom)
        => IsCheckableLink(definition.Source) ? definition.Source!.Trim() : fetchedFrom;

    /// <summary>
    /// Remembers where an imported order came from, so it can be checked for updates: the link it was fetched from
    /// (or its <c>source</c>), or for a file or pasted order, its <c>source</c> when that's a public https link. A
    /// file without one is a plain import: it's never checked, and replaces whatever origin an order with its id had.
    /// </summary>
    /// <param name="saved">The order as saved.</param>
    /// <param name="fromUrl">The link it was fetched from, if it was.</param>
    /// <returns><c>true</c> when it will be checked for updates.</returns>
    public bool RememberImport(WatchOrderDefinition saved, string? fromUrl)
    {
        if (!string.IsNullOrWhiteSpace(fromUrl))
        {
            _origins.Set(saved, "Link", LinkFor(saved, fromUrl.Trim()));
            return true;
        }

        if (IsCheckableLink(saved.Source))
        {
            _origins.Set(saved, "File", saved.Source!.Trim());
            return true;
        }

        _origins.Remove(saved.Id);
        return false;
    }

    /// <summary>
    /// Whether a <c>source</c> link can be checked for updates: https, and not on this server's own network
    /// (localhost, private and link-local addresses), since the file's author chose it.
    /// </summary>
    /// <param name="link">The link.</param>
    /// <returns><c>true</c> when it can.</returns>
    public static bool IsCheckableLink(string? link)
    {
        if (OrderLinks.ToFileLink(link ?? string.Empty) is not { } uri || uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        if (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip))
        {
            return uri.Host.Contains('.', StringComparison.Ordinal);
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || System.Net.IPAddress.IsLoopback(ip));
        }

        var b = ip.GetAddressBytes();
        return !(b[0] == 10 || b[0] == 127 || b[0] == 0 || (b[0] == 169 && b[1] == 254) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127));
    }

    /// <summary>Checks one order's link for a newer version, and remembers what it found.</summary>
    /// <param name="orderId">The order id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The order's origin after the check, or null when it wasn't imported from a link.</returns>
    public async Task<OrderOrigin?> CheckAsync(string orderId, CancellationToken cancellationToken)
    {
        if (LinkedOrigin(orderId) is not { } origin)
        {
            return null;
        }

        var (latest, error) = await FetchAsync(orderId, origin.Url!, cancellationToken).ConfigureAwait(false);
        _origins.RecordCheck(orderId, latest is null ? null : latest.Version ?? 1, error);
        if (error is not null)
        {
            _logger.LogWarning("Couldn't check {Order} for an update at {Url}: {Error}", orderId, origin.Url, error);
        }

        return _origins.Get(orderId);
    }

    /// <summary>Checks every order imported from a link, one at a time.</summary>
    /// <param name="progress">Progress, 0 to 100.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>How it went.</returns>
    public async Task<OrderUpdateSummary> CheckAllAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        await _checking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var ids = LinkedIds();
            var stopwatch = Stopwatch.StartNew();
            int available = 0, failed = 0;
            for (var i = 0; i < ids.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var origin = await CheckAsync(ids[i], cancellationToken).ConfigureAwait(false);
                failed += origin?.CheckError is null ? 0 : 1;
                available += origin?.LinkUpdateAvailable == true ? 1 : 0;
                progress?.Report(100.0 * (i + 1) / ids.Count);
            }

            if (ids.Count > 0)
            {
                _logger.LogInformation(
                    "Checked {Count} linked watch orders for updates in {Seconds:0.0} s: {Available} with an update, {Failed} couldn't be checked",
                    ids.Count,
                    stopwatch.Elapsed.TotalSeconds,
                    available,
                    failed);
            }

            return new OrderUpdateSummary(ids.Count, available, failed);
        }
        finally
        {
            _checking.Release();
        }
    }

    /// <summary>Updates an order to the version at its link.</summary>
    /// <param name="orderId">The order id.</param>
    /// <param name="replaceEdits">Replace the copy here even though it has been edited.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What happened.</returns>
    public async Task<OrderUpdateResult> UpdateAsync(string orderId, bool replaceEdits, CancellationToken cancellationToken)
    {
        if (LinkedOrigin(orderId) is not { } origin || Stored(orderId) is not { } current)
        {
            return new OrderUpdateResult("NotLinked");
        }

        var (latest, error) = await FetchAsync(orderId, origin.Url!, cancellationToken).ConfigureAwait(false);
        if (latest is null)
        {
            _origins.RecordCheck(orderId, null, error);
            return new OrderUpdateResult("Failed", Error: error);
        }

        var version = latest.Version ?? 1;
        if (version <= origin.Version)
        {
            _origins.RecordCheck(orderId, version, null);
            return new OrderUpdateResult("UpToDate", version);
        }

        if (!replaceEdits && OrderOriginStore.IsEdited(origin, current))
        {
            _origins.RecordCheck(orderId, version, null);
            return new OrderUpdateResult("Edited", version);
        }

        _service.Save(latest);
        if (Stored(orderId) is { } saved)
        {
            _origins.Set(saved, origin.Kind, LinkFor(latest, origin.Url!));
            _origins.RecordCheck(orderId, version, null);
        }

        _logger.LogInformation("Updated {Order} from version {Old} to {New} from {Url}", orderId, origin.Version, version, origin.Url);
        return new OrderUpdateResult("Updated", version);
    }

    private List<string> LinkedIds()
    {
        var existing = _service.GetDefinitions().Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        return _origins.All()
            .Where(o => o.Value.HasLink && existing.Contains(o.Key))
            .Select(o => o.Key)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
    }

    private OrderOrigin? LinkedOrigin(string orderId)
        => _origins.Get(orderId) is { HasLink: true } origin && Stored(orderId) is not null ? origin : null;

    private WatchOrderDefinition? Stored(string orderId) => _service.GetDefinitions().FirstOrDefault(d => d.Id == orderId);

    private async Task<(WatchOrderDefinition? Definition, string? Error)> FetchAsync(string orderId, string url, CancellationToken cancellationToken)
    {
        var (_, text, error) = await _links.FetchAsync(url, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        if (!WatchOrderParser.TryParse(text!, out var definition, out var errors) || definition is null)
        {
            return (null, "The file at the link isn't a valid order now: " + string.Join("; ", errors.Take(3)));
        }

        if (!string.Equals(definition.Id, orderId, StringComparison.Ordinal))
        {
            return (null, $"The link now has a different order (\"{definition.Id}\"), so it can't update this one.");
        }

        return (definition, null);
    }
}
