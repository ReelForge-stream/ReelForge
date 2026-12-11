using System.Security.Claims;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ReelForge.Services;

namespace ReelForge.Api;

public sealed record PartyCreateRequest(Guid ItemId, long PositionTicks);

public sealed record PartyControlRequest(string Action, long PositionTicks, Guid? ItemId);

public sealed record PartyTextRequest(string? Text);

public sealed record PartyStatusRequest(long PositionTicks, bool Buffering);

public sealed record PartyGuestRequest(string? Name);

public sealed record PartyPreviewDto(string Code, Guid ItemId, string HostName, int People, string? Title, string? Subtitle, Guid? BackdropItemId);

public sealed record PartyGuestDto(string AccessToken, object User, PartySnapshot Party);

/// <summary>Watch parties: start one, join by code or invite link (also as a guest), and stay in sync.</summary>
[ApiController]
[Route("ReelForge/Party")]
[Authorize]
public sealed class PartyController : ControllerBase
{
    private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(25);
    private readonly PartyHub _hub;
    private readonly PartyGuests _guests;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;

    public PartyController(PartyHub hub, PartyGuests guests, ILibraryManager library, IUserManager users)
    {
        _hub = hub;
        _guests = guests;
        _library = library;
        _users = users;
    }

    private Guid UserId => Guid.TryParse(User.FindFirstValue("Jellyfin-UserId"), out var g) ? g : Guid.Empty;

    private string DisplayName => _guests.GuestName(UserId) ?? User.Identity?.Name ?? "Someone";

    /// <summary>The server's clock, so every player agrees on "now".</summary>
    [HttpGet("Time")]
    public ActionResult<object> Time() => new { ServerTimeMs = _hub.NowMs };

    [HttpPost]
    public ActionResult<PartySnapshot> Create([FromBody] PartyCreateRequest req)
    {
        if (_guests.IsGuest(UserId))
        {
            return Problem("Guests can't start a party.", statusCode: 403);
        }

        var libraries = Libraries(req.ItemId);
        if (libraries is null)
        {
            return NotFound(new { error = "That title isn't in your library." });
        }

        return _hub.Create(UserId, DisplayName, req.ItemId, req.PositionTicks, libraries);
    }

    /// <summary>What the invite page shows before someone joins: no sign-in needed, only the code.</summary>
    [HttpGet("{code}/Preview")]
    [AllowAnonymous]
    public ActionResult<PartyPreviewDto> Preview([FromRoute] string code)
    {
        var p = _hub.Preview(code);
        if (p is null)
        {
            return NotFound(new { error = "That watch party has ended or the code is wrong." });
        }

        // Episodes: the show is the title, "S1:E4 · Name" underneath
        var item = _library.GetItemById(p.Value.ItemId);
        string? title = item?.Name;
        string? sub = null;
        Guid? art = item?.Id;
        if (item is MediaBrowser.Controller.Entities.TV.Episode ep)
        {
            art = ep.SeriesId != Guid.Empty ? ep.SeriesId : item.Id;
            title = ep.SeriesName ?? item.Name;
            sub = ep.ParentIndexNumber is int sn && ep.IndexNumber is int en ? $"S{sn}:E{en} · {ep.Name}" : ep.Name;
        }

        return new PartyPreviewDto(code.ToUpperInvariant(), p.Value.ItemId, p.Value.HostName, p.Value.People, title, sub, art);
    }

    /// <summary>Join from an invite link without an account: makes a temporary guest profile and signs it in.</summary>
    [HttpPost("{code}/Guest")]
    [AllowAnonymous]
    public Task<ActionResult<PartyGuestDto>> Guest([FromRoute] string code, [FromBody] PartyGuestRequest req) => Run(async () =>
    {
        var (auth, party) = await _guests.CreateAsync(code, req.Name ?? string.Empty, HttpContext.Connection.RemoteIpAddress?.ToString()).ConfigureAwait(false);
        return new PartyGuestDto(auth.AccessToken, auth.User, party);
    });

    [HttpPost("{code}/Join")]
    public ActionResult<PartySnapshot> Join([FromRoute] string code) => RunSync(() =>
    {
        OwnParty(code);
        return _hub.Join(code, UserId, DisplayName, _guests.IsGuest(UserId));
    });

    /// <summary>Long-poll: returns as soon as something happens after <paramref name="after"/>, or after 25 seconds.</summary>
    [HttpGet("{code}/Events")]
    public Task<ActionResult<PartySnapshot>> Events([FromRoute] string code, [FromQuery] long after, CancellationToken ct) =>
        Run(() =>
        {
            OwnParty(code);
            return _hub.WaitAsync(code, UserId, after, PollTimeout, ct);
        });

    [HttpPost("{code}/Control")]
    public ActionResult<PartySnapshot> Control([FromRoute] string code, [FromBody] PartyControlRequest req) => RunSync(() =>
    {
        OwnParty(code);
        IReadOnlyList<Guid>? itemLibraries = null;
        if (req.Action == "item" && req.ItemId is Guid id)
        {
            itemLibraries = Libraries(id) ?? throw new PartyException("That title isn't in the library.", 404);
        }

        return _hub.Control(code, UserId, req.Action, req.PositionTicks, req.ItemId, itemLibraries);
    });

    [HttpPost("{code}/Chat")]
    public ActionResult Chat([FromRoute] string code, [FromBody] PartyTextRequest req) => RunVoid(() =>
    {
        OwnParty(code);
        _hub.Chat(code, UserId, req.Text ?? string.Empty);
    });

    [HttpPost("{code}/React")]
    public ActionResult React([FromRoute] string code, [FromBody] PartyTextRequest req) => RunVoid(() =>
    {
        OwnParty(code);
        _hub.React(code, UserId, req.Text ?? string.Empty);
    });

    [HttpPost("{code}/Status")]
    public ActionResult Status([FromRoute] string code, [FromBody] PartyStatusRequest req) => RunVoid(() =>
    {
        OwnParty(code);
        _hub.Status(code, UserId, req.PositionTicks, req.Buffering);
    });

    [HttpPost("{code}/Leave")]
    public async Task<ActionResult> Leave([FromRoute] string code)
    {
        _hub.Leave(code, UserId);
        if (string.Equals(_guests.GuestCode(UserId), code, StringComparison.OrdinalIgnoreCase))
        {
            await _guests.RemoveGuestAsync(UserId).ConfigureAwait(false);
        }

        return NoContent();
    }

    [HttpDelete("{code}")]
    public ActionResult End([FromRoute] string code) => RunVoid(() =>
    {
        if (!_hub.End(code, UserId, User.IsInRole("Administrator")))
        {
            throw new PartyException("That watch party has already ended.", 404);
        }
    });

    /// <summary>A guest profile only works for the party it was made for.</summary>
    private void OwnParty(string code)
    {
        var own = _guests.GuestCode(UserId);
        if (own is not null && !string.Equals(own, code, StringComparison.OrdinalIgnoreCase))
        {
            throw new PartyException("Join the party first.", 403);
        }
    }

    /// <summary>
    /// The library folders an item is in that the caller can see (guest profiles get access to exactly these), or
    /// null if the caller can't see the item.
    /// </summary>
    private IReadOnlyList<Guid>? Libraries(Guid itemId)
    {
        var item = _library.GetItemById(itemId);
        var user = _users.GetUserById(UserId);
        if (item is null || user is null || !item.IsVisible(user))
        {
            return null;
        }

        var policy = _users.GetUserDto(user, null).Policy;
        var folders = _library.GetCollectionFolders(item)
            .Select(f => f.Id)
            .Where(id => policy.EnableAllFolders || policy.EnabledFolders.Contains(id))
            .ToList();
        return folders.Count == 0 ? null : folders;
    }

    private ActionResult<T> RunSync<T>(Func<T> f)
    {
        try
        {
            return f();
        }
        catch (PartyException ex)
        {
            return StatusCode(ex.Status, new { error = ex.Message });
        }
    }

    private ActionResult RunVoid(Action f)
    {
        try
        {
            f();
            return NoContent();
        }
        catch (PartyException ex)
        {
            return StatusCode(ex.Status, new { error = ex.Message });
        }
    }

    private async Task<ActionResult<T>> Run<T>(Func<Task<T>> f)
    {
        try
        {
            return await f().ConfigureAwait(false);
        }
        catch (PartyException ex)
        {
            return StatusCode(ex.Status, new { error = ex.Message });
        }
    }
}
