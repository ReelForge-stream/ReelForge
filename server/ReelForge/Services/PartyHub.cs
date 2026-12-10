using System.Security.Cryptography;

namespace ReelForge.Services;

/// <summary>Someone in a watch party.</summary>
public sealed class PartyMember
{
    public required Guid UserId { get; init; }

    public required string Name { get; set; }

    public bool IsGuest { get; init; }

    public bool IsHost { get; init; }

    public DateTimeOffset JoinedUtc { get; init; }

    public DateTimeOffset LastSeenUtc { get; set; }

    public long PositionTicks { get; set; }

    public bool Buffering { get; set; }

    public bool Left { get; set; }

    /// <summary>Gets or sets a value indicating whether they pressed Leave (not just went quiet): no silent rejoin.</summary>
    public bool LeftOnPurpose { get; set; }

    internal DateTimeOffset LastChatUtc { get; set; }

    internal DateTimeOffset LastReactUtc { get; set; }
}

/// <summary>Something that happened in a party: playback changed, a chat message, a reaction, someone came or went.</summary>
public sealed record PartyEvent(long Seq, string Type, string By, Guid ByUserId, long AtMs, string? Text = null, bool? Playing = null, long? PositionTicks = null, Guid? ItemId = null);

/// <summary>What everyone in the party should be seeing right now, plus what happened since the caller last asked.</summary>
public sealed record PartySnapshot(
    string Code,
    Guid ItemId,
    Guid HostUserId,
    bool Playing,
    long PositionTicks,
    long UpdatedMs,
    long ServerTimeMs,
    long Seq,
    bool Ended,
    IReadOnlyList<PartyEvent> Events,
    IReadOnlyList<PartyMemberDto> Members);

public sealed record PartyMemberDto(Guid UserId, string Name, bool IsGuest, bool IsHost, long PositionTicks, bool Buffering);

/// <summary>Why a party request was refused, in words the person can act on.</summary>
public sealed class PartyException : Exception
{
    public PartyException(string message, int status = 400)
        : base(message) => Status = status;

    public int Status { get; }
}

/// <summary>
/// Watch parties: several people (signed in, or guests from an invite link) watching the same thing at the same
/// moment. The server keeps one playback state per party (playing or paused, at which position, as of when);
/// each browser works out where it should be from that and the server's clock, and corrects itself. Anyone can
/// play, pause, seek or move to the next episode. Chat and reactions ride along on the same event stream, which
/// clients read by long-polling (works through Cloudflare and any proxy, no WebSocket needed).
/// Parties live in memory: a server restart ends them.
/// </summary>
public sealed class PartyHub
{
    public const int MaxChat = 500;
    public const int MaxMembers = 20;
    public static readonly TimeSpan MemberTimeout = TimeSpan.FromSeconds(75);
    public static readonly TimeSpan EmptyPartyTimeout = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MaxPartyAge = TimeSpan.FromHours(12);
    public static readonly string[] Reactions = ["😂", "😮", "❤️", "👏", "🔥", "😱", "😭", "👀"];

    // No 0/O, 1/I/L: codes get read out loud and typed on phones
    private const string CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int KeepEvents = 300;

    private readonly object _gate = new();
    private readonly Dictionary<string, Party> _parties = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset> _now;

    public PartyHub()
        : this(() => DateTimeOffset.UtcNow)
    {
    }

    internal PartyHub(Func<DateTimeOffset> now) => _now = now;

    /// <summary>Raised (outside the lock) when a party ends, so its guest profiles can be removed.</summary>
    public event Action<string>? Ended;

    public long NowMs => _now().ToUnixTimeMilliseconds();

    public PartySnapshot Create(Guid hostId, string hostName, Guid itemId, long positionTicks, IReadOnlyList<Guid> libraries)
    {
        lock (_gate)
        {
            string code;
            do
            {
                code = string.Concat(Enumerable.Range(0, 6).Select(_ => CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)]));
            }
            while (_parties.ContainsKey(code));

            var now = _now();
            var p = new Party(code, hostId, itemId, libraries, now) { PositionTicks = Math.Max(0, positionTicks), UpdatedMs = now.ToUnixTimeMilliseconds() };
            p.Members[hostId] = new PartyMember { UserId = hostId, Name = hostName, IsHost = true, JoinedUtc = now, LastSeenUtc = now, PositionTicks = p.PositionTicks };
            p.Add("join", hostName, hostId, now);
            _parties[code] = p;
            return Snapshot(p, 0);
        }
    }

    /// <summary>The libraries guests get (the title's, as far as the host can see them) and who the host is; null if no such party.</summary>
    public (IReadOnlyList<Guid> Libraries, Guid HostId)? GuestBasis(string code)
    {
        lock (_gate)
        {
            var p = Find(code);
            return p is null || p.Ended ? null : (p.Libraries, p.HostId);
        }
    }

    public (Guid ItemId, string HostName, int People)? Preview(string code)
    {
        lock (_gate)
        {
            var p = Find(code);
            if (p is null)
            {
                return null;
            }

            string host = p.Members.TryGetValue(p.HostId, out var h) ? h.Name : "Someone";
            return (p.ItemId, host, p.Members.Values.Count(m => !m.Left));
        }
    }

    public PartySnapshot Join(string code, Guid userId, string name, bool isGuest)
    {
        lock (_gate)
        {
            var p = Require(code);
            var now = _now();
            if (p.Members.TryGetValue(userId, out var m))
            {
                if (m.Left)
                {
                    EnsureRoom(p);
                    m.Left = false;
                    m.LeftOnPurpose = false;
                    p.Add("join", m.Name, userId, now);
                }

                m.LastSeenUtc = now;
            }
            else
            {
                EnsureRoom(p);

                p.Members[userId] = new PartyMember { UserId = userId, Name = name, IsGuest = isGuest, JoinedUtc = now, LastSeenUtc = now };
                p.Add("join", name, userId, now);
            }

            return Snapshot(p, 0);
        }
    }

    /// <summary>Play, pause, seek or switch title. Applies to everyone.</summary>
    public PartySnapshot Control(string code, Guid userId, string action, long positionTicks, Guid? itemId = null, IReadOnlyList<Guid>? itemLibraries = null)
    {
        lock (_gate)
        {
            var p = Require(code);
            var m = Member(p, userId);
            var now = _now();
            long pos = Math.Max(0, positionTicks);
            switch (action)
            {
                case "play":
                    p.Playing = true;
                    break;
                case "pause":
                    p.Playing = false;
                    break;
                case "seek":
                    break;
                case "item":
                    if (itemId is null || itemId == Guid.Empty)
                    {
                        throw new PartyException("Which title?");
                    }

                    // Guests can only see the libraries the party started in
                    if (itemLibraries is not null && !itemLibraries.Any(l => p.Libraries.Contains(l)))
                    {
                        throw new PartyException("Pick something from the same library, so guests can watch it too.");
                    }

                    if (p.ItemId == itemId.Value)
                    {
                        return Snapshot(p, p.Seq); // two people's players moved on at once: already there
                    }

                    p.ItemId = itemId.Value;
                    p.Playing = true;
                    pos = 0;
                    break;
                default:
                    throw new PartyException("Unknown action.");
            }

            p.PositionTicks = pos;
            p.UpdatedMs = now.ToUnixTimeMilliseconds();
            m.LastSeenUtc = now;
            p.Add(action == "item" ? "item" : "state", m.Name, userId, now, playing: p.Playing, position: pos, item: p.ItemId);
            return Snapshot(p, p.Seq - 1);
        }
    }

    public void Chat(string code, Guid userId, string text)
    {
        text = new string((text ?? string.Empty).Where(c => !char.IsControl(c) || c == '\n').ToArray()).Trim();
        if (text.Length == 0)
        {
            return;
        }

        if (text.Length > MaxChat)
        {
            text = text[..MaxChat];
        }

        lock (_gate)
        {
            var p = Require(code);
            var m = Member(p, userId);
            var now = _now();
            if (now - m.LastChatUtc < TimeSpan.FromMilliseconds(400))
            {
                throw new PartyException("Slow down a little.", 429);
            }

            m.LastChatUtc = now;
            m.LastSeenUtc = now;
            p.Add("chat", m.Name, userId, now, text: text);
        }
    }

    public void React(string code, Guid userId, string emoji)
    {
        if (!Reactions.Contains(emoji))
        {
            throw new PartyException("Unknown reaction.");
        }

        lock (_gate)
        {
            var p = Require(code);
            var m = Member(p, userId);
            var now = _now();
            if (now - m.LastReactUtc < TimeSpan.FromMilliseconds(250))
            {
                return; // tapping fast: drop extras quietly
            }

            m.LastReactUtc = now;
            m.LastSeenUtc = now;
            p.Add("reaction", m.Name, userId, now, text: emoji);
        }
    }

    /// <summary>A member's player reports where it is and whether it's loading (shown to the others).</summary>
    public void Status(string code, Guid userId, long positionTicks, bool buffering)
    {
        lock (_gate)
        {
            var p = Require(code);
            var m = Member(p, userId);
            m.LastSeenUtc = _now();
            m.PositionTicks = Math.Max(0, positionTicks);
            if (m.Buffering != buffering)
            {
                m.Buffering = buffering;
                p.Touch(); // member list changed: wake the long-polls
            }
        }
    }

    public void Leave(string code, Guid userId)
    {
        lock (_gate)
        {
            var p = Find(code);
            if (p is not null && p.Members.TryGetValue(userId, out var m) && !m.Left)
            {
                m.Left = true;
                m.LeftOnPurpose = true;
                p.Add("leave", m.Name, userId, _now());
            }
        }
    }

    /// <summary>Ends the party for everyone. Only its host (or an admin) can.</summary>
    public bool End(string code, Guid userId, bool isAdmin)
    {
        Party? p;
        lock (_gate)
        {
            p = Find(code);
            if (p is null)
            {
                return false;
            }

            if (p.HostId != userId && !isAdmin)
            {
                throw new PartyException("Only the person who started the party can end it.", 403);
            }

            Close(p, p.Members.TryGetValue(userId, out var m) ? m.Name : "The host", userId);
        }

        Ended?.Invoke(p.Code);
        return true;
    }

    /// <summary>Waits until something happens after <paramref name="afterSeq"/> (or the timeout) and returns it.</summary>
    public async Task<PartySnapshot> WaitAsync(string code, Guid userId, long afterSeq, TimeSpan timeout, CancellationToken ct)
    {
        Task changed;
        lock (_gate)
        {
            var p = Require(code, allowEnded: true);
            var m = Member(p, userId); // ended or not: only people who were in it
            if (!p.Ended)
            {
                m.LastSeenUtc = _now();
                if (m.Left)
                {
                    // Went quiet (phone slept) and came back: rejoin. Pressed Leave: stay out.
                    if (m.LeftOnPurpose)
                    {
                        throw new PartyException("You left this party.", 403);
                    }

                    EnsureRoom(p);
                    m.Left = false;
                    p.Add("join", m.Name, userId, _now());
                }
            }

            if (p.Seq > afterSeq || p.Ended)
            {
                return Snapshot(p, afterSeq);
            }

            changed = p.Changed.Task;
        }

        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            await Task.WhenAny(changed, Task.Delay(timeout, wait.Token)).ConfigureAwait(false);
            await wait.CancelAsync().ConfigureAwait(false); // don't leave the timer running
        }

        lock (_gate)
        {
            var p = Require(code, allowEnded: true);
            return Snapshot(p, afterSeq);
        }
    }

    /// <summary>Drops people whose browser stopped checking in, and ends empty or very old parties.</summary>
    public void Sweep()
    {
        var ended = new List<string>();
        lock (_gate)
        {
            var now = _now();
            foreach (var p in _parties.Values.ToList())
            {
                if (p.Ended)
                {
                    if (now - p.EndedUtc > TimeSpan.FromMinutes(5))
                    {
                        _parties.Remove(p.Code); // kept a few minutes so stragglers hear it ended
                    }

                    continue;
                }

                foreach (var m in p.Members.Values.Where(m => !m.Left && now - m.LastSeenUtc > MemberTimeout))
                {
                    m.Left = true;
                    p.Add("leave", m.Name, m.UserId, now);
                }

                var lastSeen = p.Members.Values.Max(m => m.LastSeenUtc);
                if (now - lastSeen > EmptyPartyTimeout || now - p.CreatedUtc > MaxPartyAge)
                {
                    Close(p, "ReelForge", Guid.Empty);
                    ended.Add(p.Code);
                }
            }
        }

        foreach (var code in ended)
        {
            Ended?.Invoke(code);
        }
    }

    public bool IsMember(string code, Guid userId)
    {
        lock (_gate)
        {
            var p = Find(code);
            return p is not null && p.Members.ContainsKey(userId);
        }
    }

    /// <summary>Codes of parties still running (guest profiles of any other party can go).</summary>
    public IReadOnlySet<string> LiveCodes()
    {
        lock (_gate)
        {
            return _parties.Values.Where(p => !p.Ended).Select(p => p.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void Close(Party p, string by, Guid byId)
    {
        var now = _now();
        p.Ended = true;
        p.EndedUtc = now;
        p.Playing = false;
        p.Add("end", by, byId, now);
    }

    private static void EnsureRoom(Party p)
    {
        if (p.Members.Values.Count(x => !x.Left) >= MaxMembers)
        {
            throw new PartyException($"This party is full ({MaxMembers} people).", 409);
        }
    }

    private Party? Find(string code) => _parties.TryGetValue(code ?? string.Empty, out var p) ? p : null;

    private Party Require(string code, bool allowEnded = false)
    {
        var p = Find(code) ?? throw new PartyException("That watch party has ended or the code is wrong.", 404);
        if (p.Ended && !allowEnded)
        {
            throw new PartyException("That watch party has ended.", 410);
        }

        return p;
    }

    private static PartyMember Member(Party p, Guid userId) =>
        p.Members.TryGetValue(userId, out var m) && !m.LeftOnPurpose ? m : throw new PartyException("Join the party first.", 403);

    private PartySnapshot Snapshot(Party p, long afterSeq) => new(
        p.Code,
        p.ItemId,
        p.HostId,
        p.Playing,
        p.PositionTicks,
        p.UpdatedMs,
        NowMs,
        p.Seq,
        p.Ended,
        p.Events.Where(e => e.Seq > afterSeq).ToList(),
        p.Members.Values.Where(m => !m.Left).OrderBy(m => m.JoinedUtc).Select(m => new PartyMemberDto(m.UserId, m.Name, m.IsGuest, m.IsHost, m.PositionTicks, m.Buffering)).ToList());

    private sealed class Party
    {
        public Party(string code, Guid hostId, Guid itemId, IReadOnlyList<Guid> libraries, DateTimeOffset now)
        {
            Code = code;
            HostId = hostId;
            ItemId = itemId;
            Libraries = libraries;
            CreatedUtc = now;
        }

        public string Code { get; }

        public Guid HostId { get; }

        public Guid ItemId { get; set; }

        public IReadOnlyList<Guid> Libraries { get; }

        public DateTimeOffset CreatedUtc { get; }

        public bool Playing { get; set; }

        public long PositionTicks { get; set; }

        public long UpdatedMs { get; set; }

        public long Seq { get; private set; }

        public bool Ended { get; set; }

        public DateTimeOffset EndedUtc { get; set; }

        public Dictionary<Guid, PartyMember> Members { get; } = new();

        public List<PartyEvent> Events { get; } = new();

        public TaskCompletionSource Changed { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Add(string type, string by, Guid byId, DateTimeOffset at, string? text = null, bool? playing = null, long? position = null, Guid? item = null)
        {
            Seq++;
            Events.Add(new PartyEvent(Seq, type, by, byId, at.ToUnixTimeMilliseconds(), text, playing, position, item));
            if (Events.Count > KeepEvents)
            {
                Events.RemoveRange(0, Events.Count - KeepEvents);
            }

            Touch();
        }

        /// <summary>Wakes everyone waiting on this party.</summary>
        public void Touch()
        {
            var old = Changed;
            Changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            old.TrySetResult();
        }
    }
}
