using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace GameSqueeze;

public partial class MainWindow : Window
{
    private static readonly TimeSpan IdleThreshold = TimeSpan.FromMinutes(5);
    // An update counts as finished once its folder has been quiet this long.
    private static readonly TimeSpan UpdateQuietPeriod = TimeSpan.FromMinutes(5);
    // New data found at startup above this is treated as a patch applied while the app was closed.
    private const long OfflineUpdateThreshold = 100L * 1024 * 1024;
    private const double LowSpacePercent = 10;

    private const string AllDrives = "All drives", AllPlatforms = "All platforms";
    private static readonly string[] StatusFilters = ["All states", "Not compressed", "Compressed", "Analyzed, not compressed", "Not analyzed", "Excluded"];
    private static readonly string[] WhenDoneChoices = ["Do nothing", "Shut down", "Hibernate", "Sleep"];

    private enum Kind { Analyze, Compress, Decompress }

    private record Job(Game Game, Kind Kind, string? Algorithm)
    {
        public string Text => Kind switch
        {
            Kind.Analyze => $"Analysis ({Algorithm}) · {Game.Name}",
            Kind.Compress => $"Compression ({Algorithm}) · {Game.Name}",
            _ => $"Decompression · {Game.Name}",
        };
    }

    private record LibraryFolder(string Path, string Info, bool Removable);

    private record DriveCard(string Name, string Format, GridLength BarOther, GridLength BarGames, GridLength BarFree,
        string FreeText, string GamesText, string SavedText, string PotentialText, string Warning, List<LibraryFolder> Libraries)
    {
        public override string ToString() => Name; // what screen readers announce for the card
    }

    private readonly Store _store = Store.Load();
    private readonly ObservableCollection<Game> _games = [];
    private readonly ObservableCollection<Job> _queue = [];
    private readonly ObservableCollection<ActivityEntry> _activity;
    private readonly List<string> _problems = [];
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer _uiTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Forms.NotifyIcon _tray;
    private readonly ICollectionView _view, _activityView;
    private CancellationTokenSource _cts = new();
    private Job? _current;
    private DateTime _jobStart;
    private readonly List<(Job job, long before)> _batch = []; // jobs finished in the current queue run, for the summary notice
    private DateTime _homeDrivesAt;
    private string _page = "Home", _activityKind = "", _status = "Starting…";
    private bool _working, _exiting, _trayHintShown, _syncingAlgorithm;

    private Settings Settings => _store.Settings;

    public MainWindow()
    {
        if (!GameSqueeze.Theme.Names.Contains(_store.Settings.Theme)) _store.Settings.Theme = GameSqueeze.Theme.Plum;
        GameSqueeze.Theme.Apply(_store.Settings.Theme);
        InitializeComponent();

        foreach (var g in _store.Games) _games.Add(g);
        _activity = new ObservableCollection<ActivityEntry>(_store.Activity.OrderByDescending(a => a.Time));
        _view = CollectionViewSource.GetDefaultView(_games);
        _view.Filter = o => Matches((Game)o);
        GamesGrid.ItemsSource = _view;
        _activityView = new ListCollectionView(_activity) { Filter = o => _activityKind == "" || ((ActivityEntry)o).Kind == _activityKind };
        ActivityGrid.ItemsSource = _activityView;
        QueueList.ItemsSource = _queue;
        StatusFilter.ItemsSource = StatusFilters;
        StatusFilter.SelectedIndex = 0;
        WhenDone.ItemsSource = WhenDoneChoices;
        WhenDone.SelectedIndex = 0;
        RefreshFilterChoices();

        Algorithm.ItemsSource = TopAlgorithm.ItemsSource = Library.Algorithms;
        if (!Library.Algorithms.Contains(Settings.Algorithm)) Settings.Algorithm = "XPRESS8K";
        Algorithm.SelectedItem = TopAlgorithm.SelectedItem = Settings.Algorithm;
        AutoRecompress.IsChecked = Settings.AutoRecompress;
        IdleOnly.IsChecked = Settings.IdleOnly;
        MinimizeToTray.IsChecked = Settings.MinimizeToTray;
        StartWithWindows.IsChecked = AutoStart.IsEnabled();
        ThemeSelect.ItemsSource = GameSqueeze.Theme.Names;
        ThemeSelect.SelectedItem = Settings.Theme;
        StatePath.Text = Store.FilePath;

        using var iconStream = Application.GetResourceStream(new Uri("pack://application:,,,/icon/gamesqueeze.ico")).Stream;
        _tray = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(iconStream, Forms.SystemInformation.SmallIconSize),
            Text = "GameSqueeze",
            Visible = true,
            ContextMenuStrip = new Forms.ContextMenuStrip
            {
                Items = { { "Open", null, (_, _) => ShowFromTray() }, { "Exit", null, (_, _) => ExitApp() } },
            },
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();

        _updateTimer.Tick += (_, _) => QueueFinishedUpdates();
        _updateTimer.Start();
        _uiTimer.Tick += (_, _) => RefreshUi();
        _uiTimer.Start();
        Library.CpuPercent(); // prime the CPU counter
    }

    /// <summary>First scan. Called by App whether the window is shown or the app starts hidden in the tray.</summary>
    public async Task Initialize()
    {
        RefreshUi();
        await Reload(startup: true);
#if !DEBUG
        _appUpdateTimer.Tick += async (_, _) => await CheckForAppUpdate();
        _appUpdateTimer.Start();
        await CheckForAppUpdate();
#endif
    }

    // ---------------------------------------------------------------- app updates (GitHub releases)

    private const string ReleasesUrl = "https://api.github.com/repos/limburatorul/GameSqueeze/releases/latest";
    private static readonly System.Net.Http.HttpClient Http = new() { DefaultRequestHeaders = { { "User-Agent", "GameSqueeze" } } };
    private readonly DispatcherTimer _appUpdateTimer = new() { Interval = TimeSpan.FromHours(1) };
    private string? _pendingSetup;

    /// <summary>Downloads a newer release's installer and runs it silently once the queue is idle; it closes and relaunches the app.</summary>
    private async Task CheckForAppUpdate()
    {
        if (_pendingSetup == null)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(await Http.GetStringAsync(ReleasesUrl));
                var tag = doc.RootElement.GetProperty("tag_name").GetString()?.TrimStart('v');
                if (!Version.TryParse(tag, out var latest) || latest <= typeof(App).Assembly.GetName().Version) return;
                var asset = doc.RootElement.GetProperty("assets").EnumerateArray()
                    .FirstOrDefault(a => a.GetProperty("name").GetString()?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true);
                if (asset.ValueKind != System.Text.Json.JsonValueKind.Object) return;
                var file = Path.Combine(Path.GetTempPath(), Path.GetFileName(asset.GetProperty("name").GetString()!));
                await using (var src = await Http.GetStreamAsync(asset.GetProperty("browser_download_url").GetString()))
                await using (var dst = File.Create(file))
                    await src.CopyToAsync(dst);
                _pendingSetup = file;
                AddActivity("Scan", "", $"GameSqueeze {tag} downloaded; it installs when the queue is empty.");
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or IOException
                                           or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
            {
                Debug.WriteLine(ex); // offline or no release yet: try again next hour
                return;
            }
        }
        if (_working || _romCts != null) return; // never interrupt a compression or ROM conversion; the next hourly check installs it
        Process.Start(new ProcessStartInfo(_pendingSetup, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS") { UseShellExecute = true });
    }

    // ---------------------------------------------------------------- status & activity

    private void SetStatus(string text) => _status = text;

    private void AddActivity(string kind, string game, string details, string status = "Completed")
    {
        _activity.Insert(0, new ActivityEntry(DateTime.Now, kind, game, details, status));
        while (_activity.Count > Store.MaxActivity) _activity.RemoveAt(_activity.Count - 1);
    }

    /// <summary>Runs once a second: cheap for a few hundred games and keeps every view in sync without plumbing.</summary>
    private void RefreshUi()
    {
        // dock
        DockStatus.Text = _current != null ? $"{_current.Text} · {DateTime.Now - _jobStart:h\\:mm\\:ss}" : _status; // timer shows it is alive during a long file
        bool hasProgress = _current?.Game.HasProgress == true;
        DockProgress.Visibility = DockPercent.Visibility = hasProgress ? Visibility.Visible : Visibility.Collapsed;
        if (hasProgress)
        {
            DockProgress.Value = _current!.Game.Progress;
            DockPercent.Text = _current.Game.ProgressText;
        }
        DockDot.Fill = (Brush)FindResource(_current != null ? "Amber" : _queue.Count > 0 ? "Violet" : "BarBase");
        DockCpu.Text = $"CPU {Library.CpuPercent(),3:0}%";
        var (used, total) = Library.Memory();
        DockRam.Text = total == 0 ? "" : $"RAM {Library.Gb(used)} / {Library.Gb(total)}";
        int pending = _queue.Count + (_current != null ? 1 : 0);
        QueueToggleText.Text = $"Queue ({pending})";
        QueueEmpty.Visibility = _queue.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = _working;

        int updates = _games.Count(g => g.NeedsRecompress);
        TabUpdates.Content = updates > 0 ? $"Updates ({updates})" : "Updates";

        switch (_page)
        {
            case "Home": RefreshHome(); break;
            case "Library": UpdateDetail(); break;
            case "Updates": RefreshUpdates(); break;
            case "Activity": RefreshToday(); break;
        }
    }

    private static bool SameItems(ItemsControl c, IList<Game> items) =>
        c.ItemsSource is IList<Game> cur && cur.SequenceEqual(items);

    private void RefreshHome()
    {
        var measured = _games.Where(g => g.Size >= 0).ToList();
        long size = measured.Sum(g => g.Size);
        long saved = measured.Sum(g => Math.Max(0, g.Size - g.OnDisk));
        var candidates = _games.Where(g => g.Algorithm == null && !g.Excluded && g.Gain > 0).OrderByDescending(g => g.Gain).ToList();
        long potential = candidates.Sum(g => g.Gain);
        int compressed = _games.Count(g => g.Algorithm != null);

        HomeSaved.Text = Library.Gb(saved);
        HomeSavedNote.Text = $"{compressed} games compressed";
        HomePotential.Text = "~" + Library.Gb(potential);
        HomePotentialNote.Text = $"from {candidates.Count} analyzed games · {_games.Count(g => g.Estimate < 0 && g.Algorithm == null && !g.OnNetwork)} not analyzed";
        HomeLibrary.Text = Library.Gb(size);
        HomeLibraryNote.Text = $"{_games.Count} games on {_games.Select(g => g.Drive).Distinct().Count()} drives";

        var cols = HomeBar.ColumnDefinitions;
        cols[0].Width = new GridLength(saved, GridUnitType.Star);
        cols[1].Width = new GridLength(potential, GridUnitType.Star);
        cols[2].Width = new GridLength(Math.Max(0, size - saved - potential), GridUnitType.Star);

        var top = candidates.Take(12).ToList();
        if (!SameItems(HomeTop, top)) HomeTop.ItemsSource = top;
        HomeTopEmpty.Visibility = top.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (HomeDrives.ItemsSource == null || DateTime.Now - _homeDrivesAt > TimeSpan.FromSeconds(15))
        {
            HomeDrives.ItemsSource = BuildDriveCards().Where(d => !d.GamesText.StartsWith("0 ")).ToList();
            _homeDrivesAt = DateTime.Now;
        }

        var recent = _activity.Take(8).ToList();
        if (HomeRecent.ItemsSource is not IList<ActivityEntry> r || !r.SequenceEqual(recent)) HomeRecent.ItemsSource = recent;
    }

    private void RefreshUpdates()
    {
        var list = _games.Where(g => g.NeedsRecompress).OrderByDescending(g => g.NewData).ToList();
        if (!SameItems(UpdatesGrid, list)) UpdatesGrid.ItemsSource = list;
        UpdatesEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdatesEmptyNote.Text = $"{_games.Count(g => g.Algorithm != null)} compressed games, none with new data.";
        UpdatesTotal.Text = Library.Gb(list.Sum(g => g.NewData));
        UpdatesCount.Text = $"in {list.Count} games, ready to recompress";

        var g = UpdatesGrid.SelectedItem as Game ?? list.FirstOrDefault();
        UpdatesHistoryTitle.Text = g == null ? "History" : $"History · {g.Name}";
        var hist = g == null ? [] : _activity.Where(a => a.Game == g.Name).Take(20).ToList();
        if (UpdatesHistory.ItemsSource is not IList<ActivityEntry> h || !h.SequenceEqual(hist)) UpdatesHistory.ItemsSource = hist;
    }

    private void RefreshToday()
    {
        var today = _activity.Where(a => a.Time.Date == DateTime.Today).ToList();
        int Count(string kind) => today.Count(a => a.Kind == kind && a.Status == "Completed");
        TodayScan.Text = Count("Scan").ToString();
        TodayAnalyze.Text = Count("Analyze").ToString();
        TodayCompress.Text = Count("Compress").ToString();
        TodayDecompress.Text = Count("Decompress").ToString();
        TodayWarn.Text = today.Count(a => a.Status == "Warning").ToString();
        TodayError.Text = today.Count(a => a.Status == "Error").ToString();
    }

    // ---------------------------------------------------------------- library

    private async Task Reload(bool startup = false)
    {
        SetStatus("Looking for games…");
        var libs = Settings.LibraryFolders.ToList();
        var hidden = Settings.HiddenLibraries.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = await Task.Run(() => Library.FindGames().Where(g => !hidden.Contains(g.LibraryRoot))
            .Concat(libs.SelectMany(Library.FolderGames)).ToList());
        foreach (var g in _games.Where(g => !g.Busy && hidden.Contains(g.LibraryRoot)).ToList()) _games.Remove(g);
        var known = _games.ToDictionary(g => g.Path, StringComparer.OrdinalIgnoreCase);
        int added = 0;
        foreach (var f in found.DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (known.TryGetValue(f.Path, out var g)) { g.Name = f.Name; if (g.Source != "Manual") g.Source = f.Source; g.Notify(); }
            else { _games.Add(f); added++; }
        }
        var gone = _games.Where(g => !g.Busy && !Directory.Exists(g.Path)).ToList();
        foreach (var g in gone) _games.Remove(g);
        AddActivity("Scan", "", $"{_games.Count} games ({added} new, {gone.Count} gone).");
        WarnLowSpace();
        RefreshFilterChoices();
        Save();
        UpdateWatchers();
        _ = LoadIcons();
        if (_page == "Drives") DrivesList.ItemsSource = BuildDriveCards();

        // Cached games keep their numbers; only new ones are measured. On startup, compressed games are
        // re-measured too, to catch patches applied while the app was closed.
        var toMeasure = _games.Where(g => g.Size < 0 || (startup && g.Algorithm != null)).ToList();
        int i = 0;
        foreach (var g in toMeasure)
        {
            if (g.Busy) continue;
            SetStatus($"Measuring games ({++i}/{toMeasure.Count})…");
            await MeasureGame(g);
            Save(); // after each game, so closing mid-scan keeps what was measured
            if (startup && Settings.AutoRecompress && !g.Excluded && g.NewData > OfflineUpdateThreshold)
            {
                AddActivity("Scan", g.Name, $"+{Library.Gb(g.NewData)} new data since the last compression (update). Recompressing.", "Warning");
                Enqueue(new Job(g, Kind.Compress, g.Algorithm));
            }
        }
        UpdateWatchers();
        if (!_working) SetStatus($"{_games.Count} games. Ready.");
    }

    private void WarnLowSpace()
    {
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Network && d.IsReady && d.TotalSize > 0))
        {
            double free = 100.0 * d.TotalFreeSpace / d.TotalSize;
            var name = d.Name.TrimEnd('\\');
            bool warnedToday = _activity.Any(a => a.Kind == "Warning" && a.Game == name && a.Time.Date == DateTime.Today);
            if (free < LowSpacePercent && !warnedToday && _games.Any(g => g.Drive.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                AddActivity("Warning", name, $"Low free space: {free:0}% ({Library.Gb(d.TotalFreeSpace)}).", "Warning");
                Notice.Post($"Low space on {name}", $"Only {free:0}% free ({Library.Gb(d.TotalFreeSpace)}). Compressing the games on this drive gives space back.",
                    warning: true, "Show drives", () => { ShowFromTray(); ShowPage("Drives"); });
            }
        }
    }

    private async Task LoadIcons()
    {
        foreach (var g in _games.Where(g => g.Icon == null).ToList())
        {
            g.ExePath ??= await Task.Run(() => { try { return Library.FindExe(g.Path); } catch (IOException) { return ""; } });
            g.Icon = await Task.Run(() => Library.LoadIcon(g.ExePath));
            g.Notify();
        }
        Save();
    }

    private async Task MeasureGame(Game g)
    {
        try
        {
            (g.Size, g.OnDisk, g.Algorithm, g.FileCount) = await Task.Run(() => Library.Measure(g.Path));
            if (g.Algorithm == null) { g.CompressedOnDisk = -1; g.CompressedAt = null; }
            else if (g.CompressedOnDisk < 0) g.CompressedOnDisk = g.OnDisk; // compressed elsewhere: today is the baseline
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddActivity("Error", g.Name, $"Nu pot citi folderul: {ex.Message}", "Error");
        }
        g.Notify();
    }

    private void Save()
    {
        _store.Games = _games.ToList();
        _store.Activity = _activity.ToList();
        try { _store.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"Nu am putut salva starea: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- filters

    private bool Matches(Game g)
    {
        if (DriveFilter.SelectedItem is string d && d != AllDrives && !string.Equals(g.Drive, d, StringComparison.OrdinalIgnoreCase)) return false;
        if (PlatformFilter.SelectedItem is string p && p != AllPlatforms && g.Source != p) return false;
        if (Search.Text is { Length: > 0 } q && !g.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) return false;
        return StatusFilter.SelectedIndex switch
        {
            1 => g.Algorithm == null,
            2 => g.Algorithm != null,
            3 => g.Algorithm == null && g.Estimate >= 0,
            4 => g.Estimate < 0 && g.Algorithm == null,
            5 => g.Excluded,
            _ => true,
        };
    }

    private void RefreshFilterChoices()
    {
        string? drive = DriveFilter.SelectedItem as string, platform = PlatformFilter.SelectedItem as string;
        DriveFilter.ItemsSource = new[] { AllDrives }.Concat(_games.Select(g => g.Drive).Distinct(StringComparer.OrdinalIgnoreCase).Order()).ToList();
        PlatformFilter.ItemsSource = new[] { AllPlatforms }.Concat(_games.Select(g => g.Source).Distinct().Order()).ToList();
        DriveFilter.SelectedItem = drive ?? AllDrives;
        PlatformFilter.SelectedItem = platform ?? AllPlatforms;
        if (DriveFilter.SelectedItem == null) DriveFilter.SelectedIndex = 0;
        if (PlatformFilter.SelectedItem == null) PlatformFilter.SelectedIndex = 0;
    }

    private void Filter_Changed(object sender, EventArgs e)
    {
        if (IsLoaded) _view.Refresh();
    }

    // ---------------------------------------------------------------- library detail

    private Game? SelectedGame => GamesGrid.SelectedItem as Game;

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int n = GamesGrid.SelectedItems.Count;
        SelectionBar.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectionText.Text = n == 1 ? "1 game selected" : $"{n} games selected";
        UpdateDetail();
    }

    private void UpdateDetail()
    {
        var g = SelectedGame;
        Detail.Visibility = g == null ? Visibility.Collapsed : Visibility.Visible;
        DetailEmpty.Visibility = g == null ? Visibility.Visible : Visibility.Collapsed;
        if (g == null) return;
        if (Detail.DataContext != g) Detail.DataContext = g;

        bool compressed = g.Algorithm != null;
        long size = Math.Max(1, g.Size);
        // Compressed: "uncompressed" vs "now". Not compressed: "now" vs "after (estimate)".
        long top = compressed ? g.Size : g.OnDisk;
        long bottom = compressed ? g.OnDisk : g.Estimate;
        DetailNowLabel.Text = compressed ? "Uncompressed it would take" : "On disk now";
        DetailAfterLabel.Text = compressed ? $"Now, compressed ({g.Algorithm})" : $"After compression ({g.EstimateAlgorithm ?? Settings.Algorithm}, estimated)";
        SetBar(DetailNowFill, DetailNowRest, top, size);
        SetBar(DetailAfterFill, DetailAfterRest, bottom, size);
        DetailNowText.Text = top < 0 ? "…" : Library.Gb(top);
        DetailAfterText.Text = bottom < 0 ? "?" : Library.Gb(bottom);
        DetailAfterBar.Visibility = bottom < 0 ? Visibility.Hidden : Visibility.Visible;
        DetailGain.Text = g.OnNetwork ? "Not compressible"
            : compressed ? $"{Library.Gb(g.Size - g.OnDisk)} saved ({Library.Pct(g.SavedPercent)})"
            : g.Estimate >= 0 ? $"~{Library.Gb(g.Gain)} to gain ({Library.ApproxPct(g.PotentialPercent)})" : "Not analyzed";
        DetailGain.Foreground = (Brush)FindResource(compressed ? "Saved" : g.Gain >= 0 ? "Potential" : "Muted");
        if (g.OnNetwork)
        {
            DetailAfterLabel.Text = "Windows can't compress files on a network drive.";
            DetailAfterText.Text = "";
            DetailAfterBar.Visibility = Visibility.Hidden;
        }

        DetailToggle.Content = compressed ? "Decompress" : $"Compress ({Settings.Algorithm})";
        DetailToggle.IsEnabled = DetailAnalyze.IsEnabled = !g.Busy && !g.OnNetwork;
        DetailAnalyze.Content = g.Estimate >= 0 ? "Analyze again" : "Analyze";
        DetailExclude.Content = g.Excluded ? "Include again" : "Exclude from automation";
    }

    private static void SetBar(ColumnDefinition fill, ColumnDefinition rest, long value, long total)
    {
        value = Math.Clamp(value, 0, total);
        fill.Width = new GridLength(value, GridUnitType.Star);
        rest.Width = new GridLength(total - value, GridUnitType.Star);
    }

    // ---------------------------------------------------------------- queue

    private void Enqueue(Job job)
    {
        if (job.Game.OnNetwork)
        {
            SetStatus("Skipped games on network drives: Windows can't compress files over the network.");
            return;
        }
        if (_queue.Any(j => j.Game == job.Game && j.Kind == job.Kind) || (_current?.Game == job.Game && _current.Kind == job.Kind)) return;
        _queue.Add(job);
        job.Game.Activity = "Queued";
        job.Game.Notify();
        _ = ProcessQueue();
    }

    private bool MayCompressNow() => !Settings.IdleOnly || Library.IdleTime() >= IdleThreshold;

    private async Task ProcessQueue()
    {
        if (_working) return;
        _working = true;
        bool canceled = false;
        try
        {
            while (_queue.Count > 0)
            {
                // Analysis only reads, so it never waits for idle; compress/decompress do when the setting is on.
                var job = _queue.FirstOrDefault(j => j.Kind == Kind.Analyze) ?? (MayCompressNow() ? _queue[0] : null);
                if (job == null)
                {
                    SetStatus($"{_queue.Count} queued. Waiting until the PC has been idle for {IdleThreshold.TotalMinutes:0} minutes…");
                    await Task.Delay(TimeSpan.FromSeconds(15), _cts.Token);
                    continue;
                }
                _queue.Remove(job);
                _current = job;
                await RunJob(job);
                _current = null;
            }
            SetStatus("Queue finished." + (_problems.Count == 0 ? "" :
                $" Locked files (was the game running?) in: {string.Join(", ", _problems)}."));
            NotifyQueueFinished();
        }
        catch (OperationCanceledException)
        {
            canceled = true;
            _batch.Clear(); // stopped by the user: no "finished" notice
            foreach (var j in _queue) { j.Game.Activity = null; j.Game.Notify(); }
            _queue.Clear();
            SetStatus("Stopped. Files already processed stay that way, the rest are untouched.");
        }
        finally
        {
            _current = null;
            _problems.Clear();
            _working = false;
            _cts.Dispose();
            _cts = new CancellationTokenSource();
            Save();
        }
        if (!canceled) RunWhenDone();
    }

    private void RunWhenDone()
    {
        int choice = WhenDone.SelectedIndex;
        WhenDone.SelectedIndex = 0; // one-shot: never surprise the user on a later queue
        switch (choice)
        {
            case 1:
                Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 120 /c \"GameSqueeze finished its queue. The PC shuts down in 2 minutes.\"") { CreateNoWindow = true });
                AbortShutdown.Visibility = Visibility.Visible;
                QueueDrawer.Visibility = Visibility.Visible;
                Notice.Post("The PC shuts down in 2 minutes", "GameSqueeze finished its queue, as you asked.", warning: true,
                    "Cancel shutdown", () => AbortShutdown_Click(this, new RoutedEventArgs()));
                AddActivity("Warning", "", "Queue finished: the PC shuts down in 2 minutes.", "Warning");
                break;
            case 2:
                AddActivity("Warning", "", "Queue finished: hibernating.", "Warning");
                Save();
                Forms.Application.SetSuspendState(Forms.PowerState.Hibernate, false, false);
                break;
            case 3:
                AddActivity("Warning", "", "Queue finished: going to sleep.", "Warning");
                Save();
                Forms.Application.SetSuspendState(Forms.PowerState.Suspend, false, false);
                break;
        }
    }

    private async Task RunJob(Job job)
    {
        var g = job.Game;
        g.Busy = true;
        var started = _jobStart = DateTime.Now;
        long beforeOnDisk = g.OnDisk;
        try
        {
            if (job.Kind == Kind.Analyze)
            {
                var alg = job.Algorithm!;
                g.Activity = "Measuring…"; g.Notify();
                await MeasureGame(g);
                long size = Math.Max(1, g.Size);
                var progress = new Progress<long>(b =>
                {
                    g.Progress = Math.Min(100, 100.0 * b / size);
                    g.Activity = $"Analyzing {g.Progress:0}%";
                    g.Notify();
                });
                g.Estimate = await Task.Run(() => Library.Estimate(g.Path, alg, progress, _cts.Token));
                g.EstimateAlgorithm = alg;
                g.AnalyzedAt = DateTime.Now;
                AddActivity("Analyze", g.Name, $"{alg}: ~{Library.Gb(g.Gain)} to gain ({g.PotentialPercent:0}%) of {g.SizeText}.");
            }
            else
            {
                bool compress = job.Kind == Kind.Compress;
                var verb = compress ? "Compressing" : "Decompressing";
                long before = g.OnDisk;
                g.Progress = 0;
                g.Activity = $"{verb} 0%";
                g.Notify();
                // Share of bytes done; a big file shows no movement until it's finished, the dock's timer shows it's alive.
                var progress = new Progress<double>(f =>
                {
                    g.Progress = Math.Min(99.9, 100 * f);
                    g.Activity = $"{verb} {g.Progress:0}%";
                    g.Notify();
                });
                int exit = await Library.RunCompact(g.Path, compress ? job.Algorithm : null, ((IProgress<double>)progress).Report, _cts.Token);
                await MeasureGame(g);
                if (compress) { g.CompressedOnDisk = g.OnDisk; g.CompressedAt = DateTime.Now; }
                if (exit != 0) _problems.Add(g.Name);
                AddActivity(compress ? "Compress" : "Decompress", g.Name,
                    $"{(compress ? job.Algorithm + ", " : "")}on disk {Library.Gb(before)} → {g.OnDiskText} in {(DateTime.Now - started).TotalSeconds:0}s" +
                    (exit != 0 ? $". Some files were locked (compact.exe code {exit})." : "."),
                    exit != 0 ? "Warning" : "Completed");
            }
        }
        catch (OperationCanceledException)
        {
            AddActivity(job.Kind.ToString(), g.Name, "Stopped by the user.", "Canceled");
            throw;
        }
        finally
        {
            // Also runs on cancel, so the table shows what is really on disk.
            if (job.Kind != Kind.Analyze) await MeasureGame(g);
            g.Busy = false;
            g.Activity = null;
            g.Progress = -1;
            g.ChangedAt = null;
            g.IgnoreChangesUntil = DateTime.UtcNow.AddMinutes(1);
            g.Notify();
            Save();
            UpdateWatchers();
        }

        _batch.Add((job, before: beforeOnDisk));
    }

    /// <summary>One notice per queue run, not per game, so "Compress all" doesn't bury the screen. Only when the window isn't in front.</summary>
    private void NotifyQueueFinished()
    {
        var done = _batch.ToList();
        _batch.Clear();
        if (done.Count == 0 || IsActive) return;

        void OpenGame(Game g)
        {
            ShowFromTray();
            ShowPage("Library");
            GamesGrid.SelectedItem = g;
            GamesGrid.ScrollIntoView(g);
        }

        bool problems = _problems.Count > 0;
        string locked = problems ? $" Some files were locked in {string.Join(", ", _problems)} (was it running?)." : "";
        if (done.Count == 1)
        {
            var (job, before) = done[0];
            var g = job.Game;
            var (title, body) = job.Kind switch
            {
                Kind.Analyze => ($"{g.Name} analyzed", $"~{Library.Gb(g.Gain)} could be saved ({Library.ApproxPct(g.PotentialPercent)}) with {g.EstimateAlgorithm}."),
                Kind.Compress => ($"{g.Name} compressed", $"Saved {Library.Gb(g.Size - g.OnDisk)} ({Library.Pct(g.SavedPercent)}). Now {g.OnDiskText} on disk."),
                _ => ($"{g.Name} decompressed", $"Back to {g.OnDiskText} on disk."),
            };
            Notice.Post(title, body + locked, problems, "Open", () => OpenGame(g));
            return;
        }

        int compressed = done.Count(d => d.job.Kind == Kind.Compress), decompressed = done.Count(d => d.job.Kind == Kind.Decompress);
        int analyzed = done.Count(d => d.job.Kind == Kind.Analyze);
        long freed = done.Where(d => d.job.Kind == Kind.Compress && d.before >= 0).Sum(d => Math.Max(0, d.before - d.job.Game.OnDisk));
        long potential = done.Where(d => d.job.Kind == Kind.Analyze).Sum(d => Math.Max(0, d.job.Game.Gain));
        var parts = new List<string>();
        if (compressed > 0) parts.Add($"{compressed} compressed, {Library.Gb(freed)} freed");
        if (decompressed > 0) parts.Add($"{decompressed} decompressed");
        if (analyzed > 0) parts.Add($"{analyzed} analyzed, ~{Library.Gb(potential)} could be saved");
        Notice.Post("Queue finished", string.Join(" · ", parts) + "." + locked, problems, "Open", () => { ShowFromTray(); ShowPage(analyzed > 0 && compressed == 0 ? "Home" : "Library"); });
    }

    // ---------------------------------------------------------------- update watching

    private void UpdateWatchers()
    {
        var wanted = Settings.AutoRecompress
            ? _games.Where(g => g.Algorithm != null && !g.Excluded).ToDictionary(g => g.Path, StringComparer.OrdinalIgnoreCase)
            : [];

        foreach (var path in _watchers.Keys.Where(p => !wanted.ContainsKey(p)).ToList())
        {
            _watchers[path].Dispose();
            _watchers.Remove(path);
        }

        foreach (var (path, g) in wanted)
        {
            if (_watchers.ContainsKey(path)) continue;
            try
            {
                var w = new FileSystemWatcher(path)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                };
                void Touched() { if (!g.Busy && DateTime.UtcNow > g.IgnoreChangesUntil) g.ChangedAt = DateTime.UtcNow; }
                w.Changed += (_, _) => Touched();
                w.Created += (_, _) => Touched();
                w.Renamed += (_, _) => Touched();
                w.Error += (_, _) => Touched(); // buffer overflow = lots of changes = an update
                w.EnableRaisingEvents = true;
                _watchers[path] = w;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException)
            {
                // Folder vanished or can't be watched; the startup re-measure still catches its updates.
            }
        }
    }

    private async void QueueFinishedUpdates()
    {
        foreach (var g in _games.Where(g => g.ChangedAt is { } t && DateTime.UtcNow - t > UpdateQuietPeriod && !g.Busy).ToList())
        {
            g.ChangedAt = null;
            await MeasureGame(g);
            if (Settings.AutoRecompress && !g.Excluded && g.Algorithm != null && g.NewData > 0)
            {
                AddActivity("Scan", g.Name, $"Update finished: +{Library.Gb(g.NewData)} new data. Recompressing ({g.Algorithm}).");
                Enqueue(new Job(g, Kind.Compress, g.Algorithm));
            }
        }
    }

    // ---------------------------------------------------------------- actions: library

    private List<Game> Selected()
    {
        var games = GamesGrid.SelectedItems.Cast<Game>().ToList();
        if (games.Count == 0) SetStatus("Select one or more games in the list.");
        return games;
    }

    private void ToggleCompression(Game g) =>
        Enqueue(g.Algorithm != null ? new Job(g, Kind.Decompress, null) : new Job(g, Kind.Compress, Settings.Algorithm));

    private void SetExcluded(Game g, bool exclude)
    {
        g.Excluded = exclude;
        if (exclude) foreach (var j in _queue.Where(j => j.Game == g && j.Kind != Kind.Analyze).ToList()) _queue.Remove(j);
        if (!g.Busy && !_queue.Any(j => j.Game == g)) g.Activity = null;
        g.Notify();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await Reload();

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose a folder (a game, a ROM collection, ...)" };
        if (dlg.ShowDialog(this) != true) return;
        var path = Path.GetFullPath(dlg.FolderName).TrimEnd('\\');
        if (_games.Any(g => string.Equals(g.Path, path, StringComparison.OrdinalIgnoreCase))) return;
        var game = new Game { Name = Path.GetFileName(path), Source = "Manual", Path = path };
        _games.Add(game);
        AddActivity("Scan", game.Name, $"Added manually: {path}");
        RefreshFilterChoices();
        GamesGrid.SelectedItem = game;
        GamesGrid.ScrollIntoView(game);
        await MeasureGame(game);
        Save();
        _ = LoadIcons();
    }

    private void Analyze_Click(object sender, RoutedEventArgs e)
    {
        foreach (var g in Selected()) Enqueue(new Job(g, Kind.Analyze, Settings.Algorithm));
    }

    private void AnalyzeAll_Click(object sender, RoutedEventArgs e)
    {
        var games = _games.Where(g => !g.Excluded && !g.OnNetwork && g.Algorithm == null && g.Estimate < 0).ToList();
        if (games.Count == 0) SetStatus("All uncompressed games are already analyzed.");
        foreach (var g in games) Enqueue(new Job(g, Kind.Analyze, Settings.Algorithm));
    }

    private void Compress_Click(object sender, RoutedEventArgs e)
    {
        foreach (var g in Selected().Where(g => g.Algorithm == null)) Enqueue(new Job(g, Kind.Compress, Settings.Algorithm));
    }

    private void Decompress_Click(object sender, RoutedEventArgs e)
    {
        foreach (var g in Selected().Where(g => g.Algorithm != null)) Enqueue(new Job(g, Kind.Decompress, null));
    }

    private void CompressAll_Click(object sender, RoutedEventArgs e)
    {
        var games = _games.Where(g => !g.Excluded && !g.OnNetwork && g.Algorithm == null)
            .OrderByDescending(g => g.Gain).ThenByDescending(g => g.Size).ToList();
        if (games.Count == 0) SetStatus("There are no uncompressed, non-excluded games.");
        foreach (var g in games) Enqueue(new Job(g, Kind.Compress, Settings.Algorithm));
    }

    private void CompressTop_Click(object sender, RoutedEventArgs e)
    {
        foreach (var g in _games.Where(g => g.Algorithm == null && !g.Excluded && g.Gain > 0).OrderByDescending(g => g.Gain).Take(10))
            Enqueue(new Job(g, Kind.Compress, Settings.Algorithm));
    }

    private void Exclude_Click(object sender, RoutedEventArgs e)
    {
        var games = Selected();
        bool exclude = games.Any(g => !g.Excluded);
        foreach (var g in games) SetExcluded(g, exclude);
        Save();
        UpdateWatchers();
    }

    private void RowToggle_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is Game g) ToggleCompression(g);
    }

    private void RowExclude_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not Game g) return;
        SetExcluded(g, !g.Excluded);
        Save();
        UpdateWatchers();
    }

    private void DetailToggle_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is { } g) ToggleCompression(g);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is { } g) OpenInExplorer(g.Path);
    }

    private static void OpenInExplorer(string path)
    {
        if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private void HomeTop_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (HomeTop.SelectedItem is not Game g) return;
        ShowPage("Library");
        GamesGrid.SelectedItem = g;
        GamesGrid.ScrollIntoView(g);
    }

    // ---------------------------------------------------------------- actions: updates

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        var compressed = _games.Where(g => g.Algorithm != null && !g.Busy).ToList();
        int i = 0;
        foreach (var g in compressed)
        {
            SetStatus($"Checking for updates ({++i}/{compressed.Count})…");
            await MeasureGame(g);
        }
        int found = compressed.Count(g => g.NeedsRecompress);
        AddActivity("Scan", "", $"Update check: {compressed.Count} compressed games, {found} with new data.");
        SetStatus($"Update check done: {found} games with new data.");
        Save();
    }

    private void RecompressAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var g in _games.Where(g => g.NeedsRecompress && !g.Busy)) Enqueue(new Job(g, Kind.Compress, g.Algorithm));
    }

    private void RowRecompress_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is Game g) Enqueue(new Job(g, Kind.Compress, g.Algorithm));
    }

    private void UpdatesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshUpdates();

    // ---------------------------------------------------------------- actions: drives

    private List<DriveCard> BuildDriveCards()
    {
        var custom = Settings.LibraryFolders;
        return DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Network && d.IsReady).Select(d =>
        {
            var name = d.Name.TrimEnd('\\');
            var games = _games.Where(g => g.Drive.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            long onDisk = games.Where(g => g.OnDisk > 0).Sum(g => g.OnDisk);
            long used = d.TotalSize - d.TotalFreeSpace;
            double freePct = d.TotalSize == 0 ? 0 : 100.0 * d.TotalFreeSpace / d.TotalSize;

            var libs = games.GroupBy(g => g.LibraryRoot, StringComparer.OrdinalIgnoreCase)
                .Select(grp => new LibraryFolder(grp.Key,
                    $"{string.Join(", ", grp.Select(g => g.Source).Distinct())} · {grp.Count()} games · {grp.Count(g => g.Algorithm != null)} compressed · {Library.Gb(grp.Where(g => g.Size > 0).Sum(g => g.Size))}",
                    true))
                .Concat(custom.Where(c => c.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                                          && !games.Any(g => g.LibraryRoot.Equals(c, StringComparison.OrdinalIgnoreCase)))
                    .Select(c => new LibraryFolder(c, "Library folder · empty", true)))
                .OrderBy(l => l.Path).ToList();

            return new DriveCard(
                $"{name}  {d.VolumeLabel}".Trim(), d.DriveFormat,
                new GridLength(Math.Max(0, used - onDisk), GridUnitType.Star),
                new GridLength(onDisk, GridUnitType.Star),
                new GridLength(d.TotalFreeSpace, GridUnitType.Star),
                $"{Library.Gb(d.TotalFreeSpace)} free of {Library.Gb(d.TotalSize)} ({freePct:0}%)",
                $"{games.Count} games · {games.Count(g => g.Algorithm != null)} compressed",
                $"saved {Library.Gb(games.Where(g => g.Size >= 0).Sum(g => Math.Max(0, g.Size - g.OnDisk)))}",
                $"potential ~{Library.Gb(games.Where(g => g.Algorithm == null && g.Gain > 0).Sum(g => g.Gain))}",
                freePct < LowSpacePercent ? "Under 10% free: the games here are worth compressing." : "",
                libs);
        }).ToList();
    }

    private void RefreshDrives()
    {
        var cards = BuildDriveCards();
        DrivesList.ItemsSource = cards;
        var drives = DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Network && d.IsReady).ToList();
        DrivesSummary.Text = $"{drives.Count} drives · {Library.Gb(drives.Sum(d => d.TotalFreeSpace))} free of {Library.Gb(drives.Sum(d => d.TotalSize))}. " +
                             "Bar: grey = other data, violet = games, slate = free.";
    }

    private async void AddLibrary_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose a folder where every subfolder is a game" };
        if (dlg.ShowDialog(this) != true) return;
        var path = Path.GetFullPath(dlg.FolderName).TrimEnd('\\');
        // Adding a hidden launcher library back un-hides it; the launcher scan finds its games again.
        if (Settings.HiddenLibraries.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase)) == 0
            && !Settings.LibraryFolders.Contains(path, StringComparer.OrdinalIgnoreCase)) Settings.LibraryFolders.Add(path);
        AddActivity("Scan", "", $"Library folder added: {path}");
        await Reload();
        RefreshDrives();
    }

    private void RemoveLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not LibraryFolder lib) return;
        var inLib = _games.Where(g => !g.Busy && g.LibraryRoot.Equals(lib.Path, StringComparison.OrdinalIgnoreCase)).ToList();
        // Launcher libraries come back on every scan, so they are remembered as hidden instead.
        if (inLib.Any(g => g.Source is not ("Folder" or "Manual")) && !Settings.HiddenLibraries.Contains(lib.Path, StringComparer.OrdinalIgnoreCase))
            Settings.HiddenLibraries.Add(lib.Path);
        Settings.LibraryFolders.RemoveAll(p => p.Equals(lib.Path, StringComparison.OrdinalIgnoreCase));
        foreach (var g in inLib) _games.Remove(g);
        AddActivity("Scan", "", $"Removed from the list: {lib.Path} (files stay on disk).");
        RefreshFilterChoices();
        Save();
        RefreshDrives();
    }

    private void OpenLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is LibraryFolder lib) OpenInExplorer(lib.Path);
    }

    // ---------------------------------------------------------------- actions: activity

    private void ActivityFilter_Checked(object sender, RoutedEventArgs e)
    {
        _activityKind = (string)((FrameworkElement)sender).Tag;
        _activityView?.Refresh();
    }

    private void ExportActivity_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { FileName = $"gamesqueeze-activity-{DateTime.Now:yyyyMMdd}.csv", Filter = "CSV|*.csv" };
        if (dlg.ShowDialog(this) != true) return;
        static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
        var sb = new StringBuilder("Time,Type,Game,Details,Result\n");
        foreach (var a in _activity) sb.AppendLine(string.Join(",", Q(a.Time.ToString("s")), Q(a.KindText), Q(a.Game), Q(a.Details), Q(a.StatusText)));
        File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true)); // BOM so Excel reads diacritics
    }

    private void ClearActivity_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, $"Delete all {_activity.Count} history entries? This cannot be undone.", "GameSqueeze",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        _activity.Clear();
        Save();
    }

    // ---------------------------------------------------------------- actions: queue & settings

    private void QueueToggle_Click(object sender, RoutedEventArgs e) =>
        QueueDrawer.Visibility = QueueDrawer.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private void RemoveJob_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not Job j) return;
        _queue.Remove(j);
        if (!j.Game.Busy && !_queue.Any(q => q.Game == j.Game)) { j.Game.Activity = null; j.Game.Notify(); }
    }

    private void ClearQueue_Click(object sender, RoutedEventArgs e)
    {
        foreach (var j in _queue.ToList()) { _queue.Remove(j); if (!j.Game.Busy) { j.Game.Activity = null; j.Game.Notify(); } }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts.Cancel();

    private void AbortShutdown_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("shutdown.exe", "/a") { CreateNoWindow = true });
        AbortShutdown.Visibility = Visibility.Collapsed;
        AddActivity("Warning", "", "Shutdown canceled.", "Canceled");
    }

    private void SetAlgorithm(string alg)
    {
        if (_syncingAlgorithm || !IsLoaded) return;
        _syncingAlgorithm = true;
        Settings.Algorithm = alg;
        Algorithm.SelectedItem = TopAlgorithm.SelectedItem = alg;
        _syncingAlgorithm = false;
        Save();
    }

    private void Algorithm_Changed(object sender, SelectionChangedEventArgs e) => SetAlgorithm((string)Algorithm.SelectedItem);

    private void TopAlgorithm_Changed(object sender, SelectionChangedEventArgs e) => SetAlgorithm((string)TopAlgorithm.SelectedItem);

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        Settings.AutoRecompress = AutoRecompress.IsChecked == true;
        Settings.IdleOnly = IdleOnly.IsChecked == true;
        Settings.MinimizeToTray = MinimizeToTray.IsChecked == true;
        Save();
        UpdateWatchers();
    }

    private void StartWithWindows_Click(object sender, RoutedEventArgs e)
    {
        bool want = StartWithWindows.IsChecked == true;
        try
        {
            AutoStart.Set(want);
            AddActivity("Scan", "", want ? "Start with Windows turned on." : "Start with Windows turned off.");
        }
        catch (InvalidOperationException ex)
        {
            AddActivity("Error", "", $"Could not change start with Windows: {ex.Message}", "Error");
        }
        StartWithWindows.IsChecked = AutoStart.IsEnabled(); // show what Windows actually has
    }

    private void Theme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || ThemeSelect.SelectedItem is not string name || name == Settings.Theme) return;
        Settings.Theme = name;
        GameSqueeze.Theme.Apply(name);
        RefreshUi(); // colours picked in code (detail panel, dock dot) follow on the next tick anyway
        Save();
    }

    private void OpenStateFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.GetDirectoryName(Store.FilePath)!;
        Directory.CreateDirectory(dir);
        OpenInExplorer(dir);
    }

    // ---------------------------------------------------------------- ROMs

    private CancellationTokenSource? _romCts;

    private async Task ScanRoms()
    {
        RomFolders.ItemsSource = Settings.RomFolders.ToList();
        RomTotalNote.Text = "Scanning…";
        var folders = Settings.RomFolders.Where(Directory.Exists).ToList();
        var roms = await Task.Run(() => folders.SelectMany(Roms.Scan).DistinctBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r.Platform).ThenBy(r => r.Name).ToList());
        RomsGrid.ItemsSource = roms;
        RomsEmpty.Visibility = roms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateRomSummary();

        // Potential gain, sampled like the PC games (LZX-sized chunks stand in for CHD's LZMA/zlib hunks).
        foreach (var r in roms.Where(r => !r.Converted))
        {
            if (RomsGrid.ItemsSource != roms) return; // rescanned meanwhile
            try { r.Estimate = await Task.Run(() => Library.Estimate(Roms.SourceFiles(r), "LZX", new Progress<long>(), CancellationToken.None)); }
            catch (IOException ex) { Debug.WriteLine(ex); continue; }
            r.Notify();
            UpdateRomSummary();
        }
    }

    private void UpdateRomSummary()
    {
        if (RomsGrid.ItemsSource is not List<Rom> roms) return;
        // Converted ROMs count once: as their original size (what the library would take unconverted).
        long size = roms.Where(r => !r.Orphan).Sum(r => r.Size), saved = roms.Sum(r => r.Saved), potential = roms.Sum(r => Math.Max(0, r.Gain));
        long onDisk = roms.Sum(r => (r.Orphan ? 0 : r.Size) + (r.Converted ? r.OutputSize : 0));
        double Pct(long v) => size == 0 ? 0 : 100.0 * v / size;
        RomSaved.Text = Library.Gb(saved);
        RomSavedNote.Text = $"{roms.Count(r => r.Converted && !r.Orphan)} ROMs converted · {Library.Pct(Pct(saved))}" +
                            (roms.Count(r => r.Orphan) is > 0 and var orphans ? $" · {orphans} already converted before (saving unknown)" : "");
        RomPotential.Text = "~" + Library.Gb(potential);
        RomPotentialNote.Text = $"from {roms.Count(r => r.Gain >= 0)} analyzed ROMs · {Library.ApproxPct(Pct(potential))}" +
                                (roms.Count(r => !r.Converted && r.Estimate < 0) is > 0 and var n ? $" · {n} measuring" : "");
        RomTotal.Text = Library.Gb(onDisk);
        RomTotalNote.Text = $"{roms.Count} ROMs in {Settings.RomFolders.Count} folders" +
                            (roms.Any(r => r.Converted && !r.Orphan) ? " · originals and converted copies both count" : "");
        var cols = RomBar.ColumnDefinitions;
        cols[0].Width = new GridLength(saved, GridUnitType.Star);
        cols[1].Width = new GridLength(potential, GridUnitType.Star);
        cols[2].Width = new GridLength(Math.Max(0, size - saved - potential), GridUnitType.Star);
    }

    private async void DeleteAllOriginals_Click(object sender, RoutedEventArgs e) =>
        await DeleteRoms(AllRoms().Where(r => r.Converted && !r.Orphan).ToList(), original: true);

    private async void DeleteAllConverted_Click(object sender, RoutedEventArgs e) =>
        await DeleteRoms(AllRoms().Where(r => r.Converted).ToList(), original: false);

    private List<Rom> AllRoms() => RomsGrid.ItemsSource as List<Rom> ?? [];

    private async void ScanRoms_Click(object sender, RoutedEventArgs e) => await ScanRoms();

    private async void AddRomFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose a folder with ROMs (subfolders are searched too)" };
        if (dlg.ShowDialog(this) != true) return;
        var path = Path.GetFullPath(dlg.FolderName).TrimEnd('\\');
        if (!Settings.RomFolders.Contains(path, StringComparer.OrdinalIgnoreCase)) Settings.RomFolders.Add(path);
        Save();
        await ScanRoms();
    }

    private async void RemoveRomFolder_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not string path) return;
        Settings.RomFolders.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
        Save();
        await ScanRoms();
    }

    private async void RowConvertRom_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is Rom r) await ConvertRoms([r]);
    }

    private async void ConvertAllRoms_Click(object sender, RoutedEventArgs e)
    {
        if (RomsGrid.ItemsSource is not List<Rom> roms) return;
        var selected = RomsGrid.SelectedItems.Cast<Rom>().ToList();
        await ConvertRoms((selected.Count > 1 ? selected : roms).Where(r => !r.Converted).ToList());
    }

    private void StopRoms_Click(object sender, RoutedEventArgs e) => _romCts?.Cancel();

    private async void DeleteRomOriginal_Click(object sender, RoutedEventArgs e) => await DeleteRoms(ClickedRoms(sender), original: true);
    private async void DeleteRomConverted_Click(object sender, RoutedEventArgs e) => await DeleteRoms(ClickedRoms(sender), original: false);

    /// <summary>The clicked ROM, or every selected ROM when the clicked row is part of a selection.</summary>
    private List<Rom> ClickedRoms(object sender)
    {
        if (((FrameworkElement)sender).DataContext is not Rom clicked) return [];
        var selected = RomsGrid.SelectedItems.Cast<Rom>().ToList();
        return selected.Contains(clicked) ? selected : [clicked];
    }

    private async Task DeleteRoms(List<Rom> candidates, bool original)
    {
        var roms = candidates.Where(r => !r.HasProgress && !_romBacklog.Contains(r) && (original ? !r.Orphan : r.Converted)).ToList();
        if (roms.Count == 0)
        {
            MessageBox.Show(this, original ? "No ROM has a converted copy yet, so there are no originals to delete safely." : "There are no converted ROMs.", "GameSqueeze");
            return;
        }

        long bytes = original ? roms.Sum(r => r.Size) : roms.Sum(r => r.OutputSize);
        var what = original ? "original (uncompressed)" : "converted (compressed)";
        var unconverted = original ? roms.Count(r => !r.Converted) : 0;
        var network = roms.Any(r => new DriveInfo(Path.GetPathRoot(r.Path)!).DriveType == DriveType.Network || r.Path.StartsWith(@"\\"));
        var msg = $"Delete the {what} files of {(roms.Count == 1 ? roms[0].Name : $"{roms.Count} ROMs")} ({Library.Gb(bytes)})?\n\n" +
                  (unconverted > 0 ? $"{unconverted} of them have no converted copy: the game will be gone.\n\n" : "") +
                  (network ? "Files on a network drive are deleted permanently (no Recycle Bin)." : "They go to the Recycle Bin.");
        if (MessageBox.Show(this, msg, "GameSqueeze", MessageBoxButton.YesNo, unconverted > 0 || network ? MessageBoxImage.Warning : MessageBoxImage.Question,
                            MessageBoxResult.No) != MessageBoxResult.Yes) return;

        long freed = 0;
        foreach (var r in roms)
        {
            try { freed += await Task.Run(() => Roms.Delete(r, original)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                AddActivity("Error", r.Name, $"Could not delete the {what} files: {ex.Message}", "Error");
            }
        }
        AddActivity("Scan", "", $"Deleted the {what} files of {roms.Count} ROM(s), {Library.Gb(freed)} freed.");
        await ScanRoms();
    }

    /// <summary>One ROM at a time: chdman already uses every core, and parallel runs on a NAS only fight for the disk.</summary>
    private async Task ConvertRoms(List<Rom> roms)
    {
        if (_romCts != null) { foreach (var r in roms) _romBacklog.Add(r); SetRomActivity(roms, "Queued"); return; }
        _romCts = new CancellationTokenSource();
        RomStop.IsEnabled = true;
        _romBacklog.AddRange(roms);
        SetRomActivity(roms, "Queued");
        int ok = 0, failed = 0;
        try
        {
            while (_romBacklog.Count > 0)
            {
                var r = _romBacklog[0];
                _romBacklog.RemoveAt(0);
                if (r.Converted) { SetRomActivity([r], null); continue; }
                SetRomActivity([r], $"Converting to {r.Format}…");
                r.Progress = 0;
                var progress = new Progress<double>(p => { r.Progress = p; SetRomActivity([r], $"Converting to {r.Format}… {p:0}%"); });
                string? error;
                try { error = await Roms.Convert(r, ((IProgress<double>)progress).Report, _romCts.Token); }
                catch (IOException ex) { error = ex.Message; }
                catch (UnauthorizedAccessException ex) { error = ex.Message; }
                if (error == null)
                {
                    r.OutputSize = File.Exists(r.Output) ? new FileInfo(r.Output).Length
                        : Directory.EnumerateFiles(r.Output, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
                    ok++;
                    AddActivity("Compress", r.Name, $"ROM converted to {r.Format}: {Library.Gb(r.Size)} → {Library.Gb(r.OutputSize)}.");
                }
                else
                {
                    failed++;
                    AddActivity("Error", r.Name, $"ROM conversion failed: {error}. The original is untouched.", "Error");
                }
                r.Progress = -1;
                SetRomActivity([r], error == null ? null : $"Failed: {error}");
                UpdateRomSummary();
            }
        }
        catch (OperationCanceledException)
        {
            SetRomActivity(_romBacklog, null);
            foreach (var r in roms.Where(r => r.Activity?.StartsWith("Converting") == true)) { r.Progress = -1; r.Activity = "Stopped"; r.Notify(); }
            _romBacklog.Clear();
        }
        finally
        {
            _romCts.Dispose();
            _romCts = null;
            RomStop.IsEnabled = false;
        }
        if (ok + failed > 0 && !IsActive) Notice.Post("ROMs converted", $"{ok} converted" + (failed > 0 ? $", {failed} failed" : "") + ".", failed > 0);
    }

    private readonly List<Rom> _romBacklog = [];

    private static void SetRomActivity(IEnumerable<Rom> roms, string? text)
    {
        foreach (var r in roms) { r.Activity = text; r.Notify(); }
    }

    // ---------------------------------------------------------------- navigation

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (PageHome == null) return; // fires once during InitializeComponent
        ShowPage((string)((FrameworkElement)sender).Tag, fromTab: true);
    }

    private void ShowPage(string page, bool fromTab = false)
    {
        _page = page;
        PageHome.Visibility = page == "Home" ? Visibility.Visible : Visibility.Collapsed;
        PageLibrary.Visibility = page == "Library" ? Visibility.Visible : Visibility.Collapsed;
        PageUpdates.Visibility = page == "Updates" ? Visibility.Visible : Visibility.Collapsed;
        PageRoms.Visibility = page == "Roms" ? Visibility.Visible : Visibility.Collapsed;
        if (page == "Roms" && RomsGrid.ItemsSource == null) _ = ScanRoms();
        PageDrives.Visibility = page == "Drives" ? Visibility.Visible : Visibility.Collapsed;
        PageActivity.Visibility = page == "Activity" ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        if (!fromTab)
            foreach (var tab in LogicalTreeHelper.GetChildren((DependencyObject)TabUpdates.Parent).OfType<RadioButton>())
                tab.IsChecked = (string)tab.Tag == page;
        if (page == "Drives") RefreshDrives();
        RefreshUi();
    }

    // ---------------------------------------------------------------- tray

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && Settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                Notice.Post("GameSqueeze is still running", "It stays in the notification area so updates get recompressed. Right-click the tray icon → Exit to quit.",
                    action: "Open", onAction: ShowFromTray);
                _trayHintShown = true;
            }
            return;
        }

        _cts.Cancel(); // kills a running compact.exe; files it already finished stay compressed
        foreach (var w in _watchers.Values) w.Dispose();
        _tray.Dispose();
        Save();
        base.OnClosing(e);
    }
}
