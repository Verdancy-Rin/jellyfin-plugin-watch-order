using System.Net.Mime;
using Jellyfin.Plugin.WatchOrder.Models;
using Jellyfin.Plugin.WatchOrder.Parsing;
using Jellyfin.Plugin.WatchOrder.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.WatchOrder.Api;

/// <summary>
/// REST API for watch orders. Read endpoints are open to any signed-in user;
/// write endpoints need an administrator.
/// </summary>
[ApiController]
[Authorize]
[Route("WatchOrder")]
[Produces(MediaTypeNames.Application.Json)]
public class WatchOrderController : ControllerBase
{
    // Jellyfin's user-id claim (InternalClaimTypes lives in Jellyfin.Api, which plugins don't reference).
    private const string UserIdClaim = "Jellyfin-UserId";
    private const string AdminPolicy = Policies.RequiresElevation;

    private readonly WatchOrderService _service;
    private readonly WatchOrderProgressService _progress;
    private readonly UserStateStore _userState;
    private readonly PlaylistSync _playlists;
    private readonly ILibraryManager _libraryManager;
    private readonly OrderStatsService _stats;
    private readonly OrderOriginStore _origins;
    private readonly ReadyMadeOrders _readyMade;
    private readonly OrderUpdates _updates;
    private readonly OrderLinks _links;
    private readonly OrderImageStore _images;

    public WatchOrderController(
        WatchOrderService service,
        WatchOrderProgressService progress,
        UserStateStore userState,
        PlaylistSync playlists,
        ILibraryManager libraryManager,
        OrderStatsService stats,
        OrderOriginStore origins,
        ReadyMadeOrders readyMade,
        OrderUpdates updates,
        OrderLinks links,
        OrderImageStore images)
    {
        _images = images;
        _origins = origins;
        _readyMade = readyMade;
        _updates = updates;
        _links = links;
        _stats = stats;
        _libraryManager = libraryManager;
        _service = service;
        _progress = progress;
        _userState = userState;
        _playlists = playlists;
    }

    /// <summary>Lists every order.</summary>
    /// <returns>Order summaries.</returns>
    [HttpGet("Orders")]
    public ActionResult<IEnumerable<object>> GetOrders()
    {
        return Ok(_service.GetDefinitions().Select(d =>
        {
            var origin = _origins.Get(d.Id);
            var bundled = origin is { Kind: "ReadyMade" } ? _readyMade.Get(d.Id) : null;
            var resolved = _service.Get(d.Id);
            return new
            {
                d.Id,
                d.Name,
                d.Description,
                d.Author,
                Version = d.Version ?? 1,
                d.Source,
                EntryCount = d.Entries.Count,
                MissingCount = resolved?.MissingCount,

                // For the dashboard's list: how much of the order is in the library, its named sections and its picture.
                StepCount = resolved?.Steps.Count,
                SectionCount = resolved is { SectionsAutomatic: false } ? resolved.Sections.Count(s => s.Name is not null) : 0,
                Artwork = resolved is null ? null : ArtworkFor(resolved),
                FirstItemId = resolved?.Steps.FirstOrDefault(s => s.ItemId is not null)?.ItemId,
                Image = ImageStatusFor(d),
                Origin = origin?.Kind,
                OriginUrl = origin?.Url,
                Edited = origin is not null && OrderOriginStore.IsEdited(origin, d),
                UpdateAvailable = (bundled is not null && (bundled.Version ?? 1) > origin!.Version) || origin?.LinkUpdateAvailable == true,
                AddedVersion = origin?.Version,
                LatestVersion = origin is { HasLink: true } ? origin.LatestVersion : bundled is null ? null : (int?)(bundled.Version ?? 1),
                UpdateCheckedAt = origin?.CheckedAt,
                UpdateError = origin?.CheckError
            };
        }));
    }

    /// <summary>
    /// Lists every order with the current user's progress, for the user page.
    /// Orders with nothing the user can see in the library are left out.
    /// </summary>
    /// <returns>Progress summaries, started orders first.</returns>
    [HttpGet("Progress")]
    public ActionResult<IEnumerable<OrderProgressSummary>> GetProgress()
    {
        if (CurrentUserId() is not { } userId)
        {
            return Unauthorized();
        }

        var summaries = new List<OrderProgressSummary>();
        foreach (var definition in _service.GetDefinitions())
        {
            if (_service.Get(definition.Id) is not { } order || _progress.GetProgress(order, userId) is not { } progress
                || progress.AvailableCount == 0)
            {
                continue;
            }

            var homeState = _userState.GetHomeState(userId, definition.Id);
            summaries.Add(new OrderProgressSummary
            {
                Id = definition.Id,
                Name = definition.Name,
                Description = definition.Description,
                WatchedCount = progress.WatchedCount,
                AvailableCount = progress.AvailableCount,
                TotalCount = progress.Steps.Count(s => !s.Skipped),
                SkipOptional = progress.SkipOptional,
                SkippedCount = progress.SkippedCount,
                HomeState = homeState,
                OnHomeScreen = UserStateStore.IsOnHomeScreen(homeState, progress.Run.Chosen, progress.Next is null),
                Run = progress.Run,
                Artwork = ArtworkFor(order),
                FirstItemId = progress.Steps.FirstOrDefault(s => s.Available)?.Step.ItemId,
                LastItemId = progress.Steps.LastOrDefault(s => s.Available && !s.Skipped)?.Step.ItemId,
                Next = progress.Next?.Step
            });
        }

        // In progress first, then not started, then finished; alphabetical within each group.
        return Ok(summaries
            .OrderBy(s => s.WatchedCount == 0 ? 1 : s.Next is null ? 2 : 0)
            .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase));
    }

    /// <summary>
    /// Sets whether an order appears on the current user's home screen.
    /// </summary>
    /// <param name="id">The order id.</param>
    /// <param name="state"><c>Shown</c>, <c>Hidden</c>, or <c>Default</c> to go back to automatic.</param>
    /// <returns>204 on success.</returns>
    [HttpPost("Orders/{id}/HomeState")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult SetHomeState([FromRoute] string id, [FromQuery] HomeState state)
    {
        if (CurrentUserId() is not { } userId)
        {
            return Unauthorized();
        }

        if (_service.Get(id) is null)
        {
            return NotFound();
        }

        _userState.SetHomeState(userId, id, state);
        _playlists.Request(userId, id);
        return NoContent();
    }

    /// <summary>
    /// Chooses how the current user's watch-through of an order counts.
    /// <c>Continue</c> keeps counting what they've already watched (and does nothing if they've already chosen).
    /// <c>Fresh</c> starts a new watch-through from now, ignoring what was watched before, without changing
    /// anything in Jellyfin; it is also "Start over". A fresh start puts the order on the home screen and can be undone.
    /// </summary>
    /// <param name="id">The order id.</param>
    /// <param name="mode"><c>Continue</c> or <c>Fresh</c>.</param>
    /// <returns>The user's progress afterwards.</returns>
    [HttpPost("Orders/{id}/Run")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<UserProgress> StartRun([FromRoute] string id, [FromQuery] string mode)
    {
        var order = _service.Get(id);
        if (order is null || CurrentUserId() is not { } userId || _progress.GetProgress(order, userId) is not { } before)
        {
            return NotFound();
        }

        if (string.Equals(mode, "Continue", StringComparison.OrdinalIgnoreCase))
        {
            _userState.ContinueRun(userId, id);
        }
        else if (string.Equals(mode, "Fresh", StringComparison.OrdinalIgnoreCase))
        {
            var finished = before.Next is null && before.AvailableCount > 0;
            _userState.StartFresh(userId, id, _progress.GetPlayedNow(order, userId), finished, DateTime.UtcNow);
            if (_userState.GetHomeState(userId, id) != HomeState.Shown)
            {
                _userState.SetHomeState(userId, id, HomeState.Shown);
            }
        }
        else
        {
            return BadRequest("mode must be Continue or Fresh.");
        }

        _playlists.Request(userId, id);
        return GetOrder(id);
    }

    /// <summary>Sets whether the current user skips optional entries in an order.</summary>
    /// <param name="id">The order id.</param>
    /// <param name="skip">Skip them or not.</param>
    /// <returns>The user's progress afterwards.</returns>
    [HttpPost("Orders/{id}/SkipOptional")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<UserProgress> SetSkipOptional([FromRoute] string id, [FromQuery] bool skip)
    {
        if (_service.Get(id) is null || CurrentUserId() is not { } userId)
        {
            return NotFound();
        }

        _userState.SetSkipOptional(userId, id, skip);
        _playlists.Request(userId, id);
        return GetOrder(id);
    }

    /// <summary>
    /// Sets what the current user does with an order's optional entries: <c>WatchAll</c>, <c>KeepRecommended</c>
    /// (skip optional entries but keep the recommended ones) or <c>SkipAll</c>.
    /// </summary>
    /// <param name="id">The order id.</param>
    /// <param name="mode">The choice.</param>
    /// <returns>The user's progress afterwards.</returns>
    [HttpPost("Orders/{id}/OptionalMode")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<UserProgress> SetOptionalMode([FromRoute] string id, [FromQuery] OptionalMode mode)
    {
        if (_service.Get(id) is null || CurrentUserId() is not { } userId)
        {
            return NotFound();
        }

        _userState.SetOptionalMode(userId, id, mode);
        _playlists.Request(userId, id);
        return GetOrder(id);
    }

    /// <summary>Undoes the current user's last fresh start of an order, going back to the watch-through before it.</summary>
    /// <param name="id">The order id.</param>
    /// <returns>The user's progress afterwards, or 409 when there is nothing to undo.</returns>
    [HttpPost("Orders/{id}/Run/Undo")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<UserProgress> UndoRun([FromRoute] string id)
    {
        if (_service.Get(id) is null || CurrentUserId() is not { } userId)
        {
            return NotFound();
        }

        if (!_userState.UndoRun(userId, id))
        {
            return Conflict();
        }

        _playlists.Request(userId, id);
        return GetOrder(id);
    }

    /// <summary>
    /// Sets whether the current user keeps a playlist of what's left in an order, which any Jellyfin app can play
    /// to carry on the order. Turning it on also takes the order up. The playlist appears (or goes) within seconds.
    /// </summary>
    /// <param name="id">The order id.</param>
    /// <param name="on">Keep a playlist or not.</param>
    /// <returns>The user's progress afterwards.</returns>
    [HttpPost("Orders/{id}/Playlist")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<UserProgress> SetPlaylist([FromRoute] string id, [FromQuery] bool on)
    {
        if (_service.Get(id) is null || CurrentUserId() is not { } userId)
        {
            return NotFound();
        }

        _userState.SetPlaylistChoice(userId, id, on);
        _playlists.Request(userId, id);
        return GetOrder(id);
    }

    /// <summary>
    /// Marks an item in an order watched or not watched for the current user. In a fresh watch-through, marking
    /// it not watched only applies to that watch-through and leaves the user's Jellyfin history alone.
    /// </summary>
    /// <param name="id">The order id.</param>
    /// <param name="itemId">The item id.</param>
    /// <param name="watched">Watched or not.</param>
    /// <returns>204 on success.</returns>
    [HttpPost("Orders/{id}/Items/{itemId}/Watched")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult SetWatched([FromRoute] string id, [FromRoute] Guid itemId, [FromQuery] bool watched)
    {
        var order = _service.Get(id);
        if (order is null || CurrentUserId() is not { } userId)
        {
            return NotFound();
        }

        if (!_progress.SetWatched(order, userId, itemId, watched))
        {
            return NotFound();
        }

        _playlists.Request(userId, id);
        return NoContent();
    }

    /// <summary>Gets an order with the current user's progress.</summary>
    /// <param name="id">The order id.</param>
    /// <returns>The user's progress.</returns>
    [HttpGet("Orders/{id}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<UserProgress> GetOrder([FromRoute] string id)
    {
        var order = _service.Get(id);
        if (order is null || CurrentUserId() is not { } userId)
        {
            return NotFound();
        }

        if (_progress.GetProgress(order, userId) is not { } progress)
        {
            return NotFound();
        }

        progress.Artwork = ArtworkFor(order);
        progress.HomeState = _userState.GetHomeState(userId, id);
        progress.OnHomeScreen = UserStateStore.IsOnHomeScreen(progress.HomeState, progress.Run.Chosen, progress.Next is null);
        var mode = UserStateStore.NormaliseAutoplayMode(Plugin.Instance?.Configuration.PlaylistSync);
        var choice = _userState.GetPlaylistChoice(userId, id);
        progress.Playlist = new PlaylistInfo
        {
            Mode = mode,
            On = UserStateStore.WantsPlaylist(mode, choice, progress.Run.Chosen || progress.HomeState == HomeState.Shown, hasItemsLeft: true),
            Id = _userState.GetPlaylistId(userId, id)
        };
        return Ok(progress);
    }

    /// <summary>
    /// Lists the orders a film or episode is in, with its place in each and what comes after it, for the item's page.
    /// For a series or season, lists the orders with entries from it.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <returns>The orders, in name order; empty when it's in none.</returns>
    [HttpGet("Items/{itemId}/Orders")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IEnumerable<ItemOrderInfo>> GetItemOrders([FromRoute] Guid itemId)
    {
        if (CurrentUserId() is not { } userId)
        {
            return Unauthorized();
        }

        var item = _libraryManager.GetItemById(itemId);
        Func<Guid, bool> matches;
        var single = true;
        switch (item)
        {
            case null:
                return Ok(Array.Empty<ItemOrderInfo>());
            case Series or Season:
                // The episodes in the series or season, as the orders recorded them when they were matched: no need
                // to load every episode of every order to find out.
                single = false;
                var inIt = _service.GetDefinitions()
                    .Select(d => _service.Get(d.Id))
                    .SelectMany(o => o?.Steps ?? new List<ResolvedStep>())
                    .Where(s => s.ItemId is not null && (s.SeriesId == itemId || s.SeasonId == itemId))
                    .Select(s => s.ItemId!.Value)
                    .ToHashSet();
                matches = inIt.Contains;
                break;
            default:
                matches = id => id == itemId;
                break;
        }

        var result = new List<ItemOrderInfo>();
        foreach (var definition in _service.GetDefinitions())
        {
            if (_service.Get(definition.Id) is not { } order || !order.Steps.Any(s => s.ItemId is { } id && matches(id)))
            {
                continue;
            }

            if (_progress.GetProgress(order, userId) is { } progress && ItemOrders.Describe(order, progress, matches, single) is { } info)
            {
                result.Add(info);
            }
        }

        return Ok(result.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase));
    }

    /// <summary>Gets only the next item to watch, for a "Next in order" row or button.</summary>
    /// <param name="id">The order id.</param>
    /// <returns>The next step, or 204 when the user has finished the order.</returns>
    [HttpGet("Orders/{id}/Next")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<UserStep> GetNext([FromRoute] string id)
    {
        var order = _service.Get(id);
        if (order is null || CurrentUserId() is not { } userId || _progress.GetProgress(order, userId) is not { } progress)
        {
            return NotFound();
        }

        return progress.Next is null ? NoContent() : Ok(progress.Next);
    }

    /// <summary>Gets the raw definition, for exporting or editing.</summary>
    /// <param name="id">The order id.</param>
    /// <returns>The definition.</returns>
    [HttpGet("Orders/{id}/Definition")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult<WatchOrderDefinition> GetDefinition([FromRoute] string id)
    {
        var def = _service.GetDefinitions().FirstOrDefault(d => d.Id == id);
        return def is null ? NotFound() : Ok(def);
    }

    /// <summary>Gets the admin view of a resolved order, including which items are missing.</summary>
    /// <param name="id">The order id.</param>
    /// <returns>The resolved order.</returns>
    [HttpGet("Orders/{id}/Resolved")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult<ResolvedWatchOrder> GetResolved([FromRoute] string id)
    {
        return _service.Get(id) is { } order ? Ok(order) : NotFound();
    }

    /// <summary>Imports or replaces an order.</summary>
    /// <param name="definition">The order definition.</param>
    /// <param name="fromUrl">The link it was imported from, if it was; remembered so the copy can be checked against it later.</param>
    /// <param name="imported">Whether it was imported (from a link, a file or pasted) rather than saved from the editor. An
    /// imported order naming a public https <c>source</c> is checked there for updates; one without is a plain import.</param>
    /// <returns>The resolved order, or validation errors.</returns>
    [HttpPost("Orders")]
    [Authorize(Policy = AdminPolicy)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<ResolvedWatchOrder> SaveOrder([FromBody] WatchOrderDefinition definition, [FromQuery] string? fromUrl = null, [FromQuery] bool imported = false)
    {
        var errors = WatchOrderParser.Validate(definition);
        if (errors.Count > 0)
        {
            return BadRequest(new { Errors = errors });
        }

        var resolved = _service.Save(definition);
        if ((imported || !string.IsNullOrWhiteSpace(fromUrl)) && StoredDefinition(definition.Id) is { } saved)
        {
            // Imported: remember where it's published, if anywhere, so the copy can be checked against it later.
            _updates.RememberImport(saved, fromUrl);
        }

        return Ok(resolved);
    }

    /// <summary>Gets an order's picture: an admin's upload, or the server's copy of the order's image link.</summary>
    /// <param name="id">The order id.</param>
    /// <returns>The picture, or 404.</returns>
    [HttpGet("Orders/{id}/Image")]
    [AllowAnonymous]
    [Produces("image/jpeg", "image/png", "image/webp")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetImage([FromRoute] string id)
    {
        if (_images.Open(id) is not { } picture)
        {
            return NotFound();
        }

        // The page asks for it with ?v=<version>, so it can be cached for as long as it's that version.
        Response.Headers.CacheControl = "public, max-age=604800";
        return PhysicalFile(picture.Path, picture.ContentType);
    }

    /// <summary>Uploads a picture for an order, used in place of its image. JPEG, PNG or WebP, up to 10 MB.</summary>
    /// <param name="id">The order id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The order's image status, or an error.</returns>
    [HttpPost("Orders/{id}/Image")]
    [Authorize(Policy = AdminPolicy)]
    [RequestSizeLimit(OrderImageStore.MaxBytes + 1024)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> UploadImage([FromRoute] string id, CancellationToken cancellationToken)
    {
        if (StoredDefinition(id) is not { } definition)
        {
            return NotFound();
        }

        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        var (_, error) = _images.SaveUpload(id, buffer.ToArray());
        return error is null ? Ok(ImageStatusFor(definition)) : BadRequest(new { Errors = new[] { error } });
    }

    /// <summary>Removes an order's uploaded picture (its image link, if any, is downloaded again).</summary>
    /// <param name="id">The order id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The order's image status.</returns>
    [HttpDelete("Orders/{id}/Image")]
    [Authorize(Policy = AdminPolicy)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> RemoveImage([FromRoute] string id, CancellationToken cancellationToken)
    {
        if (StoredDefinition(id) is not { } definition)
        {
            return NotFound();
        }

        _images.Remove(id);
        await _images.SyncAsync(definition, false, cancellationToken).ConfigureAwait(false);
        return Ok(ImageStatusFor(definition));
    }

    /// <summary>Downloads an order's image link again.</summary>
    /// <param name="id">The order id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The order's image status.</returns>
    [HttpPost("Orders/{id}/Image/Refresh")]
    [Authorize(Policy = AdminPolicy)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> RefreshImage([FromRoute] string id, CancellationToken cancellationToken)
    {
        if (StoredDefinition(id) is not { } definition)
        {
            return NotFound();
        }

        await _images.SyncAsync(definition, true, cancellationToken).ConfigureAwait(false);
        return Ok(ImageStatusFor(definition));
    }

    /// <summary>
    /// Fetches an order file from a link, for importing. GitHub file pages and Gists are turned into their raw files.
    /// Limited to http(s) links and files up to 1 MB.
    /// </summary>
    /// <param name="url">The link.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The link fetched and the file's text, or an error message.</returns>
    [HttpGet("Fetch")]
    [Authorize(Policy = AdminPolicy)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> Fetch([FromQuery] string url, CancellationToken cancellationToken)
    {
        var (fetched, text, error) = await _links.FetchAsync(url, cancellationToken).ConfigureAwait(false);
        return error is null ? Ok(new { Url = fetched!.ToString(), Text = text }) : BadRequest(new { Errors = new[] { error } });
    }

    /// <summary>Checks every order imported from a link, or from a file naming its <c>source</c>, for a newer version there.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>How many links were checked, how many have an update, and how many couldn't be checked.</returns>
    [HttpPost("CheckUpdates")]
    [Authorize(Policy = AdminPolicy)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<OrderUpdateSummary>> CheckUpdates(CancellationToken cancellationToken)
        => Ok(await _updates.CheckAllAsync(null, cancellationToken).ConfigureAwait(false));

    /// <summary>Checks one order's link for a newer version.</summary>
    /// <param name="id">The order id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The version at the link and when it was checked, or 404 when the order has no link to check.</returns>
    [HttpPost("Orders/{id}/CheckUpdate")]
    [Authorize(Policy = AdminPolicy)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> CheckUpdate([FromRoute] string id, CancellationToken cancellationToken)
    {
        var origin = await _updates.CheckAsync(id, cancellationToken).ConfigureAwait(false);
        return origin is null
            ? NotFound()
            : Ok(new { UpdateAvailable = origin.LinkUpdateAvailable, AddedVersion = origin.Version, origin.LatestVersion, CheckedAt = origin.CheckedAt, Error = origin.CheckError });
    }

    /// <summary>
    /// Updates an order imported from a link (or a file naming its <c>source</c>) to the newer version there. Replacing a copy that has been edited here
    /// needs <paramref name="replace"/>.
    /// </summary>
    /// <param name="id">The order id.</param>
    /// <param name="replace">Replace the copy here even though it has been edited.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result: 200 when updated or already up to date, 404 when the order has no link to check,
    /// 409 when it has been edited here and <paramref name="replace"/> wasn't given, and 502 when the link couldn't
    /// be read.</returns>
    [HttpPost("Orders/{id}/Update")]
    [Authorize(Policy = AdminPolicy)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<OrderUpdateResult>> UpdateFromLink([FromRoute] string id, [FromQuery] bool replace = false, CancellationToken cancellationToken = default)
    {
        var result = await _updates.UpdateAsync(id, replace, cancellationToken).ConfigureAwait(false);
        return result.State switch
        {
            "NotLinked" => NotFound(),
            "Edited" => Conflict(result),
            "Failed" => StatusCode(StatusCodes.Status502BadGateway, new { result.State, Errors = new[] { result.Error } }),
            _ => Ok(result)
        };
    }

    /// <summary>
    /// Lists the orders bundled with the plugin, grouped, with how much of each is in the library and whether it has
    /// been added (or edited since, or has an update).
    /// </summary>
    /// <returns>Groups of ready-made orders.</returns>
    [HttpGet("ReadyMade")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult GetReadyMade() => Ok(_readyMade.List().Select(g => new { Group = g.Group, g.Orders }));

    /// <summary>
    /// Adds a ready-made order, or updates it to the bundled version. Replacing an order that has been edited here, or
    /// another order with the same id, needs <paramref name="replace"/>.
    /// </summary>
    /// <param name="id">The ready-made order's id.</param>
    /// <param name="replace">Replace an edited copy, or another order with the same id.</param>
    /// <returns>The order's new state, 404 when there's no such ready-made order, or 409 with its state when it would
    /// replace something without <paramref name="replace"/>.</returns>
    [HttpPost("ReadyMade/{id}")]
    [Authorize(Policy = AdminPolicy)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult AddReadyMade([FromRoute] string id, [FromQuery] bool replace = false)
    {
        if (_readyMade.Get(id) is not { } bundled)
        {
            return NotFound();
        }

        var state = ReadyMadeOrders.StateOf(bundled, StoredDefinition(id), _origins.Get(id));
        if (!replace && state is "IdTaken" or "Edited" or "EditedUpdateAvailable")
        {
            return Conflict(new { State = state });
        }

        _service.Save(bundled);
        if (StoredDefinition(id) is { } saved)
        {
            _origins.Set(saved, "ReadyMade", null);
        }

        return Ok(new { State = "Added", Version = bundled.Version ?? 1 });
    }

    /// <summary>
    /// Matches a draft against the library without saving it. The builder calls this as entries
    /// change, so it accepts drafts that don't have an id or name yet and only checks the entries.
    /// </summary>
    /// <param name="draft">The draft order.</param>
    /// <returns>Entry errors, or the matched draft.</returns>
    [HttpPost("Preview")]
    [Authorize(Policy = AdminPolicy)]
    [Consumes(MediaTypeNames.Application.Json)]
    public ActionResult<PreviewResult> Preview([FromBody] WatchOrderDefinition draft)
    {
        var probe = new WatchOrderDefinition
        {
            Id = "preview",
            Name = string.IsNullOrWhiteSpace(draft.Name) ? "Preview" : draft.Name,
            Entries = draft.Entries ?? new List<WatchOrderEntry>()
        };

        var errors = WatchOrderParser.Validate(probe);
        return errors.Count > 0
            ? Ok(new PreviewResult { Errors = errors })
            : Ok(new PreviewResult { Order = _service.Preview(probe) });
    }

    /// <summary>Deletes an order.</summary>
    /// <param name="id">The order id.</param>
    /// <returns>204 on success.</returns>
    [HttpDelete("Orders/{id}")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult DeleteOrder([FromRoute] string id)
    {
        if (!_service.Delete(id))
        {
            return NotFound();
        }

        _origins.Remove(id);
        return NoContent();
    }

    /// <summary>
    /// How everyone is getting on with each order: who's part-way through, stalled, finished or yet to start,
    /// and each user's progress, next item and when they last watched something in it.
    /// </summary>
    /// <returns>One entry per order.</returns>
    [HttpGet("Stats")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult<IEnumerable<OrderStats>> GetStats() => Ok(_stats.GetAll(DateTime.UtcNow));

    /// <summary>Re-matches every order against the library now.</summary>
    /// <returns>204 on success.</returns>
    [HttpPost("Refresh")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult Refresh()
    {
        _service.RefreshAll();
        return NoContent();
    }

    // The order as stored, read back from its file, so fingerprints match what later reads see.
    private WatchOrderDefinition? StoredDefinition(string id) => _service.GetDefinitions().FirstOrDefault(d => d.Id == id);

    private Guid? CurrentUserId()
    {
        var value = User.FindFirst(UserIdClaim)?.Value;
        return Guid.TryParse(value, out var id) ? id : null;
    }

    /// <summary>
    /// The order's own image as viewers see it: an uploaded picture first, then the library item it names (when
    /// that's in the library), then the server's copy of its image link.
    /// </summary>
    private OrderArtwork? ArtworkFor(ResolvedWatchOrder order)
    {
        var stored = _images.Get(order.Id);
        var version = _images.VersionOf(order.Id);
        if (stored is { Kind: "Upload" } && version is not null)
        {
            return new OrderArtwork { PictureVersion = version };
        }

        if (order.ImageItemId is { } itemId)
        {
            return new OrderArtwork { ItemId = itemId };
        }

        return version is null ? null : new OrderArtwork { PictureVersion = version };
    }

    private object ImageStatusFor(WatchOrderDefinition definition)
    {
        var stored = _images.Get(definition.Id);
        var resolved = _service.Get(definition.Id);
        return new
        {
            Uploaded = stored is { Kind: "Upload" },
            Url = definition.Image?.Url,
            HasItem = definition.Image?.HasItem ?? false,
            ItemFound = resolved?.ImageItemId is not null,
            Downloaded = stored is { Kind: "Link", File: not null },
            stored?.Error,
            Version = _images.VersionOf(definition.Id)
        };
    }
}
