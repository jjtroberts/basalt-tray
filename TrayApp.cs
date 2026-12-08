using System.Diagnostics;
using Microsoft.Win32;

namespace BasaltTray;

sealed class TrayApp : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "BasaltTray";

    Basalt basalt;
    StatusIcons icons;
    DateTime settingsStamp;
    readonly NotifyIcon tray;
    readonly ToolStripMenuItem header = new() { Enabled = false };
    readonly ToolStripMenuItem startItem, stopItem, restartItem, statsItem, monitorItem, foldersItem, autostartItem;
    readonly System.Windows.Forms.Timer timer = new();

    State state = State.Unknown;
    Snapshot? last;
    bool polling;
    bool acting;          // a start or stop this tray began is under way
    bool stopping;        // ... and it is a stop
    bool expectingStart;  // this tray started basalt and it has not come up yet: vanishing now is a failure

    public TrayApp(Basalt basalt)
    {
        this.basalt = basalt;
        icons = new StatusIcons(basalt.FaviconPath);
        settingsStamp = Stamp(basalt.SettingsPath);

        startItem = new ToolStripMenuItem("Start", null, async (_, _) => await StartAsync());
        stopItem = new ToolStripMenuItem("Stop", null, async (_, _) => await StopAsync(restart: false));
        restartItem = new ToolStripMenuItem("Restart", null, async (_, _) => await StopAsync(restart: true));
        statsItem = new ToolStripMenuItem("Open stats page", null, (_, _) => Open(this.basalt.BaseUrl + "/"));
        statsItem.Font = new Font(statsItem.Font, FontStyle.Bold);  // the double-click action
        monitorItem = new ToolStripMenuItem("Open request monitor", null, (_, _) => Open(this.basalt.BaseUrl + "/api-monitor"));
        foldersItem = new ToolStripMenuItem("Basalt folder");
        foldersItem.DropDownItems.Add("(none)");                    // keeps the arrow; filled when the menu opens
        autostartItem = new ToolStripMenuItem("Start tray with Windows", null, (_, _) => ToggleAutostart());

        var menu = new ContextMenuStrip();
        menu.Items.AddRange([
            header,
            new ToolStripSeparator(),
            startItem, stopItem, restartItem,
            new ToolStripSeparator(),
            statsItem, monitorItem,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Follow log", null, (_, _) => FollowLog()),
            new ToolStripMenuItem("Open error log", null, (_, _) => Open("notepad.exe", this.basalt.ErrLogPath)),
            new ToolStripMenuItem("Open basalt folder", null, (_, _) => Open(this.basalt.Root)),
            foldersItem,
            new ToolStripSeparator(),
            autostartItem,
            new ToolStripMenuItem("Exit tray (basalt keeps running)", null, (_, _) => ExitThread()),
        ]);
        menu.Opening += (_, _) =>
        {
            autostartItem.Checked = AutostartEnabled();
            FillFolders();
        };

        tray = new NotifyIcon { ContextMenuStrip = menu, Icon = icons.For(State.Unknown), Text = "Basalt", Visible = true };
        tray.DoubleClick += (_, _) =>
        {
            if (last?.Health != null) Open(this.basalt.BaseUrl + "/");
        };

        timer.Interval = (int)Math.Max(500, basalt.S.PollSeconds * 1000);
        timer.Tick += async (_, _) => await PollAsync();
        timer.Start();
        Render();
        _ = PollAsync();
    }

    // ---------------------------------------------------------------- polling

    async Task PollAsync()
    {
        if (polling) return;
        polling = true;
        try
        {
            ReloadIfSettingsChanged();
            while (true)
            {
                var b = basalt;
                var snap = await b.SnapshotAsync();
                if (b != basalt) continue;                          // switched folders meanwhile: look at the new one
                last = snap;
                Apply(snap);
                break;
            }
        }
        catch (Exception e)
        {
            TrayLog.Write("poll failed: " + e);
        }
        finally
        {
            polling = false;
        }
    }

    static DateTime Stamp(string? path) => path != null && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;

    /// <summary>BasaltTray.json edited (by a script or by hand): take its settings, and its root.</summary>
    void ReloadIfSettingsChanged()
    {
        var stamp = Stamp(basalt.SettingsPath);
        if (acting || stamp == settingsStamp) return;
        Basalt next;
        try { next = Basalt.Create(null); }
        catch (Exception e)                                         // half-written or invalid: try again next tick
        {
            TrayLog.Write("settings changed but do not load: " + e.Message);
            return;
        }
        settingsStamp = stamp;
        TrayLog.Write("settings changed on disk");
        Use(next);
    }

    void Use(Basalt next)
    {
        bool moved = !next.Root.Equals(basalt.Root, StringComparison.OrdinalIgnoreCase);
        if (moved) TrayLog.Write($"release {basalt.Release.Label} -> {next.Release.Label} ({next.Root})");
        basalt = next;
        timer.Interval = (int)Math.Max(500, next.S.PollSeconds * 1000);
        if (!moved) return;
        var old = icons;
        icons = new StatusIcons(next.FaviconPath);
        tray.Icon = icons.For(State.Unknown);
        old.Dispose();
        state = State.Unknown;
        last = null;
        expectingStart = false;
        Render();
    }

    void Apply(Snapshot s)
    {
        var prev = state;
        var (next, _) = Basalt.Classify(s);
        if (stopping) next = State.Stopping;
        else if (next == State.Stopped && (expectingStart || prev == State.Failed)) next = State.Failed;

        if (next != prev)
        {
            TrayLog.Write($"{basalt.Release.Label}: {prev} -> {next} ({s.Tree.Count} processes, health {(s.Health == null ? "none" : s.Health.Code.ToString())})");
            if (expectingStart && next is State.Ready or State.Idle)
            {
                expectingStart = false;
                if (next == State.Ready) Notify($"Basalt {basalt.Release.Label} is ready", $"{s.Health?.Model} at {s.BaseUrl}", ToolTipIcon.Info);
            }
            else if (next == State.Failed && prev != State.Failed)
            {
                expectingStart = false;
                Notify("Basalt exited while starting", basalt.LastLogLine() ?? "See basalt.err.log.", ToolTipIcon.Error);
            }
            else if (prev is State.Ready or State.Idle or State.Loading && next == State.Stopped)
            {
                Notify("Basalt stopped", "It was stopped outside the tray, or it exited.", ToolTipIcon.Warning);
            }
        }
        state = next;
        Render();
    }

    void Render()
    {
        string detail = last == null ? "checking" : Basalt.Classify(last).Detail;
        string what = state switch
        {
            State.Unknown => "checking",
            State.Stopped => "stopped",
            State.Starting => "starting",
            State.Loading => "loading",
            State.Ready => "ready",
            State.Idle => "up, model not loaded",
            State.Stopping => "stopping",
            State.Failed => "failed to start",
            State.Foreign => "another basalt is running",
            _ => "",
        };
        string title = $"Basalt {basalt.Release.Label}: {what}";
        string line2 = state switch
        {
            State.Ready or State.Loading or State.Foreign => detail,
            State.Failed => "see basalt.err.log",
            State.Stopping => $"waiting up to {basalt.S.StopTimeoutSeconds}s",
            _ => basalt.BaseUrl.Replace("http://", ""),
        };
        header.Text = $"{title}  ({line2})";
        string tip = $"{title}\n{line2}";
        tray.Text = tip.Length > 127 ? tip[..127] : tip;
        tray.Icon = icons.For(state);

        bool ours = last?.Tree.Count > 0;
        bool answering = last?.Health != null;
        startItem.Enabled = !acting && state is State.Stopped or State.Failed;
        stopItem.Enabled = !acting && ours;
        restartItem.Enabled = !acting && ours;
        statsItem.Enabled = answering;
        monitorItem.Enabled = answering;
    }

    // ---------------------------------------------------------------- the Basalt folder menu

    /// <summary>No start or stop under way and none of this release's processes running: asked of the process list
    /// itself (a few milliseconds), not of the last snapshot, which a switch has just thrown away.</summary>
    bool CanSwitch => !acting && basalt.FindTree().Count == 0;

    void FillFolders()
    {
        bool canSwitch = CanSwitch;
        TrayLog.Write($"menu opened: {basalt.Release.Label} {state}, canSwitch={canSwitch} (acting={acting})");
        foldersItem.DropDownItems.Clear();
        var releases = Release.List(basalt.ReleasesDir);
        if (!releases.Any(r => r.Path.Equals(basalt.Root, StringComparison.OrdinalIgnoreCase)))
            releases.Insert(0, basalt.Release);                     // a root outside the releases folder
        foreach (var r in releases)
        {
            var item = new ToolStripMenuItem($"{r.Label}    {r.Name}")
            {
                Checked = r.Path.Equals(basalt.Root, StringComparison.OrdinalIgnoreCase),
                Enabled = canSwitch,
            };
            item.Click += (_, _) => SwitchTo(r);
            foldersItem.DropDownItems.Add(item);
        }
        if (!canSwitch)
            foldersItem.DropDownItems.Add(new ToolStripMenuItem($"Stop basalt {basalt.Release.Label} to switch") { Enabled = false });
    }

    void SwitchTo(Release r)
    {
        if (!CanSwitch || r.Path.Equals(basalt.Root, StringComparison.OrdinalIgnoreCase)) return;
        TrayLog.Write($"switch to {r.Label} chosen");
        try
        {
            Basalt.WriteRoot(basalt.SettingsPath, r.Path);
            var next = Basalt.Create(null);
            settingsStamp = Stamp(next.SettingsPath);
            Use(next);
            _ = PollAsync();
        }
        catch (Exception e)
        {
            TrayLog.Write("switch failed: " + e);
            Error("Could not switch to " + r.Name, e.Message);
        }
    }

    // ---------------------------------------------------------------- actions

    async Task StartAsync()
    {
        if (acting) return;
        acting = true;
        Render();
        try
        {
            TrayLog.Write($"start {basalt.Release.Label}");
            int pid = await Task.Run(basalt.Start);
            TrayLog.Write($"started pid {pid}");
            expectingStart = true;
            state = State.Starting;
        }
        catch (Exception e)
        {
            TrayLog.Write("start failed: " + e.Message);
            Error("Could not start basalt", e.Message);
        }
        finally
        {
            acting = false;
            Render();
            await PollAsync();
        }
    }

    async Task StopAsync(bool restart)
    {
        if (acting) return;
        acting = stopping = true;
        expectingStart = false;
        state = State.Stopping;
        Render();
        try
        {
            TrayLog.Write($"{(restart ? "restart" : "stop")} {basalt.Release.Label}");
            var result = await basalt.StopAsync();
            TrayLog.Write("stop: " + result.Message);
            if (result.Forced || !restart)
                Notify(result.Forced ? "Basalt was forced to stop" : "Basalt stopped", result.Message,
                       result.Forced ? ToolTipIcon.Warning : ToolTipIcon.Info);
            stopping = false;
            state = State.Stopped;
            if (restart)
            {
                await Task.Run(basalt.Start);
                expectingStart = true;
                state = State.Starting;
            }
        }
        catch (Exception e)
        {
            TrayLog.Write("stop failed: " + e);
            Error(restart ? "Could not restart basalt" : "Could not stop basalt", e.Message);
        }
        finally
        {
            acting = stopping = false;
            Render();
            await PollAsync();
        }
    }

    void FollowLog()
    {
        string log = basalt.LogPath.Replace("'", "''");
        Open("powershell.exe", $"-NoProfile -NoExit -Command \"$Host.UI.RawUI.WindowTitle = 'basalt.log'; Get-Content -LiteralPath '{log}' -Tail 40 -Wait\"");
    }

    static bool AutostartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) is string v && v.Trim('"').Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
    }

    void ToggleAutostart()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (AutostartEnabled()) key.DeleteValue(RunValue, throwOnMissingValue: false);
            else key.SetValue(RunValue, $"\"{Environment.ProcessPath}\"");
            autostartItem.Checked = AutostartEnabled();
        }
        catch (Exception e)
        {
            Error("Could not change the startup setting", e.Message);
        }
    }

    // ---------------------------------------------------------------- helpers

    void Open(string target, string? args = null)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { Arguments = args ?? "", UseShellExecute = true })?.Dispose();
        }
        catch (Exception e)
        {
            Error("Could not open " + target, e.Message);
        }
    }

    void Notify(string title, string text, ToolTipIcon kind) =>
        tray.ShowBalloonTip(5000, title, text.Length > 250 ? text[..250] : text, kind);

    static void Error(string title, string text) =>
        MessageBox.Show(text, title, MessageBoxButtons.OK, MessageBoxIcon.Error);

    protected override void ExitThreadCore()
    {
        timer.Stop();
        tray.Visible = false;
        tray.Dispose();
        icons.Dispose();
        base.ExitThreadCore();
    }
}
