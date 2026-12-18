using System.Diagnostics;
using ReelForge.Core;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace ReelForge.Services;

public sealed record EncoderReport
{
    public string? GpuName { get; init; }

    public string? DriverVersion { get; init; }

    /// <summary>Gets encoders that passed a real test encode on this machine (not just "compiled in").</summary>
    public IReadOnlyCollection<string> Working { get; init; } = Array.Empty<string>();

    public bool HevcNvenc10Bit { get; init; }

    /// <summary>Gets a value indicating whether ffmpeg can turn HDR into normal colour (zscale filter).</summary>
    public bool CanToneMap { get; init; }

    public string Summary { get; init; } = string.Empty;

    /// <summary>Gets why nothing can make HEVC, in words (for example ffmpeg's own error), or null when something can.</summary>
    public string? Problem { get; init; }

    /// <summary>Gets a value indicating whether the GPU or the CPU can make HEVC (what car copies need).</summary>
    public bool CanMakeHevc => Working.Contains("hevc_nvenc") || Working.Contains("libx265");
}

/// <summary>
/// Finds out what this machine can really encode with. ffmpeg being *built* with NVENC says nothing
/// about the installed card (a Fermi-era Quadro has no NVENC at all; Pascal has HEVC but not AV1;
/// only Ada/Blackwell have AV1), so each encoder gets a half-second live test.
/// </summary>
public sealed class EncoderProbe
{
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<EncoderProbe> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private EncoderReport? _cached;
    private DateTime _cachedAt;

    /// <summary>
    /// A result where nothing can make HEVC is only trusted this long. It's usually a moment thing: Jellyfin hadn't
    /// set its ffmpeg path yet at startup, or the driver was busy. Without this it stuck until ReelForge restarted.
    /// </summary>
    internal static readonly TimeSpan RetryBrokenAfter = TimeSpan.FromMinutes(2);

    internal static bool StillGood(EncoderReport? cached, DateTime cachedAt, DateTime now) =>
        cached is not null && (cached.CanMakeHevc || now - cachedAt < RetryBrokenAfter);

    public EncoderProbe(IMediaEncoder mediaEncoder, ILogger<EncoderProbe> logger)
    {
        _mediaEncoder = mediaEncoder;
        _logger = logger;
    }

    public string FfmpegPath => _mediaEncoder.EncoderPath;

    public string FfprobePath => _mediaEncoder.ProbePath;

    public async Task<EncoderReport> GetAsync(bool refresh = false, CancellationToken ct = default)
    {
        if (!refresh && StillGood(_cached, _cachedAt, DateTime.UtcNow))
        {
            return _cached!;
        }

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && StillGood(_cached, _cachedAt, DateTime.UtcNow))
            {
                return _cached!;
            }

            var (gpu, driver) = await QueryNvidiaSmiAsync(ct).ConfigureAwait(false);
            var working = new HashSet<string>(StringComparer.Ordinal);
            var errors = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var enc in new[] { "hevc_nvenc", "av1_nvenc", "libx265", "libsvtav1", "h264_nvenc", "libx264" })
            {
                var (ok, err) = await TestEncodeAsync(enc, "yuv420p", ct).ConfigureAwait(false);
                if (ok)
                {
                    working.Add(enc);
                }
                else
                {
                    errors[enc] = err;
                }
            }

            bool hevc10 = working.Contains("hevc_nvenc") && (await TestEncodeAsync("hevc_nvenc", "p010le", ct).ConfigureAwait(false)).Ok;

            string summary = working.Contains("hevc_nvenc")
                ? $"GPU conversion ready on {gpu ?? "NVIDIA GPU"}" + (working.Contains("av1_nvenc") ? " (HEVC + AV1)" : " (HEVC)")
                : gpu is not null
                    ? $"{gpu} found but it can't encode HEVC (needs a Pascal or newer card). Using the CPU instead — much slower."
                    : "No NVIDIA encoder found. Conversions will use the CPU — much slower.";

            bool zscale = await HasFilterAsync("zscale", ct).ConfigureAwait(false);
            string? problem = Problem(FfmpegPath, working, errors);
            _cached = new EncoderReport
            {
                CanToneMap = zscale,
                GpuName = gpu,
                DriverVersion = driver,
                Working = working,
                HevcNvenc10Bit = hevc10,
                Summary = problem is null ? summary : $"Can't convert right now: {problem}",
                Problem = problem,
            };
            _cachedAt = DateTime.UtcNow;
            if (problem is null)
            {
                _logger.LogInformation("ReelForge encoders: {Summary} [{List}]", summary, string.Join(", ", working));
            }
            else
            {
                _logger.LogWarning(
                    "ReelForge: no HEVC encoder works ({Problem}). ffmpeg: {Path}. hevc_nvenc said: {Gpu}. libx265 said: {Cpu}. Trying again in {Minutes} minutes.",
                    problem,
                    FfmpegPath,
                    errors.GetValueOrDefault("hevc_nvenc"),
                    errors.GetValueOrDefault("libx265"),
                    RetryBrokenAfter.TotalMinutes);
            }

            return _cached;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Why nothing can make HEVC, or null when the GPU or CPU can. Short enough to show a parent.</summary>
    internal static string? Problem(string? ffmpegPath, IReadOnlyCollection<string> working, IReadOnlyDictionary<string, string> errors)
    {
        if (working.Contains("hevc_nvenc") || working.Contains("libx265"))
        {
            return null;
        }

        if (string.IsNullOrEmpty(ffmpegPath))
        {
            return "Jellyfin hasn't set where ffmpeg is yet (Dashboard → Playback → Transcoding)";
        }

        string said = new[] { "libx265", "hevc_nvenc" }
            .Select(e => errors.GetValueOrDefault(e))
            .Select(e => e?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault())
            .FirstOrDefault(e => !string.IsNullOrEmpty(e)) ?? "the test encode failed";
        return said.Length > 160 ? said[..157] + "…" : said;
    }

    private async Task<bool> HasFilterAsync(string name, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(FfmpegPath))
        {
            return false;
        }

        var psi = new ProcessStartInfo(FfmpegPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-filters");
        try
        {
            using var p = Process.Start(psi);
            if (p is null)
            {
                return false;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            _ = p.StandardError.ReadToEndAsync(timeout.Token);
            string list = await p.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return list.Split('\n').Any(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) == name);
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private async Task<(bool Ok, string Error)> TestEncodeAsync(string encoder, string pixFmt, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(FfmpegPath))
        {
            return (false, "no ffmpeg path");
        }

        var psi = new ProcessStartInfo(FfmpegPath)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
                 {
                     "-hide_banner", "-nostdin", "-loglevel", "error", "-f", "lavfi", "-i",
                     "testsrc2=size=1280x720:rate=24:duration=0.5", "-pix_fmt", pixFmt, "-c:v", encoder, "-f", "null", "-",
                 })
        {
            psi.ArgumentList.Add(arg);
        }

        try
        {
            using var p = Process.Start(psi);
            if (p is null)
            {
                return (false, "ffmpeg didn't start");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            _ = p.StandardOutput.ReadToEndAsync(timeout.Token);
            string err = await p.StandardError.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            if (p.ExitCode != 0)
            {
                _logger.LogDebug("ReelForge: {Encoder}/{Fmt} test failed: {Err}", encoder, pixFmt, err.Trim());
            }

            return (p.ExitCode == 0, err.Trim());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "the test encode took over 30 seconds");
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (false, $"ffmpeg couldn't run: {ex.Message}");
        }
    }

    private static async Task<(string? Gpu, string? Driver)> QueryNvidiaSmiAsync(CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--query-gpu=name,driver_version");
            psi.ArgumentList.Add("--format=csv,noheader");
            using var p = Process.Start(psi);
            if (p is null)
            {
                return (null, null);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            string line = (await p.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false)).Split('\n')[0].Trim();
            await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var parts = line.Split(',', StringSplitOptions.TrimEntries);
            return parts.Length >= 2 && p.ExitCode == 0 ? (parts[0], parts[1]) : (null, null);
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    /// <summary>Picks the encoder for one file, dropping to CPU for 10-bit sources if the card can't do 10-bit HEVC.</summary>
    public static EncoderChoice? ChooseFor(MediaFile f, ConversionSettings s, EncoderReport report) =>
        ChooseFor(f, s, report.Working, report.HevcNvenc10Bit ? ["hevc_nvenc"] : [], allowCpu: true);

    /// <summary>
    /// Picks the encoder from a list of working ones (this server's or an agent's). For 10-bit sources a
    /// GPU HEVC encoder is only used if it passed a 10-bit test (<paramref name="tenBitHevc"/>).
    /// </summary>
    public static EncoderChoice? ChooseFor(MediaFile f, ConversionSettings s, IEnumerable<string> working, IEnumerable<string> tenBitHevc, bool allowCpu)
    {
        var set = new HashSet<string>(working, StringComparer.Ordinal);
        bool tenBit = f.BitDepth >= 10 || f.Range is DynamicRange.Hdr10 or DynamicRange.Hlg;
        if (tenBit && s.Codec == TargetCodec.Hevc)
        {
            var ok = new HashSet<string>(tenBitHevc, StringComparer.Ordinal);
            set.RemoveWhere(e => e is "hevc_nvenc" or "hevc_amf" && !ok.Contains(e));
        }

        return FfmpegArgs.Choose(s.Codec, set, allowCpu);
    }
}
