using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace BasaltTray;

/// <summary>BasaltTray.json: optional, found in the exe's folder or a folder above it.</summary>
sealed class Settings
{
    /// <summary>The basalt release folder (with bin\basalt.exe), relative to this file. The tray's Basalt folder menu
    /// rewrites it. Default: a release folder above the exe, else the newest release.</summary>
    public string? Root { get; set; }
    /// <summary>Where the release folders are, relative to this file. Default: the nearest folder above this file
    /// (or the exe) that has any.</summary>
    public string? ReleasesDir { get; set; }
    /// <summary>The config passed to `basalt serve --config`, relative to the root.</summary>
    public string Config { get; set; } = "basalt_config.json";
    /// <summary>A folder with the CUDA 13 runtime DLLs, put first on basalt's PATH. Empty: basalt gets the PATH as is.</summary>
    public string? CudaBin { get; set; }
    /// <summary>How long Stop waits after Ctrl+C before it forces the processes to end.</summary>
    public int StopTimeoutSeconds { get; set; } = 60;
    /// <summary>How long `--cli start` waits for the model to load.</summary>
    public int StartTimeoutSeconds { get; set; } = 300;
    public double PollSeconds { get; set; } = 2;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}

sealed record ProcInfo(int Pid, int ParentPid, string Name, string? Path, DateTime? Created);

sealed record Health(int Code, bool IsBasalt, string? Status, string? Model, bool Loaded, bool Loading, double? Percent)
{
    public bool Ok => Code == 200 && IsBasalt;
    public bool Starting => Code == 503 && IsBasalt;
}

sealed record Snapshot(IReadOnlyList<ProcInfo> Tree, Health? Health, string BaseUrl);

sealed record StopResult(string Message, bool Forced);

/// <summary>An installed release: a folder with bin\basalt.exe, its version from a name like basalt-v0.7.1-windows-x64.</summary>
sealed record Release(string Name, string Path, Version? Version)
{
    public string Label => Version != null ? $"v{Version}" : Name;

    public static Version? ParseVersion(string folderName)
    {
        var m = System.Text.RegularExpressions.Regex.Match(folderName, @"^basalt-v(\d+(?:\.\d+){1,3})(?:-|$)");
        return m.Success && Version.TryParse(m.Groups[1].Value, out var v) ? v : null;
    }

    /// <summary>Newest first; folders without a version after those with one.</summary>
    public static List<Release> List(string? dir)
    {
        if (dir == null || !Directory.Exists(dir)) return [];
        return Directory.GetDirectories(dir)
            .Where(d => File.Exists(System.IO.Path.Combine(d, "bin", "basalt.exe")))
            .Select(d => new Release(System.IO.Path.GetFileName(d), System.IO.Path.GetFullPath(d), ParseVersion(System.IO.Path.GetFileName(d))))
            .OrderByDescending(r => r.Version != null).ThenByDescending(r => r.Version).ThenBy(r => r.Name)
            .ToList();
    }
}

enum State { Unknown, Stopped, Starting, Loading, Ready, Idle, Stopping, Failed, Foreign }

sealed class Basalt
{
    static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };

    public Settings S { get; }
    public string? SettingsPath { get; }
    public string Root { get; }
    public string? ReleasesDir { get; }
    public Release Release { get; }
    public string Exe => Path.Combine(Root, "bin", "basalt.exe");
    public string ConfigPath => Path.GetFullPath(Path.Combine(Root, S.Config));
    public string LogPath => Path.Combine(Root, "basalt.log");
    public string ErrLogPath => Path.Combine(Root, "basalt.err.log");
    public string FaviconPath => Path.Combine(Root, "serve", "web", "favicon-32.png");
    public string VenvPython => Path.Combine(Root, ".venv", "Scripts", "python.exe");

    /// <summary>Where the server answers, from the config's server.host and server.port.</summary>
    public string BaseUrl { get; private set; } = "http://127.0.0.1:8080";

    Basalt(Settings s, string? settingsPath, string root, string? releasesDir)
    {
        S = s;
        SettingsPath = settingsPath;
        Root = root;
        ReleasesDir = releasesDir;
        string name = Path.GetFileName(root);
        Release = new Release(name, root, Release.ParseVersion(name));
        ReadServerAddress();
    }

    /// <summary>The settings file the tray uses: BasaltTray.json in the exe's folder or the nearest folder above.</summary>
    public static string? FindSettings() =>
        Ancestors(AppContext.BaseDirectory).Select(d => Path.Combine(d, "BasaltTray.json")).FirstOrDefault(File.Exists);

    public static Basalt Create(string? rootArg)
    {
        string exeDir = AppContext.BaseDirectory;
        string? settingsPath = FindSettings();
        var settings = new Settings();
        if (settingsPath != null)
        {
            try { settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(settingsPath), Settings.Json) ?? settings; }
            catch (Exception e) { throw new InvalidOperationException($"{settingsPath} is not valid: {e.Message}"); }
        }
        string? settingsDir = settingsPath != null ? Path.GetDirectoryName(settingsPath) : null;
        string? Resolve(string? p) => string.IsNullOrWhiteSpace(p) ? null : Path.GetFullPath(Path.Combine(settingsDir ?? exeDir, p));

        // a tray inside a release folder controls that release; otherwise the releases are in the nearest folder
        // above the settings file (or, without one, above the exe) that has any
        string? inside = Ancestors(exeDir).FirstOrDefault(d => File.Exists(Path.Combine(d, "bin", "basalt.exe")));
        string? releasesDir = Resolve(settings.ReleasesDir)
            ?? (inside != null ? Path.GetDirectoryName(inside) : null)
            ?? Ancestors(settingsDir ?? exeDir).FirstOrDefault(d => Release.List(d).Count > 0);
        string? root = rootArg ?? Resolve(settings.Root) ?? inside ?? Release.List(releasesDir).FirstOrDefault()?.Path;
        if (root == null)
            throw new InvalidOperationException($"No basalt release folder (one with bin\\basalt.exe) in {releasesDir ?? exeDir}. " +
                                                "Set \"root\" in BasaltTray.json or pass --root.");
        root = Path.GetFullPath(root).TrimEnd('\\');
        if (!File.Exists(Path.Combine(root, "bin", "basalt.exe")))
            throw new InvalidOperationException($"{root} has no bin\\basalt.exe.");
        return new Basalt(settings, settingsPath, root, releasesDir);
    }

    /// <summary>Records another release as "root" in BasaltTray.json (made if missing), keeping the rest of the
    /// file, comments included. The path is written relative to the file, with forward slashes.</summary>
    public static void WriteRoot(string? settingsPath, string root)
    {
        settingsPath ??= Path.Combine(AppContext.BaseDirectory, "BasaltTray.json");
        string rel = Path.GetRelativePath(Path.GetDirectoryName(settingsPath)!, root).Replace('\\', '/');
        string value = JsonSerializer.Serialize(rel);
        string text = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : "{\n}\n";
        var rootKey = new System.Text.RegularExpressions.Regex(@"""root""\s*:\s*(null|""(?:[^""\\]|\\.)*"")");
        if (rootKey.IsMatch(text))
            text = rootKey.Replace(text, _ => "\"root\": " + value, 1);
        else
        {
            int brace = text.IndexOf('{');
            bool empty = text[(brace + 1)..].Trim().StartsWith('}');
            text = text[..(brace + 1)] + "\n  \"root\": " + value + (empty ? "" : ",") + text[(brace + 1)..];
        }
        File.WriteAllText(settingsPath, text);
    }

    static IEnumerable<string> Ancestors(string dir)
    {
        for (var d = new DirectoryInfo(dir); d != null; d = d.Parent)
            yield return d.FullName;
    }

    void ReadServerAddress()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            int port = 8080;                                        // serve.config's default
            string? host = null;
            if (doc.RootElement.TryGetProperty("server", out var server) && server.ValueKind == JsonValueKind.Object)
            {
                if (server.TryGetProperty("port", out var p) && p.TryGetInt32(out int v)) port = v;
                if (server.TryGetProperty("host", out var h) && h.ValueKind == JsonValueKind.String) host = h.GetString();
            }
            host = host switch
            {
                null or "" or "0.0.0.0" or "::" or "[::]" or "localhost" => "127.0.0.1",   // listens everywhere: loopback reaches it
                _ when host.Contains(':') && !host.StartsWith('[') => $"[{host}]",
                _ => host,
            };
            BaseUrl = $"http://{host}:{port}";
            Port = port;
        }
        catch { /* a config being edited or missing: keep the last address */ }
    }

    public int Port { get; private set; } = 8080;

    // ---------------------------------------------------------------- state

    public async Task<Snapshot> SnapshotAsync()
    {
        ReadServerAddress();
        var tree = await Task.Run(FindTree);
        // Windows takes ~2 s to refuse a connection to a closed local port: ask /health only when something listens
        var health = Listening(Port) ? await GetHealthAsync(BaseUrl) : null;
        return new Snapshot(tree, health, BaseUrl);
    }

    static bool Listening(int port)
    {
        try
        {
            return System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners().Any(ep => ep.Port == port);
        }
        catch
        {
            return true;                                            // cannot tell: ask
        }
    }

    static async Task<Health?> GetHealthAsync(string baseUrl)
    {
        try
        {
            using var resp = await Http.GetAsync(baseUrl + "/health");
            string body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var j = doc.RootElement;
            string? Str(string k) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            bool Bool(string k) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
            double? percent = j.TryGetProperty("percent", out var pc) && pc.ValueKind == JsonValueKind.Number ? pc.GetDouble() : null;
            return new Health((int)resp.StatusCode, Str("service") == "basalt", Str("status"), Str("model"),
                              Bool("loaded"), Bool("loading"), percent);
        }
        catch
        {
            return null;                                            // nothing listening, or not basalt's JSON
        }
    }

    /// <summary>What a snapshot means on its own; the tray adds Stopping and Failed, which need history.</summary>
    public static (State State, string Detail) Classify(Snapshot s)
    {
        if (s.Health is { Ok: true } h)
        {
            string model = h.Model ?? "model";
            if (s.Tree.Count == 0) return (State.Foreign, $"{model} answers at {s.BaseUrl}, but was not started from this folder");
            if (h.Loaded) return (State.Ready, model);
            if (h.Loading) return (State.Loading, h.Percent is double p ? $"loading {model} {p:0}%" : $"loading {model}");
            return (State.Idle, $"{model} not loaded");
        }
        if (s.Health is { Starting: true }) return (State.Starting, "checking the model");
        if (s.Tree.Count > 0) return (State.Starting, "starting");
        return (State.Stopped, "not running");
    }

    // ---------------------------------------------------------------- processes

    /// <summary>bin\basalt.exe processes of this folder (the `serve` launcher and the engine) and everything they
    /// started (the venv's python and the server it runs).</summary>
    public List<ProcInfo> FindTree()
    {
        var all = new List<(int Pid, int Ppid, string Name)>();
        using (var snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPPROCESS, 0))
        {
            if (snap.IsInvalid) return [];
            var e = new Native.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<Native.PROCESSENTRY32W>() };
            for (bool ok = Native.Process32FirstW(snap, ref e); ok; ok = Native.Process32NextW(snap, ref e))
                all.Add(((int)e.th32ProcessID, (int)e.th32ParentProcessID, e.szExeFile));
        }

        var found = new Dictionary<int, ProcInfo>();
        foreach (var p in all.Where(p => p.Name.Equals("basalt.exe", StringComparison.OrdinalIgnoreCase)))
        {
            var (path, created) = Describe(p.Pid);
            if (path != null && path.Equals(Exe, StringComparison.OrdinalIgnoreCase))
                found[p.Pid] = new ProcInfo(p.Pid, p.Ppid, p.Name, path, created);
        }

        var children = all.ToLookup(p => p.Ppid);
        var queue = new Queue<ProcInfo>(found.Values);
        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            foreach (var c in children[parent.Pid])
            {
                if (found.ContainsKey(c.Pid)) continue;
                var (path, created) = Describe(c.Pid);
                // a parent id can be reused: a real child started after its parent
                if (created != null && parent.Created != null && created < parent.Created) continue;
                var info = new ProcInfo(c.Pid, c.Ppid, c.Name, path, created);
                found[c.Pid] = info;
                queue.Enqueue(info);
            }
        }
        return found.Values.OrderBy(p => found.ContainsKey(p.ParentPid) ? 1 : 0).ThenBy(p => p.Pid).ToList();
    }

    static (string? Path, DateTime? Created) Describe(int pid)
    {
        using var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h.IsInvalid) return (null, null);
        string? path = null;
        var buf = new char[32768];
        uint size = (uint)buf.Length;
        if (Native.QueryFullProcessImageNameW(h, 0, buf, ref size)) path = new string(buf, 0, (int)size);
        DateTime? created = Native.GetProcessTimes(h, out long c, out _, out _, out _) ? DateTime.FromFileTimeUtc(c) : null;
        return (path, created);
    }

    static bool IsAlive(ProcInfo p)
    {
        try
        {
            using var proc = Process.GetProcessById(p.Pid);
            if (proc.HasExited) return false;
            // the same process, not a new one that got its id
            return p.Created == null || Math.Abs((proc.StartTime.ToUniversalTime() - p.Created.Value).TotalSeconds) < 1;
        }
        catch (ArgumentException) { return false; }                 // no process with that id
        catch { return true; }                                      // cannot look: assume it is still there
    }

    // ---------------------------------------------------------------- start

    /// <summary>Starts `bin\basalt.exe serve --config ...` with no window, stdout to basalt.log and stderr to
    /// basalt.err.log, from the release folder. It gets its own (hidden) console so Stop can send it Ctrl+C.</summary>
    public int Start()
    {
        if (FindTree().Count > 0) throw new InvalidOperationException("Basalt is already running.");
        if (!File.Exists(ConfigPath)) throw new InvalidOperationException($"The config {ConfigPath} does not exist.");
        if (!File.Exists(VenvPython))
            throw new InvalidOperationException($"{VenvPython} is missing. In {Root}, run: py -3 -m venv .venv, then " +
                                                ".venv\\Scripts\\pip install -r requirements.txt");
        string? cuda = string.IsNullOrWhiteSpace(S.CudaBin) ? null    // a relative path is relative to BasaltTray.json
            : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SettingsPath) ?? Root, S.CudaBin));
        if (cuda != null && !File.Exists(Path.Combine(cuda, "cudart64_13.dll")))
            throw new InvalidOperationException($"cudaBin in {SettingsPath} has no cudart64_13.dll: {cuda}");

        // Whether a process heeds Ctrl+C is inherited. A tray (or `--cli start`) launched from a shell that turns
        // Ctrl+C off would pass that on to basalt, and Stop's Ctrl+C would then be ignored: turn it back on first.
        Native.SetConsoleCtrlHandler(IntPtr.Zero, false);

        using var nul = Native.OpenInheritable("NUL", write: false);
        using var stdout = Native.OpenInheritable(LogPath, write: true);
        using var stderr = Native.OpenInheritable(ErrLogPath, write: true);

        IntPtr[] handles = [nul.DangerousGetHandle(), stdout.DangerousGetHandle(), stderr.DangerousGetHandle()];
        var si = new Native.STARTUPINFOEXW
        {
            StartupInfo = new Native.STARTUPINFOW
            {
                cb = Marshal.SizeOf<Native.STARTUPINFOEXW>(),
                dwFlags = Native.STARTF_USESTDHANDLES,
                hStdInput = handles[0],
                hStdOutput = handles[1],
                hStdError = handles[2],
            },
        };
        var cmd = new StringBuilder($"\"{Exe}\" serve --config \"{S.Config}\"");
        IntPtr env = BuildEnvironment(cuda);
        IntPtr handleList = Marshal.AllocHGlobal(IntPtr.Size * handles.Length);
        IntPtr attributes = IntPtr.Zero;
        try
        {
            // basalt inherits these three handles and no others: not, say, the pipe of a script reading
            // `--cli start`, which would otherwise stay open for as long as basalt runs
            Marshal.Copy(handles, 0, handleList, handles.Length);
            IntPtr size = IntPtr.Zero;
            Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            if (!Native.InitializeProcThreadAttributeList(attributes, 1, 0, ref size) ||
                !Native.UpdateProcThreadAttribute(attributes, 0, Native.PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handleList,
                                                  IntPtr.Size * handles.Length, IntPtr.Zero, IntPtr.Zero))
                throw new InvalidOperationException("Could not prepare basalt's handles: " +
                                                    new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message);
            si.lpAttributeList = attributes;

            const uint flags = Native.CREATE_NO_WINDOW | Native.CREATE_UNICODE_ENVIRONMENT | Native.EXTENDED_STARTUPINFO_PRESENT;
            if (!Native.CreateProcessW(null, cmd, IntPtr.Zero, IntPtr.Zero, true, flags, env, Root, ref si, out var pi))
                throw new InvalidOperationException("Could not start basalt: " +
                                                    new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message);
            Native.CloseHandle(pi.hThread);
            Native.CloseHandle(pi.hProcess);
            return pi.dwProcessId;
        }
        finally
        {
            if (attributes != IntPtr.Zero)
            {
                Native.DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }
            Marshal.FreeHGlobal(handleList);
            Marshal.FreeHGlobal(env);
        }
    }

    static IntPtr BuildEnvironment(string? cudaBin)
    {
        var vars = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
            vars[(string)e.Key] = e.Value as string ?? "";
        if (cudaBin != null)
            vars["PATH"] = cudaBin + ";" + (vars.TryGetValue("PATH", out var path) ? path : "");
        var block = new StringBuilder();
        foreach (var (k, v) in vars) block.Append(k).Append('=').Append(v).Append('\0');
        block.Append('\0');
        return Marshal.StringToHGlobalUni(block.ToString());
    }

    // ---------------------------------------------------------------- stop

    /// <summary>Ctrl+C to basalt's console (the server then tells the engine to quit), and a forced end of every
    /// process of the tree if it has not exited after StopTimeoutSeconds, or if Ctrl+C could not be sent.</summary>
    /// <summary>How long Stop gives basalt to show it heard Ctrl+C before deciding it ignores Ctrl+C.</summary>
    const int AcknowledgeSeconds = 5;

    public async Task<StopResult> StopAsync()
    {
        var tree = FindTree();
        if (tree.Count == 0) return new StopResult("Basalt was not running.", false);
        var clock = Stopwatch.StartNew();
        bool answeredBefore = Listening(Port) && await GetHealthAsync(BaseUrl) != null;
        long logBefore = LogLength();

        int helperExit = await SendCtrlCAsync(tree.Select(p => p.Pid));
        bool signalled = helperExit == 0;
        TrayLog.Write($"stop {Release.Label}: Ctrl+C helper exit {helperExit}; processes " +
                      string.Join(", ", tree.Select(p => $"{p.Pid} {p.Name}")));
        string why = signalled ? "" : "Could not send Ctrl+C to basalt's console, so it was forced to stop.";

        if (signalled)
        {
            // Heard: the server logs "[server] stopping", stops answering /health, or exits. A basalt started by a
            // program that turns Ctrl+C off shows none of these, and waiting the whole timeout for it gains nothing.
            bool heard = false;
            while (clock.Elapsed.TotalSeconds < AcknowledgeSeconds && !heard)
            {
                heard = !tree.Any(IsAlive) || LogSince(logBefore).Contains("[server] stopping") ||
                        (answeredBefore && await GetHealthAsync(BaseUrl) == null);
                if (!heard) await Task.Delay(500);
            }
            TrayLog.Write(heard ? $"stop {Release.Label}: Ctrl+C heard after {clock.Elapsed.TotalSeconds:0.0}s"
                                : $"stop {Release.Label}: no sign of Ctrl+C after {AcknowledgeSeconds}s");
            if (heard)
            {
                while (clock.Elapsed.TotalSeconds < S.StopTimeoutSeconds)
                {
                    if (!tree.Any(IsAlive)) return new StopResult($"Basalt stopped ({clock.Elapsed.TotalSeconds:0}s).", false);
                    await Task.Delay(500);
                }
                why = $"Basalt did not finish stopping within {S.StopTimeoutSeconds}s after Ctrl+C, so it was forced to.";
            }
            else
            {
                why = "Basalt ignored Ctrl+C, so it was forced to stop. Whatever started it had Ctrl+C turned off " +
                      "(a basalt started from the tray stops cleanly).";
            }
        }

        foreach (var p in tree.Where(IsAlive))
        {
            try { using var proc = Process.GetProcessById(p.Pid); proc.Kill(entireProcessTree: true); }
            catch { /* already gone */ }
        }
        for (int i = 0; i < 20 && tree.Any(IsAlive); i++) await Task.Delay(500);
        if (tree.Any(IsAlive)) throw new InvalidOperationException("Basalt is still running after being forced to stop.");
        return new StopResult(why, true);
    }

    long LogLength()
    {
        try { return new FileInfo(LogPath).Length; }
        catch { return 0; }
    }

    /// <summary>What basalt.log gained after a given length (the server's own lines, as they are written).</summary>
    string LogSince(long offset)
    {
        try
        {
            using var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= offset) return "";
            fs.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(fs);
            return reader.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>Runs this exe again as `--ctrl-c pid...`: attaching to another console and raising Ctrl+C there is
    /// done in a throwaway process, so the tray's own console state is never touched.</summary>
    /// <returns>The helper's exit code: 0 sent, 1 no console to attach to, 2 the event failed, -1 the helper did not run.</returns>
    static async Task<int> SendCtrlCAsync(IEnumerable<int> pids)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("--ctrl-c");
        foreach (int pid in pids) psi.ArgumentList.Add(pid.ToString());
        using var helper = Process.Start(psi);
        if (helper == null) return -1;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await helper.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { helper.Kill(); return -1; }
        return helper.ExitCode;
    }

    /// <summary>The `--ctrl-c` helper: attach to the first of the pids that has a console and send Ctrl+C to every
    /// process on it. The engine runs in its own process group, which ignores Ctrl+C; the server stops it.</summary>
    public static int SendCtrlC(IEnumerable<int> pids)
    {
        Native.FreeConsole();
        foreach (int pid in pids)
        {
            if (!Native.AttachConsole(pid))
            {
                TrayLog.Write($"ctrl-c helper: no console to attach to in {pid} (error {Marshal.GetLastWin32Error()})");
                continue;
            }
            Native.SetConsoleCtrlHandler(IntPtr.Zero, true);            // this helper ignores the event it raises
            bool sent = Native.GenerateConsoleCtrlEvent(Native.CTRL_C_EVENT, 0);
            int error = Marshal.GetLastWin32Error();
            Native.FreeConsole();
            TrayLog.Write($"ctrl-c helper: attached to {pid}'s console, Ctrl+C {(sent ? "sent" : $"failed (error {error})")}");
            return sent ? 0 : 2;
        }
        return 1;
    }

    // ---------------------------------------------------------------- logs

    /// <summary>The last non-empty line of the error log, or of the log, for a failure message.</summary>
    public string? LastLogLine()
    {
        foreach (var path in new[] { ErrLogPath, LogPath })
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                fs.Seek(Math.Max(0, fs.Length - 8192), SeekOrigin.Begin);
                using var reader = new StreamReader(fs);
                var line = reader.ReadToEnd().Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
                if (line != null) return line;
            }
            catch { /* no log yet */ }
        }
        return null;
    }
}
