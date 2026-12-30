using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using ReelForge.Services;
using Xunit;

namespace ReelForge.Tests;

/// <summary>
/// Saving room on the server: its car copy goes once every car player has that exact copy (the manifest keeps
/// listing it, so the players keep theirs), and the copies can live in another folder.
/// </summary>
public sealed class CarStorageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "reelforge-cars-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _other = Path.Combine(Path.GetTempPath(), "reelforge-cars2-" + Guid.NewGuid().ToString("N")[..8]);
    private bool _free = true;
    private string? _folder;

    public void Dispose()
    {
        foreach (var d in new[] { _dir, _other })
        {
            if (Directory.Exists(d))
            {
                Directory.Delete(d, true);
            }
        }
    }

    private CarTripService New() => new(null!, null!, _dir, NullLogger<CarTripService>.Instance, (_, _) => Task.CompletedTask, _ => Task.FromResult(1))
    {
        FreeSetting = () => _free,
        FolderSetting = () => _folder,
    };

    private static string Sha(char c) => new(c, 64);

    /// <summary>Two picked movies whose copies are made: ready, with a file each.</summary>
    private (CarTripService Car, Guid A, Guid B) TwoReady()
    {
        var car = New();
        var a = Make.Movie(@"D:\a.mkv") with { ItemId = Guid.NewGuid() };
        var b = Make.Movie(@"D:\b.mkv") with { ItemId = Guid.NewGuid() };
        car.Add("ava", [a, b]);
        string state = Path.Combine(_dir, "car-trip.json");
        var json = JsonNode.Parse(File.ReadAllText(state))!;
        foreach (var i in json["Items"]!.AsArray())
        {
            bool isA = i!["ItemId"]!.GetValue<Guid>() == a.ItemId;
            i["State"] = "Ready";
            i["Sha256"] = Sha(isA ? 'a' : 'b');
            i["SizeBytes"] = 1000;
            i["ReadyUtc"] = DateTime.UtcNow.AddMinutes(-5);
        }

        File.WriteAllText(state, json.ToJsonString());
        car = New();
        File.WriteAllText(car.FinalPath(a.ItemId), "video a");
        File.WriteAllText(car.FinalPath(b.ItemId), "video b");
        return (car, a.ItemId, b.ItemId);
    }

    private static CarDevice Player(string name, params (Guid Id, string Sha)[] have) => new()
    {
        Name = name,
        HaveItemIds = have.Select(h => h.Id).ToList(),
        HaveSha256 = have.ToDictionary(h => h.Id, h => h.Sha),
    };

    private static CarItem Item(CarTripService car, Guid id) => car.Items().Single(i => i.ItemId == id);

    [Fact]
    public void The_servers_copy_goes_once_the_car_has_it_and_the_car_keeps_it()
    {
        var (car, a, b) = TwoReady();
        string fileA = car.FinalPath(a);
        car.ReportDevice(Player("van", (a, Sha('a'))));

        Assert.False(File.Exists(fileA));
        Assert.True(Item(car, a).ServerCopyFreed);
        Assert.True(car.InManifest(Item(car, a))); // still listed: the player keeps its copy
        Assert.Null(car.ReadyFile(a)); // nothing to download from here
        Assert.True(File.Exists(car.FinalPath(b))); // the car doesn't have this one yet
        Assert.False(Item(car, b).ServerCopyFreed);

        var s = car.Storage();
        Assert.Equal((1, 1000L, 1, 1000L), (s.OnServer, s.OnServerBytes, s.Freed, s.FreedBytes));
    }

    [Fact]
    public void A_restart_doesnt_make_a_freed_copy_again()
    {
        var (car, a, _) = TwoReady();
        car.ReportDevice(Player("van", (a, Sha('a'))));
        var again = New();
        using var cts = new CancellationTokenSource();
        _ = again.StartAsync(cts.Token);
        Thread.Sleep(300);
        cts.Cancel();
        Assert.Equal(CarFileState.Ready, Item(again, a).State);
        Assert.True(again.InManifest(Item(again, a)));
    }

    [Fact]
    public void Every_player_needs_the_exact_copy()
    {
        var (car, a, _) = TwoReady();
        car.ReportDevice(Player("truck")); // a second car that doesn't have it yet
        car.ReportDevice(Player("van", (a, Sha('a'))));
        Assert.False(Item(car, a).ServerCopyFreed);
        Assert.True(File.Exists(car.FinalPath(a)));

        car.ReportDevice(Player("truck", (a, Sha('a'))));
        Assert.True(Item(car, a).ServerCopyFreed);
    }

    [Fact]
    public void A_different_copy_on_the_car_doesnt_count()
    {
        var (car, a, _) = TwoReady();
        car.ReportDevice(Player("van", (a, Sha('0'))));
        Assert.True(File.Exists(car.FinalPath(a)));
        Assert.False(Item(car, a).ServerCopyFreed);
    }

    [Fact]
    public void Nothing_goes_with_the_setting_off()
    {
        _free = false;
        var (car, a, _) = TwoReady();
        car.ReportDevice(Player("van", (a, Sha('a'))));
        Assert.True(File.Exists(car.FinalPath(a)));
    }

    [Fact]
    public void An_older_player_without_checksums_counts_when_it_reported_after_the_copy_was_made()
    {
        var (car, a, _) = TwoReady();
        car.ReportDevice(new CarDevice { Name = "van", HaveItemIds = [a] });
        Assert.True(Item(car, a).ServerCopyFreed);
    }

    [Fact]
    public void A_player_that_lost_a_freed_copy_gets_it_made_again()
    {
        var (car, a, _) = TwoReady();
        car.ReportDevice(Player("van", (a, Sha('a'))));
        Assert.True(Item(car, a).ServerCopyFreed);

        car.ReportDevice(Player("van")); // a new drive in the car
        var item = Item(car, a);
        Assert.Equal(CarFileState.Waiting, item.State);
        Assert.False(item.ServerCopyFreed);
        Assert.False(car.InManifest(item));
    }

    [Fact]
    public async Task Copies_move_to_the_folder_in_the_settings()
    {
        var (car, a, b) = TwoReady();
        File.WriteAllText(Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".part.mp4"), "half");
        _folder = _other;
        car.SettingsChanged();
        using var cts = new CancellationTokenSource();
        var run = car.StartAsync(cts.Token);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (car.FilesDir != Path.GetFullPath(_other))
        {
            Assert.True(DateTime.UtcNow < until, "timed out");
            await Task.Delay(20);
        }

        await cts.CancelAsync();
        Assert.Equal("video a", File.ReadAllText(Path.Combine(_other, a.ToString("N") + ".mp4")));
        Assert.True(File.Exists(Path.Combine(_other, b.ToString("N") + ".mp4")));
        Assert.False(File.Exists(Path.Combine(_dir, a.ToString("N") + ".mp4")));
        Assert.NotNull(car.ReadyFile(a));
        Assert.True(File.Exists(Path.Combine(_dir, "car-trip.json"))); // the list stays put

        // Remembered after a restart, and moving back to the default works too.
        var again = New();
        Assert.Equal(Path.GetFullPath(_other), again.FilesDir);
        Assert.Equal(Path.GetFullPath(_other), again.Storage().Folder);
    }

    [Fact]
    public async Task A_folder_that_cant_be_used_leaves_the_copies_where_they_are()
    {
        var (car, a, _) = TwoReady();
        string blocker = Path.Combine(_dir, "not-a-folder");
        File.WriteAllText(blocker, "x");
        _folder = Path.Combine(blocker, "car"); // under a file: can't be made
        using var cts = new CancellationTokenSource();
        _ = car.StartAsync(cts.Token);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (car.Storage().Problem is null)
        {
            Assert.True(DateTime.UtcNow < until, "timed out");
            await Task.Delay(20);
        }

        await cts.CancelAsync();
        Assert.Contains("Couldn't move the car copies", car.Storage().Problem);
        Assert.NotNull(car.ReadyFile(a));
        Assert.Equal(_dir, car.FilesDir);
    }
}
