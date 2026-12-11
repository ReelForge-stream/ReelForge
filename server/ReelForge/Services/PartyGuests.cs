using System.Security.Cryptography;
using System.Text.Json;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ReelForge.Services;

/// <summary>A temporary profile made for someone who joined a watch party from an invite link.</summary>
public sealed record PartyGuestRecord(Guid UserId, string Code, string Name, DateTimeOffset CreatedUtc);

/// <summary>
/// Guest profiles for watch-party invite links, and the background job that tidies parties and guests up.
/// A guest gets a hidden, throwaway profile that can only see the libraries the party's title is in, can't
/// download, change settings or control other people's devices, and is deleted when the party ends (or after a
/// day at most, also across restarts).
/// </summary>
public sealed class PartyGuests : IHostedService, IDisposable
{
    public static readonly TimeSpan MaxGuestAge = TimeSpan.FromHours(24);
    private const int MaxGuestsPerParty = PartyHub.MaxMembers;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly PartyHub _hub;
    private readonly IUserManager _users;
    private readonly ISessionManager _sessions;
    private readonly ILogger<PartyGuests> _logger;
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<DateTimeOffset> _recent = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _recentByIp = new(StringComparer.Ordinal);
    private readonly object _list = new(); // guards _guests (read on every party request)
    private readonly List<PartyGuestRecord> _guests;
    private Timer? _timer;

    public PartyGuests(PartyHub hub, IUserManager users, ISessionManager sessions, ILogger<PartyGuests> logger)
    {
        _hub = hub;
        _users = users;
        _sessions = sessions;
        _logger = logger;
        _path = Path.Combine(Plugin.Instance?.DataDirectory ?? Path.GetTempPath(), "party-guests.json");
        _guests = Load();
        _hub.Ended += code => _ = Task.Run(async () =>
        {
            try
            {
                await RemovePartyGuestsAsync(code).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ReelForge: removing guests of party {Code} failed; the cleanup job retries", code);
            }
        });
    }

    public bool IsGuest(Guid userId) => GuestCode(userId) is not null;

    /// <summary>The party a guest profile belongs to (it can't be used for any other), or null for a normal profile.</summary>
    public string? GuestCode(Guid userId)
    {
        lock (_list)
        {
            return _guests.FirstOrDefault(g => g.UserId == userId)?.Code;
        }
    }

    private List<PartyGuestRecord> Guests()
    {
        lock (_list)
        {
            return _guests.ToList();
        }
    }

    /// <summary>Makes a guest profile for <paramref name="name"/>, signs it in and adds it to the party.</summary>
    public async Task<(AuthenticationResult Auth, PartySnapshot Party)> CreateAsync(string code, string name, string? remoteIp)
    {
        name = CleanName(name);
        var basis = _hub.GuestBasis(code) ?? throw new PartyException("That watch party has ended or the code is wrong.", 404);
        var host = _users.GetUserById(basis.HostId);
        var hostPolicy = host is null ? null : _users.GetUserDto(host, remoteIp).Policy;
        if (hostPolicy is null || hostPolicy.IsDisabled)
        {
            throw new PartyException("That watch party has ended or the code is wrong.", 404);
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            while (_recent.Count > 0 && now - _recent.Peek() > TimeSpan.FromMinutes(1))
            {
                _recent.Dequeue();
            }

            // Per address: a handful a minute (a family behind one router). Overall: a generous ceiling.
            string ipKey = remoteIp ?? "?";
            if (!_recentByIp.TryGetValue(ipKey, out var mine))
            {
                _recentByIp[ipKey] = mine = new Queue<DateTimeOffset>();
            }

            while (mine.Count > 0 && now - mine.Peek() > TimeSpan.FromMinutes(1))
            {
                mine.Dequeue();
            }

            foreach (var k in _recentByIp.Where(kv => kv.Value.Count == 0 && kv.Key != ipKey).Select(kv => kv.Key).ToList())
            {
                _recentByIp.Remove(k);
            }

            if (mine.Count >= 6 || _recent.Count >= 60)
            {
                throw new PartyException("Too many people joined at once. Try again in a minute.", 429);
            }

            if (Guests().Count(g => string.Equals(g.Code, code, StringComparison.OrdinalIgnoreCase)) >= MaxGuestsPerParty)
            {
                throw new PartyException("This party has as many guests as it can take.", 409);
            }

            _recent.Enqueue(now);
            mine.Enqueue(now);
            string username = "rf-guest-" + RandomNumberGenerator.GetHexString(8, lowercase: true);
            string password = RandomNumberGenerator.GetHexString(32, lowercase: true);
            var user = await _users.CreateUserAsync(username).ConfigureAwait(false);
            // Remember it straight away, so a crash part-way through still gets it deleted later
            lock (_list)
            {
                _guests.Add(new PartyGuestRecord(user.Id, code.ToUpperInvariant(), name, now));
            }

            Save();
            try
            {
                var policy = _users.GetUserDto(user, remoteIp).Policy;
                policy.IsDisabled = true; // until it's fully set up
                await _users.UpdatePolicyAsync(user.Id, policy).ConfigureAwait(false);
                policy.IsAdministrator = false;
                policy.IsHidden = true; // never on the "Who's watching?" screen
                policy.IsDisabled = false;
                policy.EnableAllFolders = false;
                policy.EnabledFolders = basis.Libraries.ToArray();
                // A guest never gets more than the person who invited them: same age rating, tags, hours and remote access
                policy.MaxParentalRating = hostPolicy.MaxParentalRating;
                policy.BlockedTags = hostPolicy.BlockedTags;
                policy.AllowedTags = hostPolicy.AllowedTags;
                policy.BlockUnratedItems = hostPolicy.BlockUnratedItems;
                policy.AccessSchedules = hostPolicy.AccessSchedules;
                policy.EnableAllChannels = false;
                policy.EnabledChannels = [];
                policy.EnableAllDevices = true;
                policy.EnableContentDownloading = false;
                policy.EnableContentDeletion = false;
                policy.EnableContentDeletionFromFolders = [];
                policy.EnableRemoteControlOfOtherUsers = false;
                policy.EnableSharedDeviceControl = false;
                policy.EnableLiveTvAccess = false;
                policy.EnableLiveTvManagement = false;
                policy.EnablePublicSharing = false;
                policy.EnableUserPreferenceAccess = false;
                policy.EnableCollectionManagement = false;
                policy.EnableSubtitleManagement = false;
                policy.EnableLyricManagement = false;
                policy.EnableRemoteAccess = hostPolicy.EnableRemoteAccess;
                policy.EnableMediaPlayback = true;
                policy.EnableAudioPlaybackTranscoding = true;
                policy.EnableVideoPlaybackTranscoding = true;
                policy.EnablePlaybackRemuxing = true;
                policy.MaxActiveSessions = 2;
                await _users.UpdatePolicyAsync(user.Id, policy).ConfigureAwait(false);
                await _users.ChangePassword(user.Id, password).ConfigureAwait(false);

                var auth = await _sessions.AuthenticateNewSession(new AuthenticationRequest
                {
                    Username = username,
                    Password = password,
                    App = "ReelForge watch party",
                    AppVersion = Api.AgentApiController.ServerVersion,
                    DeviceId = "rf-party-" + RandomNumberGenerator.GetHexString(12, lowercase: true),
                    DeviceName = "Watch party guest",
                    RemoteEndPoint = remoteIp,
                }).ConfigureAwait(false);

                var party = _hub.Join(code, user.Id, name, isGuest: true);
                _logger.LogInformation("ReelForge: guest {Name} joined watch party {Code}", name, code);
                return (auth, party);
            }
            catch
            {
                try
                {
                    await _users.DeleteUserAsync(user.Id).ConfigureAwait(false);
                    lock (_list)
                    {
                        _guests.RemoveAll(g => g.UserId == user.Id);
                    }

                    Save();
                }
                catch (Exception ex)
                {
                    // Stays on the list: the cleanup job tries again
                    _logger.LogWarning(ex, "ReelForge: could not remove half-made guest {Id}", user.Id);
                }

                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public string? GuestName(Guid userId)
    {
        lock (_list)
        {
            return _guests.FirstOrDefault(g => g.UserId == userId)?.Name;
        }
    }

    /// <summary>A guest pressed Leave: their profile goes now (a new one is made if they come back).</summary>
    public Task RemoveGuestAsync(Guid userId) => IsGuest(userId) ? RemoveAsync(userId) : Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer = new Timer(_ => _ = TickAsync(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _gate.Dispose();
    }

    internal static string CleanName(string? name)
    {
        var s = new string((name ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (s.Length == 0)
        {
            throw new PartyException("Type your name so people know who joined.");
        }

        return s.Length > 30 ? s[..30].TrimEnd() : s;
    }

    private async Task TickAsync()
    {
        try
        {
            _hub.Sweep();
            var live = _hub.LiveCodes();
            var now = DateTimeOffset.UtcNow;
            var stale = Guests().Where(g => !live.Contains(g.Code) || now - g.CreatedUtc > MaxGuestAge).Select(g => g.UserId).ToList();
            foreach (var id in stale)
            {
                await RemoveAsync(id).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ReelForge: watch party cleanup failed");
        }
    }

    private async Task RemovePartyGuestsAsync(string code)
    {
        foreach (var g in Guests().Where(g => string.Equals(g.Code, code, StringComparison.OrdinalIgnoreCase)))
        {
            await RemoveAsync(g.UserId).ConfigureAwait(false);
        }
    }

    private async Task RemoveAsync(Guid userId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_users.GetUserById(userId) is not null)
            {
                await _users.DeleteUserAsync(userId).ConfigureAwait(false); // also signs the guest out
            }

            lock (_list)
            {
                _guests.RemoveAll(g => g.UserId == userId);
            }

            Save();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ReelForge: could not remove watch party guest {Id}", userId);
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<PartyGuestRecord> Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                return JsonSerializer.Deserialize<List<PartyGuestRecord>>(File.ReadAllText(_path)) ?? new();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ReelForge: could not read {Path}", _path);
        }

        return new();
    }

    private void Save()
    {
        try
        {
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Guests(), Json));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ReelForge: could not save {Path}", _path);
        }
    }
}
