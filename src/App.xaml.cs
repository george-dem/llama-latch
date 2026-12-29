using System.IO;
using System.Windows;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Latch;

public partial class App : Application
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    int _public = 11434, _private = 11439;
    Mutex? _single;
    EventWaitHandle? _show;
    Forms.NotifyIcon? _tray;
    MainWindow? _window;
    readonly Dictionary<string, AskWindow> _asking = [];
    bool _busy;

    public Store Store { get; private set; } = null!;
    public Gate Gate { get; private set; } = null!;
    public OllamaHost Ollama { get; private set; } = null!;
    public Updater Updates { get; private set; } = null!;
    public string? Status { get; private set; }
    public bool Busy => _busy;
    public int PublicPort => _public;
    bool Real => _public == 11434;                      // a test copy never touches startup entries

    static string StartupLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Ollama.lnk");
    string SavedLink => Path.Combine(Store.Folder, "Ollama.lnk");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string? Arg(string name, string? fallback) { int i = Array.IndexOf(e.Args, name); return i >= 0 && i + 1 < e.Args.Length ? e.Args[i + 1] : fallback; }
        _public = int.Parse(Arg("--public", "11434")!);
        _private = int.Parse(Arg("--private", "11439")!);
        var folder = Arg("--data", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Latch"))!;

        if (Arg("--theme", null) == "light") ThemeMode = ThemeMode.Light;

        _show = new(false, EventResetMode.AutoReset, $"Latch.Show.{_public}");
        _single = new(true, $"Latch.{_public}", out bool first);
        if (!first) { _show.Set(); Shutdown(); return; }
        ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, -1, false);

        DispatcherUnhandledException += (_, x) => { Log(x.Exception); x.Handled = true; };
        TaskScheduler.UnobservedTaskException += (_, x) => { Log(x.Exception); x.SetObserved(); };

        Store = new(folder);
        Ollama = new(folder, _public, _private);
        Gate = new(Store, Ollama, _public);
        Gate.AskNeeded += a => Dispatcher.BeginInvoke(() => AskUser(a));
        Store.RulesChanged += () => Dispatcher.BeginInvoke(CloseAnswered);
        Updates = new(Store, Arg("--repo", Updater.RepoFromFile()), Arg("--update-api", "https://api.github.com")!);
        MakeTray();
        Updates.Start();
        if (!e.Args.Contains("--tray")) ShowWindow();
        if (Store.Config.Enabled || e.Args.Contains("--on")) await TurnOn();
    }

    void Log(Exception x) { try { File.AppendAllText(Path.Combine(Store.Folder, "errors.log"), $"{DateTime.Now:s} {x}\n"); } catch (IOException) { } }

    // ------------------------------------------------------------ on / off
    public async Task TurnOn()
    {
        if (_busy || Gate.Listening) return;
        _busy = true; Status = "Turning on…";
        bool touched = false;
        try
        {
            touched = Native.ListenerPid(_public) != 0;
            await Ollama.FreePublicPort(s => Status = s);
            await Gate.StartAsync();
            Ollama.Start();
            if (Real)
            {
                if (File.Exists(StartupLink)) File.Move(StartupLink, SavedLink, true);
                using var k = Registry.CurrentUser.CreateSubKey(RunKey);
                k.SetValue("Latch", $"\"{Environment.ProcessPath}\" --tray");
            }
            Store.Change(c => c.Enabled = true);
            Status = null;
        }
        catch (Exception x)
        {
            Log(x);
            await Gate.StopAsync(); await Ollama.StopAsync();
            if (touched && Native.ListenerPid(_public) == 0) OllamaHost.StartNormal();     // never leave the apps without Ollama
            Status = "Couldn't turn on: " + x.Message;
            ShowWindow();
        }
        finally { _busy = false; }
    }

    /// <summary>Puts everything back the way it was. keepStartup: only until the next sign-in.</summary>
    public async Task TurnOff(bool keepStartup = false)
    {
        if (_busy || !Gate.Listening) return;
        _busy = true; Status = "Turning off…";
        try
        {
            await Gate.StopAsync();
            await Ollama.StopAsync();
            if (Real)
            {
                if (!keepStartup)
                {
                    if (File.Exists(SavedLink) && !File.Exists(StartupLink)) File.Move(SavedLink, StartupLink);
                    using var k = Registry.CurrentUser.CreateSubKey(RunKey);
                    k.DeleteValue("Latch", false);
                }
                OllamaHost.StartNormal();
            }
            if (!keepStartup) Store.Change(c => c.Enabled = false);
            Status = null;
        }
        catch (Exception x) { Log(x); Status = "Problem while turning off: " + x.Message; }
        finally { _busy = false; }
    }

    public async Task PauseAll(bool pause)
    {
        Store.Change(c => c.PausedAll = pause);
        if (pause) await Ollama.Unload();
    }

    public async Task BlockModel(string model, bool blocked)
    {
        Store.SetModel(model, blocked);
        if (blocked) await Ollama.Unload(model);
    }

    async Task Quit()
    {
        if (_busy) return;
        if (Gate.Listening)
        {
            if (MessageBox.Show("Quitting starts the normal Ollama again, so every app can use it, including blocked ones. " +
                "The gate comes back when you next sign in to Windows or open it.\n\nQuit?", "Latch",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            await TurnOff(keepStartup: true);
        }
        Store.Flush();
        _tray?.Dispose();
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e) { Store?.Flush(); base.OnSessionEnding(e); }

    // ------------------------------------------------------------ windows and tray
    void ShowWindow()
    {
        _window ??= new MainWindow(this);
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    /// <summary>Shows the app in File Explorer, with its file selected.</summary>
    public static void ShowFolder(string location)
    {
        if (File.Exists(location)) { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{location}\"")?.Dispose(); return; }
        var dir = Path.IsPathFullyQualified(location) ? location : null;
        while (dir is not null && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);      // since moved or deleted: the nearest folder left
        if (dir is not null) System.Diagnostics.Process.Start("explorer.exe", $"\"{dir}\"")?.Dispose();
    }

    void AskUser(AppEntry a)
    {
        if (_asking.ContainsKey(a.Key) || Store.Decide(a.Key) is not null) return;
        var w = _asking[a.Key] = new AskWindow(a, _asking.Count, access => Store.SetAccess(a.Key, access));
        w.Closed += (_, _) => _asking.Remove(a.Key);
        w.Show();
    }

    void CloseAnswered() { foreach (var (key, w) in _asking.ToList()) if (Store.Decide(key) is not null) w.Close(); }

    void MakeTray()
    {
        using var s = GetResourceStream(new Uri("pack://application:,,,/latch.ico")).Stream;
        _tray = new() { Icon = new System.Drawing.Icon(s, Forms.SystemInformation.SmallIconSize), Text = "Latch", Visible = true, ContextMenuStrip = new() };
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowWindow(); };
        var menu = _tray.ContextMenuStrip;
        menu.Opening += (_, e) =>
        {
            e.Cancel = false;
            menu.Items.Clear();
            menu.Items.Add("Open Latch", null, (_, _) => ShowWindow());
            menu.Items.Add(new Forms.ToolStripSeparator());
            if (Gate.Listening)
            {
                bool paused = Store.Config.PausedAll;
                menu.Items.Add(new Forms.ToolStripMenuItem("Block all apps", null, async (_, _) => await PauseAll(!paused)) { Checked = paused });
                foreach (var a in Store.Apps().OrderBy(a => a.Name))
                    menu.Items.Add(new Forms.ToolStripMenuItem(a.Name.Replace("&", "&&"), null, (_, _) => Store.SetAccess(a.Key, a.Access == Access.Allow ? Access.Block : Access.Allow))
                    { Checked = a.Access == Access.Allow, Enabled = !paused });
                menu.Items.Add(new Forms.ToolStripSeparator());
            }
            if (Updates.Newer is { } v) menu.Items.Add($"Update to {v}…", null, (_, _) => Updates.OpenPage());
            menu.Items.Add("Quit", null, async (_, _) => await Quit());
        };
    }
}
