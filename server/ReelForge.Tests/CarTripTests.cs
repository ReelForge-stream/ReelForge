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
    public void A_season_over_the_allowance_is_refused_whole()
    {
        var car = New();
        car.Add("ava", [Make.Movie(@"D:\m.mkv", duration: TimeSpan.FromHours(14))]);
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
