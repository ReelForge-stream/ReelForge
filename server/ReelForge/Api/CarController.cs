using System.ComponentModel.DataAnnotations;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ReelForge.Core;
using ReelForge.Services;

namespace ReelForge.Api;

public sealed record CarSettingsDto(double AllowanceHours, IReadOnlyList<string> Ratings);

public sealed record CarCatalogEntryDto(Guid Id, string Name, string Kind, int? Year, string Rating, double? RuntimeMinutes, string? Overview, string PosterUrl);

public sealed record CarCatalogDto(IReadOnlyList<CarCatalogEntryDto> Items, int Total);

public sealed record CarEpisodeDto(Guid Id, string Name, int? Episode, double RuntimeMinutes);

public sealed record CarSeasonDto(Guid? Id, int? Season, string Name, double RuntimeMinutes, IReadOnlyList<CarEpisodeDto> Episodes);

public sealed record CarSeriesDto(Guid Id, string Name, string Rating, string PosterUrl, IReadOnlyList<CarSeasonDto> Seasons);

public sealed record CarItemDto(
    Guid ItemId,
    string Title,
    string Kind,
    Guid? SeriesId,
    string? SeriesName,
    int? Season,
    int? Episode,
    double DurationSeconds,
    IReadOnlyList<string> Kids,
    CarFileState State,
    double Progress,
    int? EtaSeconds,
    long SizeBytes,
    string? Error,
    bool OnPlayer,
    string PosterUrl);

public sealed record CarKidDto(string Kid, double UsedHours, double AllowanceHours, int Titles);

public sealed record CarDeviceDto(string Name, DateTime LastSeenUtc, int Titles, long FreeBytes, long TotalBytes, string? Version);

/// <summary>Problem: why no car copies can be made right now (they wait meanwhile), or null.</summary>
public sealed record CarListDto(double AllowanceHours, IReadOnlyList<CarKidDto> Kids, IReadOnlyList<CarItemDto> Items, IReadOnlyList<CarDeviceDto> Devices, string? Problem = null);

/// <summary>Name and Color (#rrggbb) are optional: FamilyHub sends them so the car screen can show who's who.</summary>
/// <summary>AnyRating: a grown-up picking (FamilyHub's Settings) may pick any rating; kids get G to PG.</summary>
public sealed record CarPickRequest([Required] string Kid, [Required] Guid ItemId, string? Name = null, string? Color = null, bool AnyRating = false);

public sealed record CarManifestItemDto(
    Guid ItemId,
    string Title,
    string Kind,
    Guid? SeriesId,
    string? SeriesName,
    int? Season,
    int? Episode,
    double DurationSeconds,
    long SizeBytes,
    string Sha256,
    string FileUrl,
    string PosterUrl,
    IReadOnlyList<string> Kids);

public sealed record CarKidRequest([Required] string Kid, string? Name, string? Color);

/// <summary>A kid on the car screen. Name and Color are null until FamilyHub has sent them.</summary>
public sealed record CarManifestKidDto(string Kid, string? Name, string? Color);

public sealed record CarManifestDto(DateTime GeneratedUtc, IReadOnlyList<CarManifestItemDto> Items, int Pending, IReadOnlyList<CarManifestKidDto> Kids);

public sealed record CarDeviceReport([Required] string Name, IReadOnlyList<Guid>? HaveItemIds, long FreeBytes, long TotalBytes, string? Version, IReadOnlyDictionary<string, string>? HaveSha256 = null);

/// <summary>Where car copies are kept, and whether the server's copy goes once the car has it.</summary>
public sealed record CarStorageRequest(string? Folder, bool FreeAfterDelivery);

/// <summary>
/// Car Trip API, used by FamilyHub (kids pick shows) and the Backseat Cinema player (downloads them).
/// Both sign in with a server API key (Dashboard → API Keys), so everything here needs admin rights.
/// </summary>
[ApiController]
[Route("ReelForge/Car")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class CarController : ControllerBase
{
    private readonly CarTripService _car;
    private readonly LibraryReader _reader;
    private readonly ILibraryManager _library;

    public CarController(CarTripService car, LibraryReader reader, ILibraryManager library)
    {
        _car = car;
        _reader = reader;
        _library = library;
    }

    [HttpGet("Settings")]
    public CarSettingsDto Settings() => new(CarTripService.AllowanceHours, CarTripService.Ratings.Order().ToList());

    /// <summary>Movies and series kids are allowed to pick (G to PG by default), with posters; every rating with anyRating (grown-ups).</summary>
    [HttpGet("Catalog")]
    public CarCatalogDto Catalog([FromQuery] string? search, [FromQuery] string? kind, [FromQuery] int start = 0, [FromQuery] int limit = 60, [FromQuery] bool anyRating = false)
    {
        var types = kind?.ToLowerInvariant() switch
        {
            "movie" => new[] { BaseItemKind.Movie },
            "series" => new[] { BaseItemKind.Series },
            _ => new[] { BaseItemKind.Movie, BaseItemKind.Series },
        };
        var query = new InternalItemsQuery { IncludeItemTypes = types, IsVirtualItem = false, Recursive = true };
        if (!string.IsNullOrWhiteSpace(search))
        {
            query.SearchTerm = search.Trim();
        }

        var allowed = CarTripService.Ratings;
        var all = _library.GetItemList(query)
            .Where(i => anyRating || CarTrip.IsAllowed(i.OfficialRating, allowed))
            .OrderBy(i => i.SortName ?? i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var page = all.Skip(Math.Max(0, start)).Take(Math.Clamp(limit, 1, 200)).Select(i => new CarCatalogEntryDto(
            i.Id,
            i.Name,
            i is Series ? "series" : "movie",
            i.ProductionYear,
            CarTrip.NormalizeRating(i.OfficialRating) ?? string.Empty,
            i is Movie && i.RunTimeTicks is { } t ? Math.Round(TimeSpan.FromTicks(t).TotalMinutes) : null,
            Short(i.Overview),
            Poster(i.Id))).ToList();
        return new CarCatalogDto(page, all.Count);
    }

    /// <summary>A series' seasons and episodes, for picking a whole season or single episodes.</summary>
    [HttpGet("Catalog/{seriesId}/Episodes")]
    public ActionResult<CarSeriesDto> Episodes([FromRoute] Guid seriesId, [FromQuery] bool anyRating = false)
    {
        if (_library.GetItemById(seriesId) is not Series series || !(anyRating || CarTrip.IsAllowed(series.OfficialRating, CarTripService.Ratings)))
        {
            return NotFound();
        }

        var seasons = EpisodesOf(series.Id)
            .GroupBy(e => e.ParentIndexNumber)
            .OrderBy(g => g.Key ?? int.MaxValue)
            .Select(g =>
            {
                var eps = g.OrderBy(e => e.IndexNumber ?? int.MaxValue)
                    .Select(e => new CarEpisodeDto(e.Id, e.Name, e.IndexNumber, Minutes(e.RunTimeTicks)))
                    .ToList();
                var first = g.First();
                string name = g.Key is { } n ? (n == 0 ? "Specials" : $"Season {n}") : "Episodes";
                return new CarSeasonDto(first.SeasonId == Guid.Empty ? null : first.SeasonId, g.Key, name, Math.Round(eps.Sum(e => e.RuntimeMinutes)), eps);
            })
            .ToList();
        return new CarSeriesDto(series.Id, series.Name, CarTrip.NormalizeRating(series.OfficialRating) ?? string.Empty, Poster(series.Id), seasons);
    }

    /// <summary>Everyone's picks with their status, or one kid's when <paramref name="kid"/> is given.</summary>
    [HttpGet("Picks")]
    public ActionResult<CarListDto> Picks([FromQuery] string? kid)
    {
        if (kid is not null && !CarTrip.IsValidKid(kid))
        {
            return BadRequest("Kid ids use letters, numbers, dots, dashes and underscores (up to 64).");
        }

        var items = _car.Items();
        var devices = _car.Devices();
        var onPlayer = devices.SelectMany(d => d.HaveItemIds).ToHashSet();
        var kids = (kid is null ? items.SelectMany(i => i.Kids) : [kid])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(k => new CarKidDto(
                k,
                Math.Round(TimeSpan.FromTicks(items.Where(i => i.PickedBy(k)).Sum(i => i.DurationTicks)).TotalHours, 2),
                CarTripService.AllowanceHours,
                items.Count(i => i.PickedBy(k))))
            .ToList();
        var shown = items.Where(i => kid is null || i.PickedBy(kid))
            .OrderBy(i => i.SeriesName ?? i.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.SeasonNumber).ThenBy(i => i.EpisodeNumber)
            .Select(i => ToDto(i, onPlayer.Contains(i.ItemId)))
            .ToList();
        var deviceDtos = devices.Select(d => new CarDeviceDto(d.Name, d.LastSeenUtc, d.HaveItemIds.Count, d.FreeBytes, d.TotalBytes, d.Version)).ToList();
        return new CarListDto(CarTripService.AllowanceHours, kids, shown, deviceDtos, _car.Problem);
    }

    /// <summary>Adds a movie, an episode or a whole season to a kid's picks. All or nothing against their allowance.</summary>
    [HttpPost("Picks")]
    public ActionResult<IReadOnlyList<CarItemDto>> Pick([FromBody] CarPickRequest req)
    {
        if (!CarTrip.IsValidKid(req.Kid))
        {
            return BadRequest("Kid ids use letters, numbers, dots, dashes and underscores (up to 64).");
        }

        var item = _library.GetItemById(req.ItemId);
        if (item is null)
        {
            return NotFound();
        }

        var allowed = CarTripService.Ratings;
        bool Allowed(string? rating) => req.AnyRating || CarTrip.IsAllowed(rating, allowed);
        IReadOnlyList<BaseItem> titles;
        switch (item)
        {
            case Movie m:
                if (!Allowed(m.OfficialRating))
                {
                    return StatusCode(403, "That one isn't on the kids' list.");
                }

                titles = [m];
                break;
            case Episode e:
                if (!Allowed(e.Series?.OfficialRating ?? e.OfficialRating))
                {
                    return StatusCode(403, "That one isn't on the kids' list.");
                }

                titles = [e];
                break;
            case Season s:
                if (!Allowed(s.Series?.OfficialRating))
                {
                    return StatusCode(403, "That one isn't on the kids' list.");
                }

                titles = EpisodesOf(s.SeriesId).Where(ep => ep.SeasonId == s.Id).OrderBy(ep => ep.IndexNumber ?? int.MaxValue).ToList<BaseItem>();
                break;
            case Series:
                return BadRequest("Pick a season or some episodes, not the whole show.");
            default:
                return BadRequest("Only movies, episodes and seasons can go in the car.");
        }

        var files = titles.Select(t => _reader.ReadVersions(t.Id).FirstOrDefault()).OfType<MediaFile>().ToList();
        if (files.Count == 0)
        {
            return NotFound("There's no video file for that yet.");
        }

        _car.SetKid(req.Kid, req.Name, req.Color);
        try
        {
            var devices = _car.Devices().SelectMany(d => d.HaveItemIds).ToHashSet();
            return _car.Add(req.Kid, files).Select(i => ToDto(i, devices.Contains(i.ItemId))).ToList();
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(ex.Message);
        }
    }

    /// <summary>FamilyHub sends the kids' names and colours (also for picks made before it sent them with each pick).</summary>
    [HttpPost("Kids")]
    public ActionResult SetKids([FromBody] IReadOnlyList<CarKidRequest> kids)
    {
        if (kids.Count > 50 || kids.Any(k => !CarTrip.IsValidKid(k.Kid)))
        {
            return BadRequest("Kid ids use letters, numbers, dots, dashes and underscores (up to 64).");
        }

        foreach (var k in kids)
        {
            _car.SetKid(k.Kid, k.Name, k.Color);
        }

        return NoContent();
    }

    [HttpDelete("Picks/{itemId}")]
    public ActionResult Unpick([FromRoute] Guid itemId, [FromQuery, Required] string kid) =>
        CarTrip.IsValidKid(kid) && _car.Remove(kid, itemId) ? NoContent() : NotFound();

    /// <summary>For the player: every car copy that's ready, in pick order, with its size and SHA-256 so downloads can be checked.</summary>
    [HttpGet("Manifest")]
    public CarManifestDto Manifest()
    {
        var items = _car.Items();
        // In pick order (a season's episodes in order): the player downloads in this order, first picks first.
        // Copies the server let go of (every player has them) stay listed, so the players keep them.
        var ready = items.Where(_car.InManifest)
            .OrderBy(i => i, PickOrder.Instance)
            .Select(i => new CarManifestItemDto(
                i.ItemId,
                i.Title,
                Kind(i),
                i.SeriesId,
                i.SeriesName,
                i.SeasonNumber,
                i.EpisodeNumber,
                TimeSpan.FromTicks(i.DurationTicks).TotalSeconds,
                i.SizeBytes,
                i.Sha256!,
                $"/ReelForge/Car/Files/{i.ItemId:N}",
                Poster(i.SeriesId ?? i.ItemId),
                i.Kids))
            .ToList();
        // Everyone with a show on the player, in the order they first picked, with their name and colour.
        var known = _car.Kids();
        var kids = ready.SelectMany(i => i.Kids).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(k => known.TryGetValue(k, out var p) ? new CarManifestKidDto(k, p.Name, p.Color) : new CarManifestKidDto(k, null, null))
            .ToList();
        return new CarManifestDto(DateTime.UtcNow, ready, items.Count - ready.Count, kids);
    }

    /// <summary>A finished car copy. Supports range requests, so an interrupted download resumes.</summary>
    [HttpGet("Files/{itemId}")]
    public ActionResult File([FromRoute] Guid itemId) =>
        _car.ReadyFile(itemId) is { } path
            ? PhysicalFile(path, "video/mp4", itemId.ToString("N") + ".mp4", enableRangeProcessing: true)
            : NotFound();

    /// <summary>The player says what it has, so FamilyHub can show "in the car" next to each pick.</summary>
    [HttpPost("Devices")]
    public ActionResult Report([FromBody] CarDeviceReport report)
    {
        if (!CarTrip.IsValidKid(report.Name))
        {
            return BadRequest("Device names use letters, numbers, dots, dashes and underscores (up to 64).");
        }

        _car.ReportDevice(new CarDevice
        {
            Name = report.Name,
            HaveItemIds = report.HaveItemIds?.Distinct().Take(5000).ToList() ?? [],
            FreeBytes = Math.Max(0, report.FreeBytes),
            TotalBytes = Math.Max(0, report.TotalBytes),
            Version = report.Version is { Length: <= 40 } v ? v : null,
            HaveSha256 = (report.HaveSha256 ?? new Dictionary<string, string>())
                .Take(5000)
                .Where(p => p.Value is { Length: 64 })
                .Select(p => (Ok: Guid.TryParse(p.Key, out var id), Id: id, Sha: p.Value.ToLowerInvariant()))
                .Where(p => p.Ok)
                .GroupBy(p => p.Id)
                .ToDictionary(g => g.Key, g => g.First().Sha),
        });
        return NoContent();
    }

    /// <summary>Where the car copies are, how much room they take here, and how much was freed because the car has them.</summary>
    [HttpGet("Storage")]
    public CarStorage Storage() => _car.Storage();

    /// <summary>Moves the car copies to another folder (in the background) and turns freeing on or off.</summary>
    [HttpPost("Storage")]
    public ActionResult<CarStorage> SaveStorage([FromBody] CarStorageRequest req)
    {
        string folder = req.Folder?.Trim() ?? string.Empty;
        if (folder.Length > 0)
        {
            if (!Path.IsPathFullyQualified(folder))
            {
                return BadRequest("Use a full path, like D:\\ReelForge\\Car or \\\\nas\\media\\car.");
            }

            try
            {
                Directory.CreateDirectory(folder);
                string probe = Path.Combine(folder, ".reelforge-write-test");
                System.IO.File.WriteAllText(probe, "ok");
                System.IO.File.Delete(probe);
            }
            catch (Exception ex)
            {
                return BadRequest($"The server can't write to {folder}: {ex.Message}");
            }
        }

        var c = Plugin.Instance!.Configuration;
        c.CarFilesFolder = folder;
        c.CarFreeAfterDelivery = req.FreeAfterDelivery;
        Plugin.Instance.SaveConfiguration();
        _car.SettingsChanged();
        return _car.Storage();
    }

    private List<Episode> EpisodesOf(Guid seriesId) =>
        _library.GetItemList(new InternalItemsQuery
        {
            AncestorIds = [seriesId],
            IncludeItemTypes = [BaseItemKind.Episode],
            IsVirtualItem = false,
            Recursive = true,
        }).OfType<Episode>().ToList();

    private static CarItemDto ToDto(CarItem i, bool onPlayer) => new(
        i.ItemId,
        i.Title,
        Kind(i),
        i.SeriesId,
        i.SeriesName,
        i.SeasonNumber,
        i.EpisodeNumber,
        TimeSpan.FromTicks(i.DurationTicks).TotalSeconds,
        i.Kids,
        i.State,
        Math.Round(i.Progress, 3),
        i.EtaSeconds,
        i.State == CarFileState.Ready ? i.SizeBytes : i.EstimatedBytes,
        i.Error,
        onPlayer,
        Poster(i.SeriesId ?? i.ItemId));

    private static string Kind(CarItem i) => i.Kind == MediaKind.Episode ? "episode" : "movie";

    private static string Poster(Guid id) => $"/Items/{id:N}/Images/Primary?maxHeight=480";

    private static double Minutes(long? ticks) => ticks is { } t ? Math.Round(TimeSpan.FromTicks(t).TotalMinutes, 1) : 0;

    private static string? Short(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Length <= 240 ? text : text[..237].TrimEnd() + "…";
}
