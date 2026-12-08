using System.Security.Cryptography;
using System.Text;

namespace BasaltTray;

static class Program
{
    /// <summary>
    ///   BasaltTray                        the tray icon
    ///   BasaltTray --cli status|start|stop|restart
    ///                                     the same actions without the icon, printed (exit 0 on success)
    ///   BasaltTray --root DIR ...         another basalt folder than the one found above the exe
    ///   BasaltTray --ctrl-c PID...        internal: Stop's helper
    /// </summary>
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--ctrl-c")
        {
            TrayLog.Init(Basalt.FindSettings());
            return Basalt.SendCtrlC(args.Skip(1).Select(int.Parse));
        }

        string? Option(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        string? cli = Option("--cli");

        Basalt basalt;
        try
        {
            basalt = Basalt.Create(Option("--root"));
        }
        catch (Exception e)
        {
            if (cli != null) return Cli.Fail(e.Message);
            MessageBox.Show(e.Message, "Basalt tray", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }

        TrayLog.Init(basalt.SettingsPath);
        if (cli != null) return Cli.Run(basalt, cli);

        // one tray per install (it can switch between release folders, so not per folder)
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AppContext.BaseDirectory.ToLowerInvariant())))[..16];
        using var mutex = new Mutex(true, @"Local\BasaltTray-" + id, out bool first);
        if (!first)
        {
            MessageBox.Show("The Basalt tray is already running.", "Basalt tray", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        TrayLog.Write($"tray started: {basalt.Release.Label} ({basalt.Root})");
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp(basalt));
        return 0;
    }
}

/// <summary>The tray's actions from a terminal or a script.</summary>
static class Cli
{
    static void Attach()
    {
        if (!Console.IsOutputRedirected) Native.AttachConsole(Native.ATTACH_PARENT_PROCESS);   // a GUI exe has no console of its own
    }

    public static int Fail(string message)
    {
        Attach();
        Console.Error.WriteLine("error: " + message);
        return 2;
    }

    public static int Run(Basalt b, string verb)
    {
        Attach();
        try
        {
            switch (verb)
            {
                case "status":
                {
                    var s = b.SnapshotAsync().GetAwaiter().GetResult();
                    var (state, detail) = Basalt.Classify(s);
                    Console.WriteLine($"{state.ToString().ToLowerInvariant()}: {detail}  ({b.Release.Label} at {s.BaseUrl}, {s.Tree.Count} processes)");
                    foreach (var p in s.Tree) Console.WriteLine($"  {p.Pid,6} <- {p.ParentPid,-6} {p.Path ?? p.Name}");
                    return state == State.Ready ? 0 : 1;
                }
                case "start":
                    return Start(b);
                case "stop":
                    return Stop(b);
                case "restart":
                    return Stop(b) == 0 ? Start(b) : 1;
                default:
                    return Fail($"unknown --cli action '{verb}': use status, start, stop or restart");
            }
        }
        catch (Exception e)
        {
            return Fail(e.Message);
        }
    }

    static int Stop(Basalt b)
    {
        Console.WriteLine("stopping basalt...");
        var r = b.StopAsync().GetAwaiter().GetResult();
        Console.WriteLine(r.Message);
        return 0;
    }

    static int Start(Basalt b)
    {
        int pid = b.Start();
        Console.WriteLine($"started basalt (pid {pid}), waiting for the model to load...");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string? said = null;
        while (clock.Elapsed.TotalSeconds < b.S.StartTimeoutSeconds)
        {
            Thread.Sleep(2000);
            var s = b.SnapshotAsync().GetAwaiter().GetResult();
            var (state, detail) = Basalt.Classify(s);
            if (state is State.Ready or State.Idle)
            {
                Console.WriteLine($"ready: {detail} at {s.BaseUrl} after {clock.Elapsed.TotalSeconds:0}s");
                return 0;
            }
            if (state == State.Stopped)
                return Fail("basalt exited while starting: " + (b.LastLogLine() ?? "see basalt.err.log"));
            if (detail != said) Console.WriteLine($"  {detail}");
            said = detail;
        }
        return Fail($"not ready after {b.S.StartTimeoutSeconds}s (still running: check the log)");
    }
}
