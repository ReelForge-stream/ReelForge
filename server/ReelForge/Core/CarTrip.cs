using System.Text.RegularExpressions;

namespace ReelForge.Core;

/// <summary>
/// Rules for Car Trip: the shows kids pick (from FamilyHub) to be copied onto the Backseat Cinema player in the car.
/// Pure logic, so it's testable: which ratings are allowed, how much each kid may pick, and the 720p HEVC copy.
/// </summary>
public static partial class CarTrip
{
    /// <summary>The car screen is 15.6" 1080p; 720p looks the same there and is half the size.</summary>
    public const int MaxWidth = 1280;

    /// <summary>About 0.75 GB an hour with audio, so 45 hours per kid is roughly 34 GB (about 100 GB for three kids).</summary>
    public const long TargetVideoBitrate = 1_500_000;

    public const double DefaultAllowanceHours = 45;

    /// <summary>The allowance before 45. A saved setting still at it is moved up once (<see cref="MigrateAllowance"/>).</summary>
    public const double OldDefaultAllowanceHours = 15;

    /// <summary>
    /// Jellyfin saves the plugin's settings, defaults included, so a server set up with 15 hours keeps 15 after the
    /// default changes. Moves a saved 15 to the new default, once; a limit someone chose themselves stays.
    /// Returns true when it changed something (then save).
    /// </summary>
    public static bool MigrateAllowance(ReelForge.PluginConfiguration c)
    {
        if (c.CarAllowanceVersion >= 2)
        {
            return false;
        }

        if (c.CarAllowanceHours == OldDefaultAllowanceHours)
        {
            c.CarAllowanceHours = DefaultAllowanceHours;
        }

        c.CarAllowanceVersion = 2;
        return true;
    }

    /// <summary>Car copies made at once on an NVENC GPU, so a whole season is ready sooner.</summary>
    public const int DefaultConcurrentJobs = 3;

    /// <summary>G to PG, in both the movie and the US TV rating systems.</summary>
    public static readonly IReadOnlyList<string> DefaultRatings = ["G", "PG", "TV-Y", "TV-Y7", "TV-Y7-FV", "TV-G", "TV-PG"];

    /// <summary>
    /// Brings ratings to one form: "us-pg", "US:PG" and " PG " all become "PG". "TV-PG" stays "TV-PG".
    /// Returns null for blank ratings (unrated titles are never allowed).
    /// </summary>
    public static string? NormalizeRating(string? rating)
    {
        if (string.IsNullOrWhiteSpace(rating))
        {
            return null;
        }

        string r = rating.Trim().ToUpperInvariant();
        var m = CountryPrefix().Match(r);
        if (m.Success && m.Groups[1].Value != "TV")
        {
            r = m.Groups[2].Value.Trim();
        }

        return r.Length == 0 ? null : r;
    }

    public static IReadOnlySet<string> ParseRatings(string? csv)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in (csv ?? string.Empty).Split(',', ';'))
        {
            if (NormalizeRating(part) is { } r)
            {
                set.Add(r);
            }
        }

        return set.Count > 0 ? set : new HashSet<string>(DefaultRatings, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsAllowed(string? rating, IReadOnlySet<string> allowed) =>
        NormalizeRating(rating) is { } r && allowed.Contains(r);

    /// <summary>Kid ids come from FamilyHub. Kept simple so they're safe in URLs, file names and logs.</summary>
    public static bool IsValidKid(string? kid) => kid is not null && KidId().IsMatch(kid);

    /// <summary>A kid's first name as the car screen shows it: trimmed, no control characters, at most 40 characters.</summary>
    public static string? NormalizeKidName(string? name)
    {
        if (name is null)
        {
            return null;
        }

        var clean = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length > 40)
        {
            clean = clean[..40].TrimEnd();
        }

        return clean.Length > 0 ? clean : null;
    }

    /// <summary>A kid's colour as #rrggbb, or null if it isn't one.</summary>
    public static string? NormalizeKidColor(string? color) =>
        color is not null && KidColor().IsMatch(color.Trim()) ? color.Trim().ToLowerInvariant() : null;

    /// <summary>The single car-copy size: 720p HEVC, never more bits than the source had.</summary>
    public static DownloadOption Option(MediaFile f)
    {
        long src = f.EffectiveVideoBitrate;
        long rate = src > 0 ? Math.Min(TargetVideoBitrate, Math.Max(src, 500_000)) : TargetVideoBitrate;
        return new DownloadOption("car", "Car 720p", MaxWidth, rate, DownloadPlan.Estimate(f, rate));
    }

    /// <summary>English audio when there is some, otherwise the first track.</summary>
    public static int PickAudio(MediaFile f)
    {
        for (int i = 0; i < f.AudioTracks.Count; i++)
        {
            if (f.AudioTracks[i].Language is { } l && (l.Equals("eng", StringComparison.OrdinalIgnoreCase) || l.Equals("en", StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }
        }

        return 0;
    }

    /// <summary>Null when the new picks fit in the kid's allowance; otherwise a message FamilyHub can show the kid.</summary>
    public static string? CheckAllowance(TimeSpan used, TimeSpan adding, double allowanceHours)
    {
        var allowance = TimeSpan.FromHours(allowanceHours);
        if (used + adding <= allowance)
        {
            return null;
        }

        var left = allowance - used;
        string leftText = left <= TimeSpan.Zero ? "no time left" : $"{Hours(left)} left";
        return $"That's {Hours(adding)} of shows, and you have {leftText} of your {allowanceHours:0.#} hours. Remove something first.";
    }

    public static string Hours(TimeSpan t)
    {
        if (t.TotalMinutes < 60)
        {
            return $"{Math.Max(1, (int)Math.Round(t.TotalMinutes))} min";
        }

        double h = Math.Round(t.TotalHours, 1);
        return h == 1 ? "1 hour" : $"{h:0.#} hours";
    }

    [GeneratedRegex(@"^([A-Z]{2})[-:/](.+)$")]
    private static partial Regex CountryPrefix();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$")]
    private static partial Regex KidId();

    [GeneratedRegex(@"^#[0-9A-Fa-f]{6}$")]
    private static partial Regex KidColor();
}
