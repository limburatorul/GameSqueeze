using System.IO;
using System.Text.Json;

namespace GameSqueeze;

public class Settings
{
    public string Algorithm { get; set; } = "XPRESS8K";
    public string Theme { get; set; } = GameSqueeze.Theme.Plum;
    public bool AutoRecompress { get; set; } = true;
    public bool IdleOnly { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    /// <summary>Folders whose subfolders are each a game (custom libraries, ROM collections, ...).</summary>
    public List<string> LibraryFolders { get; set; } = [];
    /// <summary>Launcher libraries the user removed from the list: skipped by every scan.</summary>
    public List<string> HiddenLibraries { get; set; } = [];
    /// <summary>Folders searched (with subfolders) on the ROMs page.</summary>
    public List<string> RomFolders { get; set; } = [];
}

/// <summary>Kind: Scan, Analyze, Compress, Decompress, Warning, Error. Status: Completed, Warning, Error, Canceled.</summary>
public record ActivityEntry(DateTime Time, string Kind, string Game, string Details, string Status)
{
    public string TimeText => Time.ToString("MM-dd HH:mm:ss");
    public string KindText => Kind switch
    {
        "Scan" => "Scan",
        "Analyze" => "Analysis",
        "Compress" => "Compression",
        "Decompress" => "Decompression",
        "Warning" => "Warning",
        _ => "Error",
    };
    public string StatusText => Status switch
    {
        "Completed" => "Done",
        "Warning" => "Warning",
        "Canceled" => "Canceled",
        _ => "Error",
    };
    public string Label => Game != "" ? Game : Details;
    public override string ToString() =>$"{TimeText} {KindText} {Game} {Details} {StatusText}";
}

/// <summary>Everything that survives a restart: settings, known games, measurements, analyses and the activity log.</summary>
public class Store
{
    public const int MaxActivity = 2000;

    public Settings Settings { get; set; } = new();
    public List<Game> Games { get; set; } = [];
    public List<ActivityEntry> Activity { get; set; } = [];

    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameSqueeze", "state.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static Store Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<Store>(File.ReadAllText(FilePath), Json) ?? new() : new();
        }
        catch (JsonException)
        {
            // Broken file (e.g. hand-edited): keep a copy for inspection and start fresh rather than refusing to open.
            File.Copy(FilePath, FilePath + ".broken", overwrite: true);
            return new();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, overwrite: true); // atomic replace: a crash mid-write never leaves a half file
    }
}
