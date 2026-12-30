using ReelForge.Core;
using ReelForge.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace ReelForge;

/// <summary>
/// ReelForge: a new front end and Media Manager running inside the Jellyfin engine.
/// The UI is served from this DLL at /reelforge, the Media Manager API at /MediaManager.
/// </summary>
public sealed class Plugin : BasePlugin<PluginConfiguration>
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        DataDirectory = Path.Combine(applicationPaths.DataPath, "reelforge");
        Directory.CreateDirectory(DataDirectory);
        if (CarTrip.MigrateAllowance(Configuration))
        {
            SaveConfiguration();
        }
    }

    public static Plugin? Instance { get; private set; }

    /// <summary>Gets where ReelForge keeps its job queue and holding-area manifest.</summary>
    public string DataDirectory { get; }

    public override string Name => "ReelForge";

    public override Guid Id => Guid.Parse("6f1d0c52-8a3e-4c1b-9b7e-3d5a2e9f4c71");

    public override string Description => "New UI plus Media Manager: duplicate finder and GPU space saver.";
}

public sealed class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the codec conversions produce.</summary>
    public TargetCodec TargetCodec { get; set; } = TargetCodec.Hevc;

    public QualityPreset Preset { get; set; } = QualityPreset.Balanced;

    /// <summary>Gets or sets a value indicating whether HDR10/HLG files may be converted. Off by default.</summary>
    public bool IncludeHdr { get; set; }

    /// <summary>Gets or sets how many days removed/replaced files stay in the holding area. 0 = delete immediately.</summary>
    public int HoldingDays { get; set; } = 14;

    /// <summary>Gets or sets a value indicating whether conversions wait while anyone is watching something.</summary>
    public bool PauseWhileStreaming { get; set; } = true;

    /// <summary>Gets or sets the hour (0-23, server local time) conversions may start, or -1 for any time.</summary>
    public int WindowStartHour { get; set; } = -1;

    /// <summary>Gets or sets the hour (0-23) after which no new conversion starts, or -1 for any time.</summary>
    public int WindowEndHour { get; set; } = -1;

    /// <summary>Gets or sets a value indicating whether this server converts files itself, as well as any agents.</summary>
    public bool ConvertOnServer { get; set; } = true;

    /// <summary>Gets or sets the OMDb API key used for IMDb and Rotten Tomatoes ratings (free at omdbapi.com).</summary>
    public string OmdbApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the key new agents (other PCs) use to pair with this server.</summary>
    public string AgentPairingKey { get; set; } = string.Empty;

    /// <summary>Gets or sets how often (minutes) libraries are checked for new or changed files. 0 = Jellyfin's default (12 hours).</summary>
    public int LibraryScanMinutes { get; set; } = 5;

    /// <summary>Gets or sets how many files convert at once. Quadro cards have no NVENC session limit.</summary>
    public int MaxConcurrentJobs { get; set; } = 1;

    /// <summary>Gets or sets how many hours of shows each kid may pick for the car (Car Trip / Backseat Cinema).</summary>
    public double CarAllowanceHours { get; set; } = CarTrip.DefaultAllowanceHours;

    /// <summary>Gets or sets which allowance migration ran: 2 = a saved old default of 15 hours became 45.</summary>
    public int CarAllowanceVersion { get; set; }

    /// <summary>Gets or sets the ratings kids may pick for the car, comma-separated. Unrated titles are never offered.</summary>
    public string CarRatings { get; set; } = string.Join(",", CarTrip.DefaultRatings);

    /// <summary>Gets or sets how many car copies the GPU makes at once (1-6). The CPU (x265) always makes one at a time.</summary>
    public int CarConcurrentJobs { get; set; } = CarTrip.DefaultConcurrentJobs;

    /// <summary>Gets or sets the folder car copies are kept in (a bigger drive, a NAS share). Blank: Jellyfin's data folder.</summary>
    public string CarFilesFolder { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the server's car copy is deleted once every car player has it.</summary>
    public bool CarFreeAfterDelivery { get; set; } = true;

    public ConversionSettings ToSettings() => new()
    {
        Codec = TargetCodec,
        Preset = Preset,
        IncludeHdr = IncludeHdr,
    };
}

/// <summary>Registers ReelForge's services with the Jellyfin host.</summary>
public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<LibraryReader>();
        serviceCollection.AddSingleton<ScanService>();
        serviceCollection.AddSingleton<HoldingArea>();
        serviceCollection.AddSingleton<EncoderProbe>();
        serviceCollection.AddSingleton<SavingsLedger>();
        serviceCollection.AddSingleton<AgentRegistry>();
        serviceCollection.AddSingleton<RatingsService>();
        serviceCollection.AddSingleton<TvUpdater>();
        serviceCollection.AddSingleton<PartyHub>();
        serviceCollection.AddSingleton<PartyGuests>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<PartyGuests>());
        serviceCollection.AddSingleton<ConversionQueue>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<ConversionQueue>());
        serviceCollection.AddSingleton<NetworkShares>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<NetworkShares>());
        serviceCollection.AddHostedService<UpdateFeed>();
        serviceCollection.AddSingleton<LibraryScanSchedule>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<LibraryScanSchedule>());
        serviceCollection.AddSingleton<DownloadService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<DownloadService>());
        serviceCollection.AddSingleton<CarTripService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<CarTripService>());
        serviceCollection.AddSingleton<WatchHistory>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<WatchHistory>());
        serviceCollection.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, FrontDoor>();
    }
}
