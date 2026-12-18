using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using ReelForge.Core;
using ReelForge.Services;
using Xunit;

namespace ReelForge.Tests;

public class CarTripRuleTests
{
    [Theory]
    [InlineData("PG", "PG")]
    [InlineData(" pg ", "PG")]
    [InlineData("US-PG", "PG")]
    [InlineData("us:G", "G")]
    [InlineData("TV-PG", "TV-PG")]
    [InlineData("tv-y7", "TV-Y7")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Ratings_are_normalized(string? input, string? expected) =>
        Assert.Equal(expected, CarTrip.NormalizeRating(input));

    [Theory]
    [InlineData("G", true)]
    [InlineData("US-PG", true)]
    [InlineData("TV-Y", true)]
    [InlineData("TV-G", true)]
    [InlineData("TV-PG", true)]
    [InlineData("PG-13", false)]
    [InlineData("TV-14", false)]
    [InlineData("R", false)]
    [InlineData("NR", false)]
    [InlineData(null, false)]
    public void Only_g_to_pg_is_allowed_by_default(string? rating, bool allowed) =>
        Assert.Equal(allowed, CarTrip.IsAllowed(rating, CarTrip.ParseRatings(null)));

    [Theory]
    [InlineData("  Ava ", "Ava")]
    [InlineData("Ben\u0007", "Ben")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    [InlineData("Abcdefghijklmnopqrstuvwxyzabcdefghijklmnopqrstuvwxyz", "Abcdefghijklmnopqrstuvwxyzabcdefghijklmn")]
    public void Kid_names_are_cleaned(string? input, string? expected) =>
        Assert.Equal(expected, CarTrip.NormalizeKidName(input));

    [Theory]
    [InlineData("#4CC2FF", "#4cc2ff")]
    [InlineData(" #ff8fc7 ", "#ff8fc7")]
    [InlineData("red", null)]
    [InlineData("#fff", null)]
    [InlineData("url(x)", null)]
    [InlineData(null, null)]
    public void Kid_colours_must_be_six_digit_hex(string? input, string? expected) =>
        Assert.Equal(expected, CarTrip.NormalizeKidColor(input));

    [Fact]
    public void Custom_rating_list_replaces_the_default()
    {
        var set = CarTrip.ParseRatings("G, TV-Y");
        Assert.True(CarTrip.IsAllowed("G", set));
        Assert.False(CarTrip.IsAllowed("PG", set));
    }

    [Theory]
    [InlineData("kid-1", true)]
    [InlineData("Ava", true)]
    [InlineData("a.b_c", true)]
    [InlineData("", false)]
    [InlineData("../etc", false)]
    [InlineData("two words", false)]
    public void Kid_ids_are_checked(string kid, bool ok) => Assert.Equal(ok, CarTrip.IsValidKid(kid));

    [Fact]
    public void Allowance_allows_up_to_the_limit_and_explains_when_over()
    {
        Assert.Null(CarTrip.CheckAllowance(TimeSpan.FromHours(14), TimeSpan.FromHours(1), 15));
        string? msg = CarTrip.CheckAllowance(TimeSpan.FromHours(14), TimeSpan.FromHours(2), 15);
        Assert.NotNull(msg);
        Assert.Contains("1 hour left", msg);
        Assert.Contains("15 hours", msg);
    }

    [Fact]
    public void A_saved_15_hours_becomes_45_once_and_a_chosen_limit_stays()
    {
        Assert.Equal(45, CarTrip.DefaultAllowanceHours);
        Assert.Equal(45, new ReelForge.PluginConfiguration().CarAllowanceHours);

        var old = new ReelForge.PluginConfiguration { CarAllowanceHours = 15 };
        Assert.True(CarTrip.MigrateAllowance(old));
        Assert.Equal(45, old.CarAllowanceHours);
        Assert.False(CarTrip.MigrateAllowance(old));

        var chosen = new ReelForge.PluginConfiguration { CarAllowanceHours = 20 };
        Assert.True(CarTrip.MigrateAllowance(chosen));
        Assert.Equal(20, chosen.CarAllowanceHours);

        // Once migrated, setting 15 on purpose sticks.
        chosen.CarAllowanceHours = 15;
        Assert.False(CarTrip.MigrateAllowance(chosen));
        Assert.Equal(15, chosen.CarAllowanceHours);
    }

    [Fact]
    public void Car_copy_is_720p_and_never_more_bits_than_the_source()
    {
        var big = Make.Movie(@"D:\a.mkv", videoMbps: 10);
        var small = Make.Movie(@"D:\b.mkv", videoMbps: 0.8);
        Assert.Equal(1280, CarTrip.Option(big).MaxWidth);
        Assert.Equal(CarTrip.TargetVideoBitrate, CarTrip.Option(big).VideoBitrate);
        Assert.Equal(800_000, CarTrip.Option(small).VideoBitrate);

        // Two hours at the target rate: about 1.5 GB, i.e. roughly 0.75 GB an hour.
        double gb = CarTrip.Option(big).EstimatedBytes / 1e9;
        Assert.InRange(gb, 1.3, 1.7);
    }

    [Fact]
    public void Prefers_english_audio()
    {
        var f = Make.Movie(@"D:\a.mkv") with { AudioTracks = [new AudioTrack("ac3", 6, 640_000, "spa"), new AudioTrack("ac3", 6, 640_000, "eng")] };
        Assert.Equal(1, CarTrip.PickAudio(f));
    }

    [Fact]
    public void Nvenc_car_command_makes_8bit_hevc_720p_mp4()
    {
        var f = Make.Movie(@"D:\m.mkv");
        var args = DownloadPlan.Build(f, CarTrip.Option(f), 0, "hevc_nvenc", true, false, @"D:\out.mp4");
        string s = string.Join(' ', args);
        Assert.Contains("-c:v hevc_nvenc", s);
        Assert.Contains("-profile:v main -tag:v hvc1", s);
        Assert.Contains("scale=w=1280:h=-2", s);
        Assert.Contains("format=yuv420p", s);
        Assert.Contains("-c:a aac -ac 2", s);
        Assert.Contains("-f mp4", s);
    }
}

public sealed class CarTripServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "reelforge-car-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    // Add/Remove/persistence never touch the library or ffmpeg, so those can be left out here.
    private CarTripService New() => new(null!, null!, _dir, NullLogger<CarTripService>.Instance);

    private static MediaFile Ep(int n, double minutes = 25) =>
        Make.Episode(@"D:\TV\show.mkv", 1, n) with { ItemId = Guid.NewGuid(), DurationTicks = TimeSpan.FromMinutes(minutes).Ticks };

    [Fact]
    public void Picks_count_against_each_kid_and_are_shared_on_disk()
    {
        var car = New();
        var movie = Make.Movie(@"D:\m.mkv", duration: TimeSpan.FromHours(1.5));
        car.Add("ava", [movie]);
        car.Add("ben", [movie]);

        var item = Assert.Single(car.Items());
        Assert.Equal(["ava", "ben"], item.Kids);
        Assert.Equal(1.5, car.UsedBy("ava").TotalHours, 3);
        Assert.Equal(1.5, car.UsedBy("ben").TotalHours, 3);

        // Picking the same thing again doesn't count twice.
        car.Add("ava", [movie]);
        Assert.Equal(1.5, car.UsedBy("ava").TotalHours, 3);
    }

    [Fact]
    public void Kid_names_and_colours_are_kept_and_survive_a_restart()
    {
        var car = New();
        car.SetKid("ava", "Ava", "#4CC2FF");
        car.SetKid("ava", null, "#FF8FC7"); // only the colour changes
        car.SetKid("ben", null, "not a colour"); // nothing usable: nothing stored
        var again = New().Kids();

        var ava = again["AVA"];
        Assert.Equal("Ava", ava.Name);
        Assert.Equal("#ff8fc7", ava.Color);
        Assert.False(again.ContainsKey("ben"));
    }

    [Fact]
    public void A_season_over_the_allowance_is_refused_whole()
    {
        var car = New();
        car.Add("ava", [Make.Movie(@"D:\m.mkv", duration: TimeSpan.FromHours(44))]);
        var season = Enumerable.Range(1, 6).Select(n => Ep(n)).ToList(); // 2.5 hours

        var ex = Assert.Throws<InvalidOperationException>(() => car.Add("ava", season));
        Assert.Contains("1 hour left", ex.Message);
        Assert.Single(car.Items()); // nothing from the season went in
    }

    [Fact]
    public void Unpicking_keeps_the_copy_until_nobody_wants_it()
    {
        var car = New();
        var movie = Make.Movie(@"D:\m.mkv");
        car.Add("ava", [movie]);
        car.Add("ben", [movie]);
        string copy = car.FinalPath(movie.ItemId);
        File.WriteAllText(copy, "video");

        Assert.True(car.Remove("ava", movie.ItemId));
        Assert.True(File.Exists(copy));
        Assert.False(car.Remove("ava", movie.ItemId)); // not hers any more

        Assert.True(car.Remove("ben", movie.ItemId));
        Assert.Empty(car.Items());
        Assert.False(File.Exists(copy));
    }

    [Fact]
    public void The_list_and_devices_survive_a_restart()
    {
        var car = New();
        var ep = Ep(3);
        car.Add("ava", [ep]);
        car.ReportDevice(new CarDevice { Name = "backseat", HaveItemIds = [ep.ItemId], FreeBytes = 100, TotalBytes = 200 });

        var again = New();
        var item = Assert.Single(again.Items());
        Assert.Equal(ep.ItemId, item.ItemId);
        Assert.Equal(CarFileState.Waiting, item.State);
        Assert.Equal(3, item.EpisodeNumber);
        var device = Assert.Single(again.Devices());
        Assert.Equal([ep.ItemId], device.HaveItemIds);
    }

    [Fact]
    public void Ready_file_is_only_served_when_ready_and_present()
    {
        var car = New();
        var movie = Make.Movie(@"D:\m.mkv");
        car.Add("ava", [movie]);
        File.WriteAllText(car.FinalPath(movie.ItemId), "video");
        Assert.Null(car.ReadyFile(movie.ItemId)); // still waiting to be converted
    }
}

/// <summary>Real ffmpeg: the car copy really is 720p HEVC that the Raspberry Pi 5 can decode. Skipped without ffmpeg.</summary>
public sealed class CarTripConversionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "reelforge-carit-" + Guid.NewGuid().ToString("N")[..8]);

    public CarTripConversionTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public async Task Cpu_car_copy_is_hevc_main_1280_wide_with_stereo_aac()
    {
        string? ffmpeg = Which("ffmpeg");
        string? ffprobe = Which("ffprobe");
        if (ffmpeg is null || ffprobe is null)
        {
            return;
        }

        string src = Path.Combine(_dir, "Kids Movie (2024).mkv");
        await Run(ffmpeg, "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=1920x1080:rate=24:duration=6",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
            "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "8M", "-c:a", "ac3", "-ac", "6", src);

        var file = Make.Movie(src, videoMbps: 8, duration: TimeSpan.FromSeconds(6)) with
        {
            Container = "matroska",
            AudioTracks = [new AudioTrack("ac3", 6, 448_000, "eng")],
            SubtitleTracks = [],
        };
        string output = Path.Combine(_dir, "car.mp4");
        var (code, _, err) = await Run(ffmpeg, DownloadPlan.Build(file, CarTrip.Option(file), 0, "libx265", false, false, output).ToArray());
        Assert.True(code == 0, err);

        var (_, csv, _) = await Run(ffprobe, "-v", "error", "-show_entries", "stream=codec_name,profile,width,pix_fmt,channels", "-of", "csv=p=0", output);
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.StartsWith("hevc,Main,1280", lines[0]);
        Assert.Contains("yuv420p", lines[0]);
        Assert.StartsWith("aac", lines[1]);
        Assert.EndsWith(",2", lines[1]);
    }

    private static string? Which(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
            .SelectMany(d => new[] { Path.Combine(d, exe), Path.Combine(d, exe + ".exe") })
            .FirstOrDefault(File.Exists);

    private static async Task<(int Code, string Out, string Err)> Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await o, await e);
    }
}

/// <summary>The worker: how many car copies run at once, and in what order. Conversions are faked (no ffmpeg).</summary>
public sealed class CarTripWorkerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "reelforge-carw-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly object _lock = new();
    private readonly List<int> _started = [];
    private readonly Dictionary<Guid, TaskCompletionSource> _gates = [];
    private readonly List<Guid> _cancelled = [];
    private int _now;
    private int _max;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private CarTripService New(int slots) => new(null!, null!, _dir, NullLogger<CarTripService>.Instance, FakeConvert, _ => Task.FromResult(slots));

    private async Task FakeConvert(CarItem item, CancellationToken ct)
    {
        TaskCompletionSource gate;
        lock (_lock)
        {
            _started.Add(item.EpisodeNumber ?? 0);
            _max = Math.Max(_max, ++_now);
            gate = _gates[item.ItemId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            await gate.Task.WaitAsync(ct);
            item.State = CarFileState.Ready;
        }
        catch (OperationCanceledException)
        {
            lock (_lock)
            {
                _cancelled.Add(item.ItemId);
            }
        }
        finally
        {
            lock (_lock)
            {
                _now--;
            }
        }
    }

    private static List<MediaFile> Season(int count) =>
        Enumerable.Range(1, count).Select(n => Make.Episode(@"D:\TV\show.mkv", 1, n) with { ItemId = Guid.NewGuid(), DurationTicks = TimeSpan.FromMinutes(11).Ticks }).ToList();

    private async Task Until(Func<bool> ok)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!ok())
        {
            Assert.True(DateTime.UtcNow < until, "timed out");
            await Task.Delay(10);
        }
    }

    private int Started()
    {
        lock (_lock)
        {
            return _started.Count;
        }
    }

    private void Finish(int episode, CarTripService car)
    {
        var id = car.Items().First(i => i.EpisodeNumber == episode).ItemId;
        lock (_lock)
        {
            _gates[id].SetResult();
        }
    }

    [Fact]
    public async Task With_no_encoder_nothing_starts_and_nothing_fails()
    {
        var car = New(slots: 0);
        car.Add("ava", Season(3));
        await car.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(200);
            Assert.Equal(0, Started());
            Assert.All(car.Items(), i => Assert.Equal(CarFileState.Waiting, i.State));
        }
        finally
        {
            await car.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Picks_that_failed_for_want_of_an_encoder_wait_again_after_an_update()
    {
        var first = New(slots: 0);
        first.Add("ava", Season(2));
        string file = Path.Combine(_dir, "car-trip.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        var items = json["Items"]!.AsArray();
        items[0]!["State"] = "Failed";
        items[0]!["Error"] = CarTripService.OldNoEncoderError;
        items[1]!["State"] = "Failed";
        items[1]!["Error"] = "The conversion failed."; // a real failure stays put
        File.WriteAllText(file, json.ToJsonString());

        var car = New(slots: 0);
        await car.StartAsync(CancellationToken.None);
        try
        {
            await Until(() => car.Items().Any(i => i.State == CarFileState.Waiting));
            var list = car.Items().OrderBy(i => i.EpisodeNumber).ToList();
            Assert.Equal(CarFileState.Waiting, list[0].State);
            Assert.Null(list[0].Error);
            Assert.Equal(CarFileState.Failed, list[1].State);
        }
        finally
        {
            await car.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Gpu_makes_three_at_once_in_episode_order_then_the_rest()
    {
        var car = New(slots: 3);
        car.Add("ava", Season(5));
        await car.StartAsync(CancellationToken.None);
        try
        {
            await Until(() => Started() == 3);
            await Task.Delay(100); // give it the chance to (wrongly) start a 4th
            Assert.Equal(3, Started());
            lock (_lock)
            {
                Assert.Equal([1, 2, 3], _started);
            }

            Finish(1, car);
            await Until(() => Started() == 4);
            Finish(2, car);
            Finish(3, car);
            await Until(() => Started() == 5);
            lock (_lock)
            {
                Assert.Equal([1, 2, 3, 4, 5], _started);
                Assert.Equal(3, _max);
            }
        }
        finally
        {
            await car.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Cpu_makes_one_at_a_time()
    {
        var car = New(slots: 1);
        car.Add("ava", Season(3));
        await car.StartAsync(CancellationToken.None);
        try
        {
            await Until(() => Started() == 1);
            await Task.Delay(100);
            Assert.Equal(1, Started());
            Finish(1, car);
            await Until(() => Started() == 2);
            Assert.Equal(1, _max);
        }
        finally
        {
            await car.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Unpicking_stops_its_conversion_and_frees_the_slot()
    {
        var car = New(slots: 1);
        var season = Season(2);
        car.Add("ava", season);
        await car.StartAsync(CancellationToken.None);
        try
        {
            await Until(() => Started() == 1);
            Assert.True(car.Remove("ava", season[0].ItemId));
            await Until(() => Started() == 2); // episode 2 takes the freed slot
            lock (_lock)
            {
                Assert.Equal([season[0].ItemId], _cancelled);
            }
        }
        finally
        {
            await car.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void Next_is_the_earliest_pick_then_episode_order()
    {
        var t = DateTime.UtcNow;
        CarItem Item(int ep, DateTime at) => new() { ItemId = Guid.NewGuid(), EpisodeNumber = ep, SeasonNumber = 1, AddedUtc = at, State = CarFileState.Waiting };
        var later = Item(1, t.AddMinutes(5));
        var ep3 = Item(3, t);
        var ep2 = Item(2, t);
        var done = Item(1, t.AddMinutes(-5));
        done.State = CarFileState.Ready;
        Assert.Same(ep2, CarTripService.NextWaiting([later, ep3, ep2, done]));
    }
}

public class EncoderRetryTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 21, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_broken_result_is_tried_again_after_two_minutes_a_good_one_is_kept()
    {
        var broken = new EncoderReport { Working = ["libx264"] };
        var good = new EncoderReport { Working = ["hevc_nvenc"] };
        Assert.True(EncoderProbe.StillGood(broken, Now, Now.AddMinutes(1)));
        Assert.False(EncoderProbe.StillGood(broken, Now, Now.AddMinutes(3)));
        Assert.True(EncoderProbe.StillGood(good, Now, Now.AddDays(3)));
        Assert.False(EncoderProbe.StillGood(null, Now, Now));
        Assert.True(new EncoderReport { Working = ["libx265"] }.CanMakeHevc);
        Assert.False(broken.CanMakeHevc);
    }

    [Fact]
    public void The_problem_says_why_in_a_line()
    {
        Assert.Null(EncoderProbe.Problem("ffmpeg.exe", ["hevc_nvenc"], new Dictionary<string, string>()));
        Assert.Contains("Jellyfin hasn't set where ffmpeg is", EncoderProbe.Problem("", [], new Dictionary<string, string>()));
        var errors = new Dictionary<string, string>
        {
            ["hevc_nvenc"] = "OpenEncodeSessionEx failed: out of memory (10)",
            ["libx265"] = "Unknown encoder 'libx265'\nsecond line",
        };
        Assert.Equal("Unknown encoder 'libx265'", EncoderProbe.Problem("ffmpeg.exe", ["libx264"], errors));
        Assert.Equal("OpenEncodeSessionEx failed: out of memory (10)", EncoderProbe.Problem("ffmpeg.exe", [], new Dictionary<string, string> { ["hevc_nvenc"] = errors["hevc_nvenc"], ["libx265"] = "" }));
        Assert.Contains("car copies right now (Unknown encoder", CarTripService.ProblemText("Unknown encoder 'libx265'"));
    }
}
