using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace GameSqueeze;

/// <summary>
/// A disc image converted to a format emulators read directly (lossless; the original is kept):
/// CD (PS1, Dreamcast, PS2 on CD) and DVD (PS2, PSP) -> CHD with chdman, Xbox -> trimmed XISO with extract-xiso,
/// Xbox 360 -> Games on Demand with iso2god.
/// </summary>
public class Rom : INotifyPropertyChanged
{
    public string Path { get; init; } = "";
    public string Kind { get; init; } = "";   // CD, DVD, PSP, Xbox, X360
    public string Platform { get; init; } = "";
    public long Size { get; init; }
    public string Output { get; init; } = "";
    public long OutputSize { get; set; } = -1; // -1: not converted
    public string? Activity { get; set; }
    /// <summary>Estimated size after converting (sampled, like the PC games), -1 until measured.</summary>
    public long Estimate { get; set; } = -1;
    /// <summary>0..100 while converting, -1 otherwise.</summary>
    public double Progress { get; set; } = -1;
    /// <summary>Only the converted file is left (its original was deleted).</summary>
    public bool Orphan { get; init; }

    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
    public bool Converted => OutputSize >= 0;
    public string SizeText => Library.Gb(Size);
    public string Format => Kind switch { "Xbox" => "XISO", "X360" => "GOD", _ => "CHD" };
    public long Saved => Converted ? Math.Max(0, Size - OutputSize) : 0;
    public long Gain => Converted || Estimate < 0 ? -1 : Math.Max(0, Size - Estimate);
    private double Pct(long v) => Size <= 0 ? 0 : 100.0 * v / Size;

    // Same space bar and wording as the PC games: on disk | saved | could still save.
    public string Status => Converted ? "Compressed" : Estimate >= 0 ? "Analyzed" : "Unknown";
    public bool HasProgress => Progress >= 0;
    public System.Windows.GridLength BarDisk => Star(Converted ? OutputSize : Gain >= 0 ? Estimate : Size);
    public System.Windows.GridLength BarSaved => Star(Saved);
    public System.Windows.GridLength BarPotential => Star(Math.Max(0, Gain));
    public double BarSavedMin => Saved > 0 ? 6 : 0;
    public double BarPotentialMin => Gain > 0 ? 6 : 0;
    private static System.Windows.GridLength Star(long v) => new(Math.Max(0, v), System.Windows.GridUnitType.Star);
    public string ResultLine1 => Activity ?? (Orphan ? $"{Format} only, the original was deleted" : Converted ? $"{Library.Gb(Saved)} saved ({Library.Pct(Pct(Saved))}) · {Format}"
        : Estimate >= 0 ? $"~{Library.Gb(Gain)} potential ({Library.ApproxPct(Pct(Gain))}) · {Format}" : "Measuring…");

    public event PropertyChangedEventHandler? PropertyChanged;
    public void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
}

public static class Roms
{
    /// <summary>The files a conversion reads: the image itself, plus the tracks a .cue / .gdi points to.</summary>
    public static IEnumerable<FileInfo> SourceFiles(Rom rom) => rom.Orphan ? [] :
        (rom.Kind == "CD" ? TrackFiles(rom.Path).Where(File.Exists).Append(rom.Path) : [rom.Path]).Select(f => new FileInfo(f));

    private static string Tool(string exe) => Path.Combine(AppContext.BaseDirectory, "tools", exe);
    private static readonly EnumerationOptions Deep = new() { RecurseSubdirectories = true, IgnoreInaccessible = true };

    // ---------------------------------------------------------------- finding

    public static List<Rom> Scan(string folder)
    {
        var list = new List<Rom>();
        foreach (var f in Directory.EnumerateFiles(folder, "*", Deep))
        {
            var ext = Path.GetExtension(f).ToLowerInvariant();
            if (f.EndsWith(".xiso.iso", StringComparison.OrdinalIgnoreCase) || f.Contains(".gsq-tmp")) continue; // our own output
            Rom? rom = ext switch
            {
                ".cue" or ".gdi" => Make(f, "CD", ext == ".gdi" ? "Dreamcast" : "PS1 / CD", TrackFiles(f).Sum(Length) + Length(f)),
                ".iso" => Identify(f),
                _ => null,
            };
            if (rom != null) list.Add(rom);
        }
        // Converted files whose original was deleted: listed so they can still be seen and deleted.
        var outputs = list.Select(r => r.Output).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(folder, "*", Deep))
        {
            bool xiso = f.EndsWith(".xiso.iso", StringComparison.OrdinalIgnoreCase);
            if ((xiso || f.EndsWith(".chd", StringComparison.OrdinalIgnoreCase)) && !outputs.Contains(f) && !f.Contains(".gsq-tmp"))
                list.Add(new Rom { Path = f, Kind = xiso ? "Xbox" : "CD", Platform = Path.GetFileName(Path.GetDirectoryName(f)) ?? "", Size = Length(f), Output = f, OutputSize = Length(f), Orphan = true });
        }
        return list;
    }

    /// <summary>
    /// Deletes a ROM's original files or its converted output: to the Recycle Bin on local drives,
    /// permanently on network drives (they have no Recycle Bin). Returns the bytes freed.
    /// </summary>
    public static long Delete(Rom rom, bool original)
    {
        long freed = 0;
        if (original)
            foreach (var f in SourceFiles(rom).Where(f => f.Exists))
            {
                freed += f.Length;
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(f.FullName, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
        else if (Directory.Exists(rom.Output))
        {
            freed = Directory.EnumerateFiles(rom.Output, "*", Deep).Sum(Length);
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(rom.Output, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        else if (File.Exists(rom.Output))
        {
            freed = Length(rom.Output);
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(rom.Output, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        return freed;
    }

    private static Rom Make(string path, string kind, string system, long size)
    {
        var output = kind switch
        {
            "Xbox" => Path.ChangeExtension(path, ".xiso.iso"),
            "X360" => Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + " (GOD)"),
            _ => Path.ChangeExtension(path, ".chd"),
        };
        long outSize = File.Exists(output) ? Length(output)
            : Directory.Exists(output) ? Directory.EnumerateFiles(output, "*", Deep).Sum(Length) : -1;
        return new Rom { Path = path, Kind = kind, Platform = system, Size = size, Output = output, OutputSize = outSize };
    }

    private static long Length(string f) => File.Exists(f) ? new FileInfo(f).Length : 0;

    /// <summary>The track files a .cue (FILE "x" BINARY) or .gdi (n lba type size file offset) points to.</summary>
    private static IEnumerable<string> TrackFiles(string sheet)
    {
        var dir = Path.GetDirectoryName(sheet)!;
        var rx = sheet.EndsWith(".gdi", StringComparison.OrdinalIgnoreCase)
            ? new Regex(@"^\s*\d+\s+\d+\s+\d+\s+\d+\s+(""[^""]+""|\S+)")
            : new Regex(@"^\s*FILE\s+""?([^""]+?)""?\s+\w+\s*$", RegexOptions.IgnoreCase);
        foreach (var line in File.ReadLines(sheet))
            if (rx.Match(line) is { Success: true } m) yield return Path.Combine(dir, m.Groups[1].Value.Trim('"'));
    }

    /// <summary>Tells PS2 / PSP (ISO 9660 root files) from Xbox / Xbox 360 (XDVDFS, found by its game partition offset).</summary>
    private static Rom? Identify(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var root = IsoRootNames(fs);
        if (root.Contains("UMD_DATA.BIN") || root.Contains("PSP_GAME")) return Make(path, "PSP", "PSP", fs.Length);
        if (root.Contains("SYSTEM.CNF")) return Make(path, "DVD", "PS2", fs.Length);
        // Redump layouts: XGD1 (Xbox), XGD2 / XGD3 (Xbox 360). Offset 0 is an already-trimmed XISO: nothing to gain.
        foreach (var (offset, kind) in new[] { (0x18300000L, "Xbox"), (0xFD90000L, "X360"), (0x2080000L, "X360") })
            if (IsXdvdfs(fs, offset)) return Make(path, kind, kind == "Xbox" ? "Xbox" : "Xbox 360", fs.Length);
        return null;
    }

    private static byte[] ReadAt(FileStream fs, long offset, int count)
    {
        var buf = new byte[count];
        if (offset + count > fs.Length) return [];
        fs.Position = offset;
        fs.ReadExactly(buf);
        return buf;
    }

    private static bool IsXdvdfs(FileStream fs, long partition) =>
        ReadAt(fs, partition + 0x10000, 20) is { Length: 20 } b && Encoding.ASCII.GetString(b) == "MICROSOFT*XBOX*MEDIA";

    private static HashSet<string> IsoRootNames(FileStream fs)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pvd = ReadAt(fs, 0x8000, 2048);
        if (pvd.Length == 0 || pvd[0] != 1 || Encoding.ASCII.GetString(pvd, 1, 5) != "CD001") return names;
        long lba = BitConverter.ToUInt32(pvd, 156 + 2);
        int len = (int)Math.Min(BitConverter.ToUInt32(pvd, 156 + 10), 64 * 1024);
        var dir = ReadAt(fs, lba * 2048, len);
        for (int i = 0; i + 33 < dir.Length;)
        {
            int recLen = dir[i];
            if (recLen == 0) { i = (i / 2048 + 1) * 2048; continue; } // records don't cross sectors
            int nameLen = dir[i + 32];
            if (i + 33 + nameLen <= dir.Length) names.Add(Encoding.ASCII.GetString(dir, i + 33, nameLen).Split(';')[0]);
            i += recLen;
        }
        return names;
    }

    // ---------------------------------------------------------------- converting

    /// <summary>Writes the output under a temporary name, verifies it, then renames it. Returns an error text, or null.</summary>
    public static async Task<string?> Convert(Rom rom, Action<double> progress, CancellationToken ct)
    {
        var tmp = Path.Combine(rom.Folder, ".gsq-tmp");
        Directory.CreateDirectory(tmp);
        try
        {
            switch (rom.Kind)
            {
                case "Xbox":
                {
                    // extract-xiso -r always renames the source to "<name>.old", even with -d and on failure: put it back.
                    int code;
                    try { code = await Run(Tool("extract-xiso.exe"), $"-r -d \"{tmp}\" \"{rom.Path}\"", null, ct); }
                    finally { if (!File.Exists(rom.Path) && File.Exists(rom.Path + ".old")) File.Move(rom.Path + ".old", rom.Path); }
                    if (code != 0) return "extract-xiso failed";
                    var made = Directory.EnumerateFiles(tmp, "*.iso").FirstOrDefault();
                    if (made == null || await Run(Tool("extract-xiso.exe"), $"-l \"{made}\"", null, ct) != 0) return "the new XISO does not read back";
                    File.Move(made, rom.Output);
                    break;
                }
                case "X360":
                {
                    var dest = Path.Combine(tmp, "god");
                    if (await Run(Tool("iso2god.exe"), $"--trim -j {Environment.ProcessorCount} \"{rom.Path}\" \"{dest}\"", null, ct) != 0) return "iso2god failed";
                    Directory.Move(dest, rom.Output);
                    break;
                }
                default:
                {
                    var part = Path.Combine(tmp, Path.GetFileName(rom.Output));
                    var mode = rom.Kind == "CD" ? "createcd" : "createdvd";
                    var hunks = rom.Kind == "PSP" ? " -hs 2048" : ""; // PPSSPP reads 2048-byte hunks fastest
                    if (await Run(Tool("chdman.exe"), $"{mode} -i \"{rom.Path}\" -o \"{part}\" -f{hunks}", progress, ct) != 0) return "chdman failed";
                    if (await Run(Tool("chdman.exe"), $"verify -i \"{part}\"", null, ct) != 0) return "the new CHD failed verification";
                    File.Move(part, rom.Output);
                    break;
                }
            }
            return null;
        }
        finally
        {
            try { Directory.Delete(tmp, true); }
            catch (IOException ex) { Debug.WriteLine(ex); } // a file still held open: left for the next run
        }
    }

    private static readonly Regex Percent = new(@"(\d+(?:\.\d+)?)%", RegexOptions.Compiled);

    /// <summary>Runs a tool hidden; chdman reports "Compressing, 12.3% complete..." lines separated by \r.</summary>
    private static async Task<int> Run(string exe, string args, Action<double>? progress, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        using var p = Process.Start(psi)!;
        await using var _ = ct.Register(() => { try { p.Kill(true); } catch (InvalidOperationException) { } });
        var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var buf = new char[256];
        var line = new StringBuilder();
        int n;
        while ((n = await p.StandardError.ReadAsync(buf, CancellationToken.None)) > 0)
            for (int i = 0; i < n; i++)
            {
                if (buf[i] is not ('\r' or '\n')) { line.Append(buf[i]); continue; }
                if (progress != null && line.ToString().StartsWith("Compressing") && Percent.Match(line.ToString()) is { Success: true } m)
                    progress(double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
                line.Clear();
            }
        await stdout;
        await p.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        return p.ExitCode;
    }
}
