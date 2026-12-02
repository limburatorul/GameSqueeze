using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;

namespace GameSqueeze;

public partial class App : Application
{
#if DEBUG
    // Dev builds get their own instance so they can run next to the installed app.
    private const string InstanceName = "GameSqueeze.SingleInstance.Debug";
    private const string ShowSignalName = "GameSqueeze.Show.Debug";
#else
    private const string InstanceName = "GameSqueeze.SingleInstance";
    private const string ShowSignalName = "GameSqueeze.Show";
#endif
    private Mutex? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
#if DEBUG
        Library.SelfCheck();
#endif
        base.OnStartup(e);

        // Used by the installer and uninstaller: toggle "start with Windows" and exit without UI.
        if (e.Args.FirstOrDefault(a => a.StartsWith("--set-autostart=")) is { } set)
        {
            try { AutoStart.Set(set.EndsWith("=on")); Shutdown(0); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Debug.WriteLine(ex);
                Shutdown(1);
            }
            return;
        }

        // One instance: a second launch (shortcut, autostart) just brings the running one to the front.
        _instance = new Mutex(true, InstanceName, out bool first);
        var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        if (!first)
        {
            showSignal.Set();
            Shutdown(0);
            return;
        }

        CollectAccent(Resources);
        var window = new MainWindow();
        new Thread(() =>
        {
            while (showSignal.WaitOne()) Dispatcher.Invoke(window.ShowFromTray);
        }) { IsBackground = true, Name = "show-signal" }.Start();

        bool tray = e.Args.Contains("--tray"); // started with Windows: stay in the notification area
        if (!tray) window.Show();
        _ = window.Initialize();
    }

    private static readonly List<(Action<Color> Set, int Shade)> AccentTargets = [];

    /// <summary>
    /// The Fluent theme copies the Windows accent colour (e.g. pink) into its brushes when it loads, so overriding
    /// the accent keys in App.xaml doesn't reach check boxes, combo boxes or progress bars. This finds every brush
    /// that shows a Windows accent shade (base, light 1-3, dark 1-3) once, so SetAccent can recolour them per theme.
    /// </summary>
    private static void CollectAccent(ResourceDictionary root)
    {
        Color[] shades = [SystemColors.AccentColor, SystemColors.AccentColorLight1, SystemColors.AccentColorLight2, SystemColors.AccentColorLight3,
                          SystemColors.AccentColorDark1, SystemColors.AccentColorDark2, SystemColors.AccentColorDark3];
        void Walk(ResourceDictionary d)
        {
            foreach (var key in d.Keys.Cast<object>().ToList())
            {
                switch (d[key])
                {
                    case SolidColorBrush b when Array.IndexOf(shades, b.Color) is var i and >= 0:
                        // Fluent's accent brushes are not frozen: recolouring in place also cuts their link to the system accent.
                        if (b.IsFrozen) { var op = b.Opacity; AccentTargets.Add((c => d[key] = new SolidColorBrush(c) { Opacity = op }, i)); }
                        // SetCurrentValue, not b.Color = c: assigning detaches the brush's live reference to the
                        // Windows accent, which throws (NullReferenceException in ResourceReferenceExpression.OnDetach).
                        else AccentTargets.Add((c => b.SetCurrentValue(SolidColorBrush.ColorProperty, c), i));
                        break;
                    case Color c when Array.IndexOf(shades, c) is var i and >= 0:
                        AccentTargets.Add((n => d[key] = n, i));
                        break;
                }
            }
            foreach (var md in d.MergedDictionaries) Walk(md);
        }
        Walk(root);
    }

    /// <summary>Recolours the Fluent controls: shades = base, light 1-3, dark 1-3.</summary>
    public static void SetAccent(Color[] shades)
    {
        foreach (var (set, shade) in AccentTargets) set(shades[shade]);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.Dispose();
        base.OnExit(e);
    }
}
