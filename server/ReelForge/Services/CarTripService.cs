using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReelForge.Core;

namespace ReelForge.Services;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CarFileState
{
    Waiting,
    Converting,
    Ready,
    Failed,
}

/// <summary>One title picked for the car, by one or more kids. One car copy is kept however many kids picked it.</summary>
public sealed class CarItem
{
    public Guid ItemId { get; set; }

    public string MediaSourceId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public MediaKind Kind { get; set; }

    public Guid? SeriesId { get; set; }

    public string? SeriesName { get; set; }

    public int? SeasonNumber { get; set; }

    public int? EpisodeNumber { get; set; }

    public long DurationTicks { get; set; }

    public List<string> Kids { get; set; } = [];

    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;

    public CarFileState State { get; set; }

    public double Progress { get; set; }

    public int? EtaSeconds { get; set; }

    public long EstimatedBytes { get; set; }

    public long SizeBytes { get; set; }

    public string? Sha256 { get; set; }

    public string? Error { get; set; }

    public DateTime? ReadyUtc { get; set; }

    /// <summary>
    /// The server's copy was deleted because every car player has this exact copy (same SHA-256). The title stays
    /// in the manifest, so the players keep it; if a player turns up without it, the copy is made again.
    /// </summary>
    public bool ServerCopyFreed { get; set; }

    public DateTime? FreedUtc { get; set; }

    public bool PickedBy(string kid) => Kids.Contains(kid, StringComparer.OrdinalIgnoreCase);

    public CarItem Copy()
    {
        var c = (CarItem)MemberwiseClone();
        c.Kids = [.. Kids];
        return c;
    }
}

/// <summary>What a Backseat Cinema player last reported: which car copies it has and how full it is.</summary>
public sealed class CarDevice
{
    public string Name { get; set; } = string.Empty;

    public DateTime LastSeenUtc { get; set; }

    public List<Guid> HaveItemIds { get; set; } = [];

    /// <summary>Which copy of each title it has (newer players send this): item id → SHA-256.</summary>
    public Dictionary<Guid, string> HaveSha256 { get; set; } = [];

    public long FreeBytes { get; set; }

    public long TotalBytes { get; set; }

    public string? Version { get; set; }
}

/// <summary>A kid's name and colour, as FamilyHub sends them with each pick, for the car screen's "Who's picking?".</summary>
public sealed class CarKid
{
    public string? Name { get; set; }

    public string? Color { get; set; }
}

internal sealed class CarTripState
{
    public List<CarItem> Items { get; set; } = [];

    public Dictionary<string, CarDevice> Devices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, CarKid> Kids { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Where the copies are now (null: the default, beside this list). Differs from the setting while moving.</summary>
    public string? FilesDir { get; set; }
}

/// <summary>Where the car copies are kept and how much room they take, for the settings page.</summary>
public sealed record CarStorage(
    string Folder,
    string DefaultFolder,
    bool FreeAfterDelivery,
    string? MovingTo,
    string? Problem,
    int OnServer,
    long OnServerBytes,
    int Freed,
    long FreedBytes,
    long? DriveFreeBytes,
    long? DriveTotalBytes);

/// <summary>
/// Car Trip: kids pick shows in FamilyHub, this service makes a 720p HEVC copy of each (on the GPU when it can),
/// and the Backseat Cinema player in the car downloads the copies when it's on the home network.
/// Copies live under the server's data folder (or a folder set in Settings) and survive restarts; a copy is deleted
/// once no kid has it picked, and (by default) once every car player has it, to save room on the server.
/// </summary>
public sealed class CarTripService : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly LibraryReader _reader;
    private readonly EncoderProbe _probe;
    private readonly ILogger<CarTripService> _logger;
    private readonly string _dir; // where the list lives, and the copies by default
    private readonly string _stateFile;
    private readonly Dictionary<Guid, CancellationTokenSource> _running = new();
    private readonly Func<CarItem, CancellationToken, Task> _convert;
    private readonly Func<CancellationToken, Task<int>> _slots;
    private CarTripState _state;
    private volatile string? _problem;
    private volatile string? _storageProblem;
    private volatile string? _movingTo;
    private DateTime _nextMoveTry = DateTime.MinValue;
    private TaskCompletionSource _pulse = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CarTripService(LibraryReader reader, EncoderProbe probe, IApplicationPaths paths, ILogger<CarTripService> logger)
        : this(reader, probe, Path.Combine(paths.DataPath, "reelforge", "car"), logger)
    {
    }

    internal CarTripService(LibraryReader reader, EncoderProbe probe, string dir, ILogger<CarTripService> logger)
        : this(reader, probe, dir, logger, null, null)
    {
    }

    /// <summary>Tests swap in their own conversion and slot count; the server uses ffmpeg and the GPU.</summary>
    internal CarTripService(LibraryReader reader, EncoderProbe probe, string dir, ILogger<CarTripService> logger, Func<CarItem, CancellationToken, Task>? convert, Func<CancellationToken, Task<int>>? slots)
    {
        _reader = reader;
        _probe = probe;
        _logger = logger;
        _dir = dir;
        _stateFile = Path.Combine(dir, "car-trip.json");
        Directory.CreateDirectory(_dir);
        _state = Load();
        _convert = convert ?? ConvertAsync;
        _slots = slots ?? SlotsAsync;
    }

    /// <summary>How long a player can go unseen and still count: its copies must all be there before the server's go.</summary>
    internal static readonly TimeSpan ActivePlayer = TimeSpan.FromDays(45);

    /// <summary>The Settings' folder for car copies (blank: the default). Tests set their own.</summary>
    internal Func<string?> FolderSetting { get; set; } = () => Plugin.Instance?.Configuration.CarFilesFolder;

    /// <summary>Whether to delete the server's copy once every car player has it. Tests set their own.</summary>
    internal Func<bool> FreeSetting { get; set; } = () => Plugin.Instance?.Configuration.CarFreeAfterDelivery ?? true;

    /// <summary>Where the copies are right now.</summary>
    internal string FilesDir
    {
        get
        {
            lock (_gate)
            {
                return _state.FilesDir ?? _dir;
            }
        }
    }

    /// <summary>Where the Settings say the copies should be.</summary>
    internal string WantedDir => FolderSetting() is { Length: > 0 } f && Path.IsPathFullyQualified(f.Trim()) ? Path.GetFullPath(f.Trim()) : _dir;

    private static bool SameDir(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>How many car copies the GPU makes at once. Quadro cards have no NVENC session limit; 1 when it's x265 on the CPU.</summary>
    public static int GpuJobs => Math.Clamp(Plugin.Instance?.Configuration.CarConcurrentJobs ?? CarTrip.DefaultConcurrentJobs, 1, 6);

    /// <summary>
    /// Why car copies can't be made right now (no working HEVC encoder), or null. While it's set nothing is converted
    /// and nothing fails: the picks wait, and start by themselves once the encoder works again.
    /// </summary>
    public string? Problem => _problem;

    /// <summary>What a parent sees while nothing can make HEVC.</summary>
    internal static string ProblemText(string? why) =>
        $"ReelForge can't make car copies right now ({why ?? "no HEVC encoder works"}). The shows will start by themselves when it can.";

    /// <summary>The old message from before car copies waited for the encoder. Those picks get another go at startup.</summary>
    internal const string OldNoEncoderError = "This server's ffmpeg can't make HEVC video.";

    private async Task<int> SlotsAsync(CancellationToken ct)
    {
        try
        {
            var report = await _probe.GetAsync(ct: ct).ConfigureAwait(false);
            if (!report.CanMakeHevc)
            {
                _problem = ProblemText(report.Problem);
                return 0; // wait; the probe tries again every couple of minutes
            }

            _problem = null;
            return report.Working.Contains("hevc_nvenc") ? GpuJobs : 1;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return 1;
        }
    }

    /// <summary>Thrown when there's no encoder: the title goes back to waiting instead of failing.</summary>
    private sealed class NoEncoderException(string? why) : Exception(why);

    /// <summary>Wakes the worker: something was picked, or a conversion finished.</summary>
    private void Wake() => Interlocked.Exchange(ref _pulse, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    /// <summary>
    /// Which waiting title to convert next: the order kids picked them in, and a season's episodes in order,
    /// so the first ones a kid wants are ready (and in the car) first.
    /// </summary>
    internal static CarItem? NextWaiting(IEnumerable<CarItem> items) =>
        items.Where(i => i.State == CarFileState.Waiting).OrderBy(i => i, PickOrder.Instance).FirstOrDefault();

    public static double AllowanceHours =>
        Plugin.Instance?.Configuration.CarAllowanceHours is > 0 and var h ? h : CarTrip.DefaultAllowanceHours;

    public static IReadOnlySet<string> Ratings => CarTrip.ParseRatings(Plugin.Instance?.Configuration.CarRatings);

    public IReadOnlyList<CarItem> Items()
    {
        lock (_gate)
        {
            return _state.Items.Select(i => i.Copy()).ToList();
        }
    }

    /// <summary>Remembers a kid's name and colour. Only what was sent changes; nothing is saved if nothing changed.</summary>
    public void SetKid(string kid, string? name, string? color)
    {
        name = CarTrip.NormalizeKidName(name);
        color = CarTrip.NormalizeKidColor(color);
        if (name is null && color is null)
        {
            return;
        }

        lock (_gate)
        {
            var k = _state.Kids.TryGetValue(kid, out var have) ? have : new CarKid();
            var next = new CarKid { Name = name ?? k.Name, Color = color ?? k.Color };
            if (next.Name == k.Name && next.Color == k.Color && have is not null)
            {
                return;
            }

            _state.Kids[kid] = next;
            Save();
        }
    }

    public IReadOnlyDictionary<string, CarKid> Kids()
    {
        lock (_gate)
        {
            return _state.Kids.ToDictionary(p => p.Key, p => new CarKid { Name = p.Value.Name, Color = p.Value.Color }, StringComparer.OrdinalIgnoreCase);
        }
    }

    public IReadOnlyList<CarDevice> Devices()
    {
        lock (_gate)
        {
            return _state.Devices.Values.ToList();
        }
    }

    public TimeSpan UsedBy(string kid)
    {
        lock (_gate)
        {
            return TimeSpan.FromTicks(_state.Items.Where(i => i.PickedBy(kid)).Sum(i => i.DurationTicks));
        }
    }

    /// <summary>
    /// Adds titles to a kid's picks, all or nothing. Titles the kid already picked don't count twice;
    /// titles another kid picked are shared (one copy) but still count toward this kid's hours.
    /// Throws <see cref="InvalidOperationException"/> with a kid-readable message when it won't fit.
    /// </summary>
    public IReadOnlyList<CarItem> Add(string kid, IReadOnlyList<MediaFile> files)
    {
        lock (_gate)
        {
            var fresh = files
                .Where(f => !_state.Items.Any(i => i.ItemId == f.ItemId && i.PickedBy(kid)))
                .GroupBy(f => f.ItemId).Select(g => g.First())
                .ToList();
            var adding = TimeSpan.FromTicks(fresh.Sum(f => f.DurationTicks));
            var used = TimeSpan.FromTicks(_state.Items.Where(i => i.PickedBy(kid)).Sum(i => i.DurationTicks));
            if (CarTrip.CheckAllowance(used, adding, AllowanceHours) is { } message)
            {
                throw new InvalidOperationException(message);
            }

            var touched = new List<CarItem>();
            foreach (var f in fresh)
            {
                var item = _state.Items.FirstOrDefault(i => i.ItemId == f.ItemId);
                if (item is null)
                {
                    item = new CarItem
                    {
                        ItemId = f.ItemId,
                        MediaSourceId = f.MediaSourceId,
                        Title = f.Title,
                        Kind = f.Kind,
                        SeriesId = f.SeriesId,
                        SeriesName = f.SeriesName,
                        SeasonNumber = f.SeasonNumber,
                        EpisodeNumber = f.EpisodeNumber,
                        DurationTicks = f.DurationTicks,
                        EstimatedBytes = CarTrip.Option(f).EstimatedBytes,
                        State = CarFileState.Waiting,
                    };
                    _state.Items.Add(item);
                }
                else if (item.State == CarFileState.Failed)
                {
                    item.State = CarFileState.Waiting; // a new pick is a reason to try again
                    item.Error = null;
                }

                item.Kids.Add(kid);
                touched.Add(item.Copy());
            }

            Save();
            Wake();
            return touched;
        }
    }

    /// <summary>Takes a title off a kid's list. When no kid has it any more, its car copy is deleted.</summary>
    public bool Remove(string kid, Guid itemId)
    {
        string? delete = null;
        lock (_gate)
        {
            var item = _state.Items.FirstOrDefault(i => i.ItemId == itemId && i.PickedBy(kid));
            if (item is null)
            {
                return false;
            }

            item.Kids.RemoveAll(k => k.Equals(kid, StringComparison.OrdinalIgnoreCase));
            if (item.Kids.Count == 0)
            {
                _state.Items.Remove(item);
                if (_running.TryGetValue(itemId, out var running))
                {
                    running.Cancel();
                }

                delete = FinalPath(itemId);
            }

            Save();
        }

        TryDelete(delete);
        return true;
    }

    /// <summary>The finished car copy, or null if it isn't ready.</summary>
    public string? ReadyFile(Guid itemId)
    {
        lock (_gate)
        {
            var item = _state.Items.FirstOrDefault(i => i.ItemId == itemId);
            string path = FinalPath(itemId);
            return item?.State == CarFileState.Ready && File.Exists(path) ? path : null;
        }
    }

    public void ReportDevice(CarDevice device)
    {
        lock (_gate)
        {
            device.LastSeenUtc = DateTime.UtcNow;
            _state.Devices[device.Name] = device;

            // A player without a copy the server has let go of (a new drive, a second car): make it again.
            bool remake = false;
            foreach (var i in _state.Items.Where(i => i.State == CarFileState.Ready && i.ServerCopyFreed && !Has(device, i)))
            {
                _logger.LogInformation("ReelForge: {Player} doesn't have {Title}; making its car copy again", device.Name, i.Title);
                i.State = CarFileState.Waiting;
                i.ServerCopyFreed = false;
                i.FreedUtc = null;
                i.Progress = 0;
                remake = true;
            }

            Save();
            if (remake)
            {
                Wake();
            }
        }

        FreeDelivered();
    }

    /// <summary>Whether a player has this exact copy: the same SHA-256 when it says, else it reported after the copy was made.</summary>
    private static bool Has(CarDevice d, CarItem i) =>
        d.HaveItemIds.Contains(i.ItemId)
        && (d.HaveSha256.TryGetValue(i.ItemId, out var sha)
            ? string.Equals(sha, i.Sha256, StringComparison.OrdinalIgnoreCase)
            : i.ReadyUtc is { } ready && d.LastSeenUtc > ready);

    /// <summary>
    /// Deletes the server's copy of every title that each car player (seen in the last 45 days) already has, when
    /// the setting is on. With no player seen, nothing is deleted.
    /// </summary>
    internal void FreeDelivered()
    {
        if (!FreeSetting())
        {
            return;
        }

        var delete = new List<string>();
        lock (_gate)
        {
            var players = _state.Devices.Values.Where(d => DateTime.UtcNow - d.LastSeenUtc < ActivePlayer).ToList();
            if (players.Count == 0)
            {
                return;
            }

            foreach (var i in _state.Items.Where(i => i.State == CarFileState.Ready && !i.ServerCopyFreed && i.Sha256 is not null))
            {
                if (players.All(d => Has(d, i)))
                {
                    i.ServerCopyFreed = true;
                    i.FreedUtc = DateTime.UtcNow;
                    delete.Add(FinalPath(i.ItemId));
                    _logger.LogInformation("ReelForge: every car player has {Title}; deleting the server's copy", i.Title);
                }
            }

            if (delete.Count > 0)
            {
                Save();
            }
        }

        delete.ForEach(TryDelete);
    }

    /// <summary>Whether the manifest should list it: ready here, or let go of because the players have it.</summary>
    public bool InManifest(CarItem i) => i.State == CarFileState.Ready && i.Sha256 is not null && (i.ServerCopyFreed || ReadyFile(i.ItemId) is not null);

    /// <summary>Where the copies are kept and how much room they take.</summary>
    public CarStorage Storage()
    {
        List<CarItem> items;
        lock (_gate)
        {
            items = _state.Items.Where(i => i.State == CarFileState.Ready).Select(i => i.Copy()).ToList();
        }

        string dir = FilesDir;
        var here = items.Where(i => !i.ServerCopyFreed && File.Exists(FinalPath(i.ItemId))).ToList();
        var freed = items.Where(i => i.ServerCopyFreed).ToList();
        long? free = null, total = null;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(dir) ?? dir);
            free = drive.AvailableFreeSpace;
            total = drive.TotalSize;
        }
        catch (Exception)
        {
            // a network share may not say
        }

        return new CarStorage(dir, _dir, FreeSetting(), _movingTo, _storageProblem, here.Count, here.Sum(i => i.SizeBytes), freed.Count, freed.Sum(i => i.SizeBytes), free, total);
    }

    /// <summary>Wakes the worker after a settings change (a new folder to move to, or freeing turned on).</summary>
    public void SettingsChanged()
    {
        _nextMoveTry = DateTime.MinValue;
        _storageProblem = null;
        FreeDelivered();
        Wake();
    }

    /// <summary>
    /// Moves every copy to <paramref name="to"/>, one at a time (copied, then the old one deleted), then switches over.
    /// If the folder can't be used (a share that's offline, no room), the copies stay where they are and it tries again later.
    /// </summary>
    private void MoveFiles(string to)
    {
        string from = FilesDir;
        _movingTo = to;
        try
        {
            Directory.CreateDirectory(to);
            string probe = Path.Combine(to, ".reelforge-write-test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);

            var names = Directory.Exists(from) ? Directory.EnumerateFiles(from, "*.mp4").Where(f => !f.EndsWith(".part.mp4", StringComparison.OrdinalIgnoreCase)).ToList() : [];
            long need = names.Sum(f => new FileInfo(f).Length);
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(to) ?? to);
                if (!string.Equals(Path.GetPathRoot(to), Path.GetPathRoot(from), StringComparison.OrdinalIgnoreCase) && drive.AvailableFreeSpace < need + (1L << 30))
                {
                    throw new IOException($"Not enough room in {to}: the car copies need {need / 1e9:0.0} GB.");
                }
            }
            catch (ArgumentException)
            {
                // a share that won't say how big it is: just try
            }

            _logger.LogInformation("ReelForge: moving {Count} car copies from {From} to {To}", names.Count, from, to);
            foreach (var f in names)
            {
                string dest = Path.Combine(to, Path.GetFileName(f));
                string tmp = dest + ".moving";
                File.Copy(f, tmp, overwrite: true);
                File.Move(tmp, dest, overwrite: true);
                File.Delete(f);
            }

            lock (_gate)
            {
                _state.FilesDir = SameDir(to, _dir) ? null : to;
                Save();
            }

            _storageProblem = null;
            _logger.LogInformation("ReelForge: car copies are now in {To}", to);
        }
        catch (Exception ex)
        {
            _storageProblem = $"Couldn't move the car copies to {to}: {ex.Message} They stay in {from} for now; it tries again in 10 minutes.";
            _nextMoveTry = DateTime.UtcNow.AddMinutes(10);
            _logger.LogWarning(ex, "ReelForge: couldn't move the car copies to {To}", to);
        }
        finally
        {
            _movingTo = null;
            Wake();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        lock (_gate)
        {
            // Whatever was mid-conversion when the server stopped starts over; copies that went missing are made again.
            // Titles that failed only because the encoder wasn't working get another go.
            foreach (var i in _state.Items)
            {
                if (i.State == CarFileState.Converting
                    || (i.State == CarFileState.Ready && !i.ServerCopyFreed && !File.Exists(FinalPath(i.ItemId)))
                    || (i.State == CarFileState.Failed && i.Error == OldNoEncoderError))
                {
                    i.State = CarFileState.Waiting;
                    i.Progress = 0;
                    i.Error = null;
                }
            }

            Save();
        }

        CleanStrays();
        FreeDelivered();
        var tasks = new List<Task>();
        while (!stoppingToken.IsCancellationRequested)
        {
            int slots;
            try
            {
                slots = await _slots(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            // The Settings moved the copies' folder: once nothing is converting, move them; meanwhile start nothing new.
            bool move = !SameDir(WantedDir, FilesDir);
            if (move && DateTime.UtcNow >= _nextMoveTry)
            {
                bool idle;
                lock (_gate)
                {
                    idle = _running.Count == 0;
                }

                if (idle)
                {
                    await Task.Run(() => MoveFiles(WantedDir), stoppingToken).ConfigureAwait(false);
                    continue;
                }
            }

            CarItem? next = null;
            CancellationTokenSource? cts = null;
            Task pulse;
            lock (_gate)
            {
                // Taken before looking for work, so a pick made after this look still wakes the wait below.
                pulse = _pulse.Task;
                if (!(move && _storageProblem is null) && _running.Count < slots && NextWaiting(_state.Items) is { } item)
                {
                    next = item;
                    next.State = CarFileState.Converting;
                    next.Progress = 0;
                    cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    _running[next.ItemId] = cts;
                }
            }

            if (next is not null)
            {
                tasks.Add(RunOneAsync(next, cts!));
                continue; // fill the other free slots straight away
            }

            tasks.RemoveAll(t => t.IsCompleted);
            try
            {
                await Task.WhenAny([.. tasks, pulse, Task.Delay(TimeSpan.FromMinutes(1), stoppingToken)]).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // Stopping: running conversions see the cancellation; let them tidy up (their items go back to Waiting).
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task RunOneAsync(CarItem item, CancellationTokenSource cts)
    {
        try
        {
            await _convert(item, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ReelForge: car copy of {Title} stopped unexpectedly", item.Title);
        }
        finally
        {
            lock (_gate)
            {
                _running.Remove(item.ItemId);
            }

            cts.Dispose();
            Wake();
        }
    }

    private async Task ConvertAsync(CarItem item, CancellationToken ct)
    {
        string part = Path.Combine(FilesDir, item.ItemId.ToString("N") + ".part.mp4");
        try
        {
            var file = _reader.ReadOne(item.ItemId, item.MediaSourceId) ?? _reader.ReadVersions(item.ItemId).FirstOrDefault()
                ?? throw new InvalidOperationException("This title's video file is gone from the library.");
            var report = await _probe.GetAsync(ct: ct).ConfigureAwait(false);
            bool gpu = report.Working.Contains("hevc_nvenc");
            bool cpu = report.Working.Contains("libx265");
            if (!gpu && !cpu)
            {
                throw new NoEncoderException(report.Problem);
            }

            var option = CarTrip.Option(file);
            int audio = CarTrip.PickAudio(file);
            _logger.LogInformation("ReelForge: making the car copy of {Title} with {Encoder}", item.Title, gpu ? "NVENC" : "x265");
            try
            {
                await RunAsync(DownloadPlan.Build(file, option, audio, gpu ? "hevc_nvenc" : "libx265", gpu, report.CanToneMap, part), file, item, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (gpu && cpu && !ct.IsCancellationRequested)
            {
                _logger.LogInformation("ReelForge: GPU couldn't make the car copy of {Title}; retrying on the CPU", item.Title);
                SetProgress(item, 0, null);
                await RunAsync(DownloadPlan.Build(file, option, audio, "libx265", false, report.CanToneMap, part), file, item, ct).ConfigureAwait(false);
            }

            string hash = await Sha256Async(part, ct).ConfigureAwait(false);
            long size = new FileInfo(part).Length;
            lock (_gate)
            {
                var live = _state.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                if (live is null)
                {
                    TryDelete(part); // unpicked while converting
                    return;
                }

                File.Move(part, FinalPath(item.ItemId), overwrite: true);
                live.State = CarFileState.Ready;
                live.Progress = 1;
                live.EtaSeconds = null;
                live.SizeBytes = size;
                live.Sha256 = hash;
                live.ReadyUtc = DateTime.UtcNow;
                live.ServerCopyFreed = false;
                live.FreedUtc = null;
                live.Error = null;
                Save();
            }
        }
        catch (NoEncoderException ex)
        {
            // Not this title's fault: it waits, and the worker holds off until the encoder works again.
            _problem = ProblemText(ex.Message);
            TryDelete(part);
            lock (_gate)
            {
                if (_state.Items.FirstOrDefault(i => i.ItemId == item.ItemId) is { } live)
                {
                    live.State = CarFileState.Waiting;
                    live.Progress = 0;
                    Save();
                }
            }
        }
        catch (OperationCanceledException)
        {
            TryDelete(part);
            lock (_gate)
            {
                // Cancelled because it was unpicked (gone from the list) or because the server is stopping (starts again next time).
                if (_state.Items.FirstOrDefault(i => i.ItemId == item.ItemId) is { } live)
                {
                    live.State = CarFileState.Waiting;
                    live.Progress = 0;
                    Save();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ReelForge: car copy failed for {Title}", item.Title);
            TryDelete(part);
            lock (_gate)
            {
                if (_state.Items.FirstOrDefault(i => i.ItemId == item.ItemId) is { } live)
                {
                    live.State = CarFileState.Failed;
                    live.Error = ex is InvalidOperationException ? ex.Message : "The conversion failed.";
                    live.EtaSeconds = null;
                    Save();
                }
            }
        }
    }

    private Task RunAsync(IReadOnlyList<string> args, MediaFile file, CarItem item, CancellationToken ct) =>
        FfmpegRunner.RunAsync(_probe.FfmpegPath, args, file.DurationTicks, (fraction, speed) =>
        {
            int? eta = speed is { } sp && sp > 0 ? (int)((1 - fraction) * (file.DurationTicks / 1e7) / sp) : null;
            SetProgress(item, fraction, eta);
        }, ct);

    private void SetProgress(CarItem item, double fraction, int? eta)
    {
        lock (_gate)
        {
            if (_state.Items.FirstOrDefault(i => i.ItemId == item.ItemId) is { } live)
            {
                live.Progress = fraction;
                live.EtaSeconds = eta;
            }
        }
    }

    internal string FinalPath(Guid itemId) => Path.Combine(FilesDir, itemId.ToString("N") + ".mp4");

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var s = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(s, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>Removes half-made copies and copies nobody has picked any more.</summary>
    private void CleanStrays()
    {
        try
        {
            HashSet<string> keep;
            lock (_gate)
            {
                keep = _state.Items.Select(i => Path.GetFileName(FinalPath(i.ItemId))).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }

            foreach (var f in Directory.EnumerateFiles(FilesDir, "*.mp4"))
            {
                if (!keep.Contains(Path.GetFileName(f)))
                {
                    TryDelete(f);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ReelForge: couldn't tidy the car folder");
        }
    }

    private CarTripState Load()
    {
        try
        {
            if (File.Exists(_stateFile))
            {
                var s = JsonSerializer.Deserialize<CarTripState>(File.ReadAllText(_stateFile), Json);
                if (s is not null)
                {
                    s.Devices = new Dictionary<string, CarDevice>(s.Devices, StringComparer.OrdinalIgnoreCase);
                    s.Kids = new Dictionary<string, CarKid>(s.Kids ?? [], StringComparer.OrdinalIgnoreCase);
                    return s;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ReelForge: couldn't read the Car Trip list; starting empty");
        }

        return new CarTripState();
    }

    /// <summary>Call with <see cref="_gate"/> held. Writes to a temp file first so a crash can't leave half a list.</summary>
    private void Save()
    {
        try
        {
            string tmp = _stateFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state, Json));
            File.Move(tmp, _stateFile, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ReelForge: couldn't save the Car Trip list");
        }
    }

    private static void TryDelete(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
        }
    }
}

/// <summary>The order kids picked things in; a whole season (picked at once) in season and episode order.</summary>
internal sealed class PickOrder : IComparer<CarItem>
{
    public static readonly PickOrder Instance = new();

    public int Compare(CarItem? x, CarItem? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null || y is null)
        {
            return x is null ? -1 : 1;
        }

        int c = x.AddedUtc.CompareTo(y.AddedUtc);
        if (c != 0)
        {
            return c;
        }

        c = Nullable.Compare(x.SeasonNumber, y.SeasonNumber);
        return c != 0 ? c : Nullable.Compare(x.EpisodeNumber, y.EpisodeNumber);
    }
}
