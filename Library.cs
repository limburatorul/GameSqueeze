using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GameSqueeze;

/// <summary>One game folder. Persisted fields are saved in state.json; [JsonIgnore] ones are runtime only.</summary>
public class Game : INotifyPropertyChanged
{
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    public string Path { get; set; } = "";
    public long Size { get; set; } = -1;
    public long OnDisk { get; set; } = -1;
    /// <summary>WOF algorithm the folder is currently compressed with, null if not compressed.</summary>
    public string? Algorithm { get; set; }
    /// <summary>Estimated on-disk size after compressing with EstimateAlgorithm, -1 if never analyzed.</summary>
    public long Estimate { get; set; } = -1;
    public string? EstimateAlgorithm { get; set; }
    public DateTime? AnalyzedAt { get; set; }
    public bool Excluded { get; set; }
    /// <summary>On-disk size right after our last compression: the baseline for spotting patches.</summary>
    public long CompressedOnDisk { get; set; } = -1;
    public DateTime? CompressedAt { get; set; }

    /// <summary>Bytes added on disk since the last compression (uncompressed files from a patch).</summary>
    [JsonIgnore] public long NewData => Algorithm != null && CompressedOnDisk >= 0 && OnDisk >= 0 ? Math.Max(0, OnDisk - CompressedOnDisk) : 0;
    [JsonIgnore] public bool NeedsRecompress => Algorithm != null && (NewData > Library.PatchThreshold || ChangedAt != null);

    /// <summary>The launcher library folder this game lives in (e.g. G:\SteamLibrary), for the Drives page.</summary>
    [JsonIgnore]
    public string LibraryRoot
    {
        get
        {
            var p = Path;
            int i = p.IndexOf(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase);
            if (i > 0) return p[..i];
            if (Source == "Xbox") p = System.IO.Path.GetDirectoryName(p) ?? p; // ...\Game\Content
            return Source == "Manual" ? p : System.IO.Path.GetDirectoryName(p) ?? p; // Folder: the library folder itself
        }
    }

    /// <summary>Number of files at the last measurement; the denominator for compression progress.</summary>
    public long FileCount { get; set; } = -1;
    /// <summary>0..100 while a job runs on this game, -1 otherwise.</summary>
    [JsonIgnore] public double Progress { get; set; } = -1;
    [JsonIgnore] public bool HasProgress => Progress >= 0;
    [JsonIgnore] public string ProgressText => Progress < 0 ? "" : $"{Progress:0}%";
    [JsonIgnore] public string? Activity { get; set; }
    [JsonIgnore] public bool Busy { get; set; }
    /// <summary>Last time the folder watcher saw a change (an update in progress), null if none pending.</summary>
    [JsonIgnore] public DateTime? ChangedAt { get; set; }
    /// <summary>Watcher events before this are our own compact.exe run settling, not a game update.</summary>
    [JsonIgnore] public DateTime IgnoreChangesUntil { get; set; }
    [JsonIgnore] public long Gain => Estimate < 0 || OnNetwork ? -1 : Size - Estimate;

    private bool? _onNetwork;
    /// <summary>WOF doesn't work over SMB (compact.exe: "The file system does not support compression"), so these are never queued.</summary>
    [JsonIgnore]
    public bool OnNetwork => _onNetwork ??= Path.StartsWith(@"\\")
        || new System.IO.DriveInfo(System.IO.Path.GetPathRoot(Path)!).DriveType == System.IO.DriveType.Network;
    /// <summary>Largest launcher-looking .exe in the folder, used for the row icon. "" = searched, none found.</summary>
    public string? ExePath { get; set; }
    [JsonIgnore] public System.Windows.Media.ImageSource? Icon { get; set; }

    // Space bar segments (star widths): what stays on disk | what compression already saved | what it could still save.
    [JsonIgnore] public System.Windows.GridLength BarDisk => Star(Algorithm != null ? OnDisk : Gain >= 0 ? Estimate : Size);
    [JsonIgnore] public System.Windows.GridLength BarSaved => Star(Algorithm != null ? Size - OnDisk : 0);
    [JsonIgnore] public System.Windows.GridLength BarPotential => Star(Algorithm == null ? Gain : 0);
    [JsonIgnore] public double BarSavedMin => Algorithm != null && Size > OnDisk && OnDisk >= 0 ? 6 : 0;
    [JsonIgnore] public double BarPotentialMin => Algorithm == null && Gain > 0 ? 6 : 0;
    private static System.Windows.GridLength Star(long v) => new(Math.Max(0, v), System.Windows.GridUnitType.Star);

    [JsonIgnore] public string Subtitle => $"{Source} · {Drive}";
    [JsonIgnore] public string NewDataText => ChangedAt != null && NewData < Library.PatchThreshold ? "updating…" : $"+{Library.Gb(NewData)}";
    [JsonIgnore] public string CompressedAtText => CompressedAt is { } t ? $"{t:dd.MM.yyyy HH:mm} · {Algorithm}" : Algorithm ?? "";

    [JsonIgnore] public string Drive => System.IO.Path.GetPathRoot(Path)?.TrimEnd('\\') ?? "";
    [JsonIgnore] public string SizeText => Size < 0 ? "…" : Library.Gb(Size);
    [JsonIgnore] public string OnDiskText => OnDisk < 0 ? "…" : Library.Gb(OnDisk);
    [JsonIgnore] public double SavedPercent => Size <= 0 || OnDisk < 0 ? 0 : 100.0 * (Size - OnDisk) / Size;
    [JsonIgnore] public double PotentialPercent => Size <= 0 || Estimate < 0 ? 0 : 100.0 * (Size - Estimate) / Size;
    [JsonIgnore] public string SavedText => Size <= 0 || OnDisk < 0 ? "" : $"{SavedPercent:0}%";

    /// <summary>Drives row colouring and the status filter: Working, Excluded, Compressed, Analyzed, Unknown.</summary>
    [JsonIgnore]
    public string Status => Activity != null ? "Working" : OnNetwork ? "Network" : Excluded ? "Excluded" : Algorithm != null ? "Compressed"
        : Estimate >= 0 ? "Analyzed" : "Unknown";

    [JsonIgnore]
    public string StatusText => Activity ?? (OnNetwork ? "Network drive" : Excluded ? "Excluded"
        : Algorithm != null ? $"Compressed ({Algorithm})" : "Not compressed");

    [JsonIgnore]
    public string ResultLine1 => Activity ?? (OnNetwork ? "Can't compress over the network" : Algorithm != null ? $"{Library.Gb(Size - OnDisk)} saved ({Library.Pct(SavedPercent)})"
        : Estimate >= 0 ? $"~{Library.Gb(Gain)} potential ({Library.ApproxPct(PotentialPercent)})" : Size < 0 ? "Measuring…" : "Not analyzed");

    [JsonIgnore]
    public string ResultLine2 => Activity != null ? "" : OnNetwork ? "" : Algorithm != null ? $"{SavedText} · {Algorithm}"
        : Estimate >= 0 ? $"~{PotentialPercent:0}% · {EstimateAlgorithm}" : "";

    [JsonIgnore]
    public string AnalyzedText => OnNetwork ? "To compress it, move the game to a local NTFS drive." : AnalyzedAt is { } t
        ? $"Analyzed {t:yyyy-MM-dd HH:mm} with {EstimateAlgorithm}: ~{PotentialPercent:0.0}% can be saved."
        : "Not analyzed yet.";

    public event PropertyChangedEventHandler? PropertyChanged;
    public void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
}

public static partial class Library
{
    public static readonly string[] Algorithms = ["XPRESS4K", "XPRESS8K", "XPRESS16K", "LZX"];

    /// <summary>New data on disk above this after a compression counts as a patch worth recompressing.</summary>
    public const long PatchThreshold = 50L * 1024 * 1024;

    // ---------------------------------------------------------------- system usage

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out long idle, out long kernel, out long user);

    private static (long idle, long total) _lastCpu;

    /// <summary>CPU use in % since the previous call (first call returns 0).</summary>
    public static double CpuPercent()
    {
        if (!GetSystemTimes(out long idle, out long kernel, out long user)) return 0;
        long total = kernel + user; // kernel time includes idle time
        var (pi, pt) = _lastCpu;
        _lastCpu = (idle, total);
        long dt = total - pt;
        return pt == 0 || dt <= 0 ? 0 : 100.0 * (dt - (idle - pi)) / dt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GlobalMemoryStatusEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatus(ref MemoryStatusEx status);

    public static (long used, long total) Memory()
    {
        var m = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatus(ref m) ? ((long)(m.TotalPhys - m.AvailPhys), (long)m.TotalPhys) : (0, 0);
    }

    /// <summary>Every subfolder of a library folder is treated as one game (custom libraries, ROM collections per system, ...).</summary>
    public static List<Game> FolderGames(string library) =>
        !Directory.Exists(library) ? [] :
        Directory.GetDirectories(library).Select(d => new Game
        {
            Name = System.IO.Path.GetFileName(d),
            Source = "Folder",
            Path = System.IO.Path.GetFullPath(d).TrimEnd('\\'),
        }).ToList();

    /// <summary>Whole percent, but "&lt;1%" instead of a misleading "0%" for small non-zero values.</summary>
    public static string Pct(double p) => p is > 0 and < 1 ? "<1%" : $"{p:0}%";
    /// <summary>Same for estimates: "~24%", but "<1%" rather than "~<1%".</summary>
    public static string ApproxPct(double p) => p is > 0 and < 1 ? "<1%" : $"~{p:0}%";

    public static string Gb(long bytes) => bytes switch
    {
        >= 1L << 40 => $"{bytes / (double)(1L << 40):0.00} TB",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GB",
        _ => $"{bytes / (double)(1L << 20):0.0} MB",
    };

    // ---------------------------------------------------------------- icons

    private static readonly string[] NotTheGame = ["unins", "setup", "redist", "crash", "vc_", "dxsetup", "dotnet", "launcherhelper", "uninstall", "ue4prereq", "easyanticheat", "be_service"];

    /// <summary>Largest .exe within three levels that doesn't look like an installer or helper.</summary>
    public static string FindExe(string dir)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true };
        return new DirectoryInfo(dir).EnumerateFiles("*.exe", opts)
            .Where(f => !NotTheGame.Any(n => f.Name.Contains(n, StringComparison.OrdinalIgnoreCase)))
            .MaxBy(f => f.Length)?.FullName ?? "";
    }

    /// <summary>Frozen bitmap of the exe's icon, or null. Safe to call from a background thread.</summary>
    public static System.Windows.Media.ImageSource? LoadIcon(string exe)
    {
        if (exe == "" || !File.Exists(exe)) return null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
            if (icon == null) return null;
            var bmp = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(icon.Handle, System.Windows.Int32Rect.Empty,
                System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ExternalException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- detection

    public static List<Game> FindGames()
    {
        var games = new List<Game>();
        void Add(string? name, string source, string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
            path = System.IO.Path.GetFullPath(path).TrimEnd('\\');
            if (string.IsNullOrWhiteSpace(name)) name = System.IO.Path.GetFileName(path);
            games.Add(new Game { Name = name, Source = source, Path = path });
        }

        // Each launcher is independent: one broken launcher install must not hide the others.
        foreach (var detect in new Action<Action<string?, string, string?>>[] { Steam, Epic, Gog, Ubisoft, BattleNet, Xbox })
        {
            try { detect(Add); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Debug.WriteLine($"{detect.Method.Name}: {ex.Message}");
            }
        }

        return games.DistinctBy(g => g.Path, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Name).ToList();
    }

    private static void Steam(Action<string?, string, string?> add)
    {
        if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is not string steam) return;
        var vdf = System.IO.Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        var libs = File.Exists(vdf) ? SteamLibraryPaths(File.ReadAllText(vdf)) : [];
        foreach (var lib in libs.Append(steam).Select(System.IO.Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var apps = System.IO.Path.Combine(lib, "steamapps");
            if (!Directory.Exists(apps)) continue;
            foreach (var acf in Directory.GetFiles(apps, "appmanifest_*.acf"))
            {
                var (name, dir) = SteamManifest(File.ReadAllText(acf));
                if (dir != "") add(name, "Steam", System.IO.Path.Combine(apps, "common", dir));
            }
        }
    }

    private static void Epic(Action<string?, string, string?> add)
    {
        var dir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"Epic\EpicGamesLauncher\Data\Manifests");
        if (!Directory.Exists(dir)) return;
        foreach (var item in Directory.GetFiles(dir, "*.item"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(item));
                var root = doc.RootElement;
                add(root.GetProperty("DisplayName").GetString(), "Epic", root.GetProperty("InstallLocation").GetString());
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // Corrupt or half-written manifest: skip it.
            }
        }
    }

    private static RegistryKey Hklm32 => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);

    private static void Gog(Action<string?, string, string?> add)
    {
        using var games = Hklm32.OpenSubKey(@"SOFTWARE\GOG.com\Games");
        foreach (var id in games?.GetSubKeyNames() ?? [])
        {
            using var k = games!.OpenSubKey(id);
            add(k?.GetValue("gameName") as string, "GOG", k?.GetValue("path") as string);
        }
    }

    private static void Ubisoft(Action<string?, string, string?> add)
    {
        using var installs = Hklm32.OpenSubKey(@"SOFTWARE\Ubisoft\Launcher\Installs");
        foreach (var id in installs?.GetSubKeyNames() ?? [])
        {
            using var k = installs!.OpenSubKey(id);
            add(null, "Ubisoft", (k?.GetValue("InstallDir") as string)?.Replace('/', '\\'));
        }
    }

    private static void BattleNet(Action<string?, string, string?> add)
    {
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            using var uninstall = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view)
                .OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            foreach (var id in uninstall?.GetSubKeyNames() ?? [])
            {
                using var k = uninstall!.OpenSubKey(id);
                var name = k?.GetValue("DisplayName") as string;
                if ((k?.GetValue("Publisher") as string)?.StartsWith("Blizzard", StringComparison.OrdinalIgnoreCase) == true
                    && name != "Battle.net")
                    add(name, "Battle.net", k!.GetValue("InstallLocation") as string);
            }
        }
    }

    private static void Xbox(Action<string?, string, string?> add)
    {
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            var marker = System.IO.Path.Combine(drive.RootDirectory.FullName, ".GamingRoot");
            if (!File.Exists(marker)) continue;
            foreach (var root in GamingRoots(File.ReadAllBytes(marker)))
            {
                var dir = System.IO.Path.Combine(drive.RootDirectory.FullName, root);
                if (!Directory.Exists(dir)) continue;
                foreach (var game in Directory.GetDirectories(dir))
                {
                    var content = System.IO.Path.Combine(game, "Content");
                    if (Directory.Exists(content)) add(System.IO.Path.GetFileName(game), "Xbox", content);
                }
            }
        }
    }

    /// <summary>.GamingRoot = "RGBX", uint32 count, then UTF-16 zero-terminated folder names relative to the drive root.</summary>
    public static List<string> GamingRoots(byte[] data) =>
        data.Length < 8 || Encoding.ASCII.GetString(data, 0, 4) != "RGBX" ? [] :
        Encoding.Unicode.GetString(data, 8, (data.Length - 8) & ~1)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Take(BitConverter.ToInt32(data, 4)).ToList();

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"")]
    private static partial Regex VdfPath();

    public static List<string> SteamLibraryPaths(string vdf) =>
        VdfPath().Matches(vdf).Select(m => Unescape(m.Groups[1].Value)).ToList();

    public static (string name, string installDir) SteamManifest(string acf) =>
        (Field(acf, "name"), Field(acf, "installdir"));

    private static string Field(string text, string key)
    {
        var m = Regex.Match(text, $"\"{key}\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase);
        return m.Success ? Unescape(m.Groups[1].Value) : "";
    }

    private static string Unescape(string s) => s.Replace(@"\\", @"\");

    // ---------------------------------------------------------------- measuring

    [LibraryImport("kernel32.dll", EntryPoint = "GetCompressedFileSizeW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint GetCompressedFileSize(string name, out uint high);

    [StructLayout(LayoutKind.Sequential)]
    private struct WofFileCompressionInfo { public uint Algorithm; public uint Flags; }

    [LibraryImport("wofutil.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int WofIsExternalFile(string path, [MarshalAs(UnmanagedType.Bool)] out bool isExternal,
        out uint provider, out WofFileCompressionInfo info, ref uint length);

    private const uint WofProviderFile = 2;
    // FILE_PROVIDER_COMPRESSION_* values: 0 XPRESS4K, 1 LZX, 2 XPRESS8K, 3 XPRESS16K.
    private static readonly string[] WofAlgorithms = ["XPRESS4K", "LZX", "XPRESS8K", "XPRESS16K"];

    private static readonly EnumerationOptions AllFiles = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    /// <summary>Logical size, real allocated size, and the WOF algorithm in use (null if none found).</summary>
    public static (long size, long onDisk, string? algorithm, long files) Measure(string dir)
    {
        long size = 0, onDisk = 0, files = 0;
        string? algorithm = null;
        int probed = 0;
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", AllFiles))
        {
            files++;
            size += f.Length;
            uint low = GetCompressedFileSize(f.FullName, out uint high);
            long disk = low == uint.MaxValue && Marshal.GetLastPInvokeError() != 0 ? f.Length : ((long)high << 32) | low;
            onDisk += disk;

            // ponytail: algorithm read from the first compressed file among the first 2000; enough for folders compressed as a whole.
            if (algorithm == null && probed < 2000 && disk < f.Length)
            {
                probed++;
                uint len = (uint)Marshal.SizeOf<WofFileCompressionInfo>();
                if (WofIsExternalFile(f.FullName, out bool ext, out uint provider, out var info, ref len) >= 0
                    && ext && provider == WofProviderFile && info.Algorithm < WofAlgorithms.Length)
                    algorithm = WofAlgorithms[info.Algorithm];
            }
        }
        return (size, onDisk, algorithm, files);
    }

    // ---------------------------------------------------------------- estimating

    [LibraryImport("cabinet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateCompressor(uint algorithm, nint allocationRoutines, out nint handle);

    [LibraryImport("cabinet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Compress(nint handle, byte[] src, nuint srcSize, byte[] dst, nuint dstSize, out nuint compressedSize);

    [LibraryImport("cabinet.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseCompressor(nint handle);

    private const uint CompressAlgorithmXpressHuff = 4, CompressRaw = 1u << 29;
    private const int ChunksPerFile = 256;

    private static int ChunkSize(string algorithm) => algorithm switch
    {
        "XPRESS4K" => 4096,
        "XPRESS8K" => 8192,
        "XPRESS16K" => 16384,
        _ => 32768, // LZX
    };

    /// <summary>
    /// Estimates on-disk size after WOF compression by compressing sample chunks of every file in memory.
    /// ponytail: uses XPRESS-Huffman from cabinet.dll for all algorithms, so LZX is underestimated by a few %;
    /// up to 256 evenly spaced chunks per file, so huge archives are sampled, not read whole.
    /// </summary>
    /// <param name="bytesDone">Reports bytes of files processed so far, at most ~5 times a second.</param>
    public static long Estimate(string dir, string algorithm, IProgress<long> bytesDone, CancellationToken ct) =>
        Estimate(new DirectoryInfo(dir).EnumerateFiles("*", AllFiles), algorithm, bytesDone, ct);

    public static long Estimate(IEnumerable<FileInfo> files, string algorithm, IProgress<long> bytesDone, CancellationToken ct)
    {
        if (!CreateCompressor(CompressAlgorithmXpressHuff | CompressRaw, 0, out var h))
            throw new InvalidOperationException($"CreateCompressor failed ({Marshal.GetLastPInvokeError()}).");
        try
        {
            int chunk = ChunkSize(algorithm);
            var src = new byte[chunk];
            var dst = new byte[chunk * 2];
            long total = 0, done = 0;
            var lastReport = Stopwatch.StartNew();
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                total += EstimateFile(h, f, src, dst);
                done += f.Length;
                if (lastReport.ElapsedMilliseconds > 200) { bytesDone.Report(done); lastReport.Restart(); }
            }
            bytesDone.Report(done);
            return total;
        }
        finally
        {
            CloseCompressor(h);
        }
    }

    private static long EstimateFile(nint h, FileInfo f, byte[] src, byte[] dst)
    {
        const int cluster = 4096;
        if (f.Length <= cluster) return f.Length; // WOF can't save anything below one cluster.
        int chunk = src.Length;
        long chunks = (f.Length + chunk - 1) / chunk;
        try
        {
            using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
            long read = 0, packed = 0;
            long samples = Math.Min(chunks, ChunksPerFile);
            for (long i = 0; i < samples; i++)
            {
                fs.Position = chunks * i / samples * chunk;
                int n = fs.ReadAtLeast(src, chunk, throwOnEndOfStream: false);
                if (n == 0) break;
                var input = n == chunk ? src : src[..n];
                long c = Compress(h, input, (nuint)n, dst, (nuint)dst.Length, out var size) ? (long)size : n;
                read += n;
                packed += Math.Min(c, n); // WOF stores a chunk raw when compressing doesn't help.
            }
            if (read == 0) return f.Length;
            long est = (long)(f.Length * (double)packed / read) + chunks * 8; // + chunk offset table
            return Math.Min(f.Length, (est + cluster - 1) / cluster * cluster);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return f.Length; // Locked or unreadable: assume it stays as is.
        }
    }

    // ---------------------------------------------------------------- compact.exe

    /// <summary>
    /// Runs compact.exe on a whole folder. algorithm = XPRESS4K/8K/16K/LZX to compress, null to decompress.
    /// onProgress gets the share of bytes done (0..1): compact prints one line per finished file
    /// ("name   size : size = ratio [OK]"), and each recognised name adds that file's size.
    /// </summary>
    public static async Task<int> RunCompact(string dir, string? algorithm, Action<double> onProgress, CancellationToken ct)
    {
        // Sizes by file name; a name can repeat across subfolders, so each holds a queue.
        var sizes = new Dictionary<string, Queue<long>>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        await Task.Run(() =>
        {
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", AllFiles))
            {
                if (!sizes.TryGetValue(f.Name, out var q)) sizes[f.Name] = q = new Queue<long>();
                q.Enqueue(f.Length);
                total += f.Length;
            }
        }, ct);

        var mode = algorithm == null ? "/U /EXE" : $"/C /EXE:{algorithm}";
        var psi = new ProcessStartInfo("compact.exe", $"{mode} /I /S:\"{dir.TrimEnd('\\')}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("compact.exe did not start.");
        using var _ = ct.Register(() => { try { p.Kill(); } catch (InvalidOperationException) { } });

        long done = 0;
        while (await p.StandardOutput.ReadLineAsync() is { } line)
        {
            // Compress lines: "name   123 :   45 = 2.7 to 1 [OK]"; decompress lines: "name [OK]".
            // Folder headers and the summary don't match a file name, so they don't count.
            var text = line.TrimStart();
            int gap = text.IndexOf("  ", StringComparison.Ordinal);
            int tag = text.EndsWith(']') ? text.LastIndexOf(" [", StringComparison.Ordinal) : -1;
            var name = gap > 0 ? text[..gap] : tag > 0 ? text[..tag] : null;
            if (name != null && sizes.TryGetValue(name, out var q) && q.Count > 0)
            {
                done += q.Dequeue();
                onProgress(total == 0 ? 1 : (double)done / total);
            }
        }

        await p.WaitForExitAsync();
        ct.ThrowIfCancellationRequested();
        return p.ExitCode;
    }

    // ---------------------------------------------------------------- idle

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size; public uint Time; }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LastInputInfo info);

    /// <summary>Time since the last keyboard or mouse input in the session.</summary>
    public static TimeSpan IdleTime()
    {
        var lii = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref lii) ? TimeSpan.FromMilliseconds((uint)Environment.TickCount - lii.Time) : TimeSpan.Zero;
    }

    // ---------------------------------------------------------------- self-check

    public static void SelfCheck()
    {
        const string vdf = """
            "libraryfolders"
            {
                "0" { "path" "C:\\Program Files (x86)\\Steam" "apps" { "228980" "1" } }
                "1" { "path" "D:\\SteamLibrary" }
            }
            """;
        Debug.Assert(SteamLibraryPaths(vdf).SequenceEqual([@"C:\Program Files (x86)\Steam", @"D:\SteamLibrary"]), "libraryfolders.vdf");

        const string acf = """
            "AppState"
            {
                "appid"      "620"
                "name"       "Portal 2"
                "installdir" "Portal 2"
                "UserConfig" { "language" "english" }
            }
            """;
        Debug.Assert(SteamManifest(acf) == ("Portal 2", "Portal 2"), "appmanifest");

        byte[] gamingRoot = [.. "RGBX"u8, 1, 0, 0, 0, .. Encoding.Unicode.GetBytes("XboxGames\0")];
        Debug.Assert(GamingRoots(gamingRoot).SequenceEqual(["XboxGames"]), ".GamingRoot");
    }
}
