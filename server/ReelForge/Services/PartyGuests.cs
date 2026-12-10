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
    private List<PartyGuestRecord> _guests;
    private Timer? _timer;

    public PartyGuests(PartyHub hub, IUserManager users, ISessionManager sessions, ILogger<PartyGuests> logger)
    {
        _hub = hub;
        _users = users;
        _sessions = sessions;
        _logger = logger;
        _path = Path.Combine(Plugin.Instance?.DataDirectory ?? Path.GetTempPath(), "party-guests.json");
        _guests = Load();
        _hub.Ended += code => _ = RemovePartyGuestsAsync(code);
    }

    public bool IsGuest(Guid userId) => _guests.Any(g => g.UserId == userId);

    /// <summary>Makes a guest profile for <paramref name="name"/>, signs it in and adds it to the party.</summary>
    public async Task<(AuthenticationResult Auth, PartySnapshot Party)> CreateAsync(string code, string name, string? remoteIp)
    {
        name = CleanName(name);
        var libraries = _hub.Libraries(code) ?? throw new PartyException("That watch party has ended or the code is wrong.", 404);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            while (_recent.Count > 0 && now - _recent.Peek() > TimeSpan.FromMinutes(1))
            {
                _recent.Dequeue();
            }

            if (_recent.Count >= 15)
            {
                throw new PartyException("Too many people joined at once. Try again in a minute.", 429);
            }

            if (_guests.Count(g => string.Equals(g.Code, code, StringComparison.OrdinalIgnoreCase)) >= MaxGuestsPerParty)
            {
                throw new PartyException("This party has as many guests as it can take.", 409);
            }

            _recent.Enqueue(now);
            string username = "rf-guest-" + RandomNumberGenerator.GetHexString(8, lowercase: true);
            string password = RandomNumberGenerator.GetHexString(32, lowercase: true);
            var user = await _users.CreateUserAsync(username).ConfigureAwait(false);
            try
            {
                var policy = _users.GetUserDto(user, remoteIp).Policy;
                policy.IsAdministrator = false;
                policy.IsHidden = true; // never on the "Who's watching?" screen
                policy.IsDisabled = false;
                policy.EnableAllFolders = false;
                policy.EnabledFolders = libraries.ToArray();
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
                policy.EnableRemoteAccess = true; // guests are often outside the house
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

                _guests.Add(new PartyGuestRecord(user.Id, code.ToUpperInvariant(), name, now));
                Save();
                var party = _hub.Join(code, user.Id, name, isGuest: true);
                _logger.LogInformation("ReelForge: guest {Name} joined watch party {Code}", name, code);
                return (auth, party);
            }
            catch
            {
                await _users.DeleteUserAsync(user.Id).ConfigureAwait(false);
                _guests.RemoveAll(g => g.UserId == user.Id);
                Save();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public string? GuestName(Guid userId) => _guests.FirstOrDefault(g => g.UserId == userId)?.Name;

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
            var stale = _guests.Where(g => !live.Contains(g.Code) || now - g.CreatedUtc > MaxGuestAge).Select(g => g.UserId).ToList();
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
        foreach (var g in _guests.Where(g => string.Equals(g.Code, code, StringComparison.OrdinalIgnoreCase)).ToList())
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

            _guests.RemoveAll(g => g.UserId == userId);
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
            File.WriteAllText(tmp, JsonSerializer.Serialize(_guests, Json));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ReelForge: could not save {Path}", _path);
        }
    }
}
