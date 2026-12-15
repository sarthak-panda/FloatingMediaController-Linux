using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace WindowSpike;

// Made-up rows matching the Windows README screenshot, so the two can be compared side by side.
// The real ViewModels are ported from the main repository in Phase 3.

public sealed class SampleRow
{
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public Bitmap? Artwork { get; init; }
    public Bitmap? Badge { get; init; }
    public bool HasArtwork => Artwork != null;
    public bool HasBadge => Badge != null;
    public string PlayGlyph { get; init; } = Glyphs.Play;
    public bool CanPrevious { get; init; } = true;
    public bool CanNext { get; init; } = true;
    public bool CanPlayPause { get; init; } = true;
    public bool HasTimeline { get; init; } = true;
    public string PositionText { get; init; } = "";
    public string DurationText { get; init; } = "";
    public double PositionSeconds { get; set; }
    public double DurationSeconds { get; init; } = 1;
    public double Volume { get; set; }
    public string VolumeText => $"{Math.Round(Volume)}%";
}

public sealed class SampleWidget
{
    public int SessionCount => Sessions.Count;
    public string OutputDeviceName { get; } = "Speakers";
    public double MasterVolume { get; set; } = 70;
    public string MasterVolumeText => $"{Math.Round(MasterVolume)}%";
    public ObservableCollection<SampleRow> Sessions { get; } = new()
    {
        new SampleRow
        {
            Title = "Rainy Window Lo-Fi Mix", Subtitle = "YouTube • Firefox",
            Artwork = Load("rainy.png"), Badge = Load("badge-youtube.png"), PlayGlyph = Glyphs.Pause,
            PositionText = "23:43", DurationText = "1:30:00", PositionSeconds = 1423, DurationSeconds = 5400, Volume = 62,
        },
        new SampleRow
        {
            Title = "Paper Lanterns", Subtitle = "The Quiet Harbour • Spotify",
            Artwork = Load("lanterns.png"), Badge = Load("badge-spotify.png"),
            PositionText = "0:58", DurationText = "3:34", PositionSeconds = 58, DurationSeconds = 214, Volume = 85,
        },
        new SampleRow
        {
            Title = "Holiday by the sea", Subtitle = "Videos",
            Artwork = Load("holiday.png"), Badge = Load("badge-player.png"), CanPrevious = false,
            PositionText = "10:11", DurationText = "45:10", PositionSeconds = 611, DurationSeconds = 2710, Volume = 100,
        },
        new SampleRow
        {
            Title = "Zoom", Subtitle = "Call audio • volume only",
            Artwork = Load("app-zoom.png"), PlayGlyph = Glyphs.Call, CanPrevious = false, CanNext = false,
            CanPlayPause = false, HasTimeline = false, Volume = 74,
        },
    };

    private static Bitmap Load(string name) => new(AssetLoader.Open(new Uri($"avares://WindowSpike/Assets/Art/{name}")));
}

/// <summary>Segoe Fluent Icons code points on Windows → Fluent UI System Icons on Linux.</summary>
public static class Glyphs
{
    public const string Play = "";       // Segoe E768
    public const string Pause = "";      // Segoe E769
    public const string Call = "";       // Segoe E717
}
