using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace Latch;

/// <summary>Runs the real Ollama on a private port, restarts it if it dies, and does the switch-over
/// from (and back to) the normal Ollama app.</summary>
public class OllamaHost(string folder, int publicPort, int privatePort)
{
    readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(4) };
    readonly object _logLock = new();
    CancellationTokenSource? _stop;
    Task? _loop;
    Process? _child;
    int _fails;

    public string Url => $"http://127.0.0.1:{privatePort}";
    public bool Ready { get; private set; }
    public string? Problem { get; private set; }

    static string? Find(string file)
    {
        foreach (var dir in new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama"),
                                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Ollama") })
            if (File.Exists(Path.Combine(dir, file))) return Path.Combine(dir, file);
        return null;
    }

    static bool IsOllama(Process p)
    {
        try { return p.MainModule?.FileName is { } f && Find(Path.GetFileName(f)) is { } known && known.Equals(f, StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    // ---------------------------------------------------------------- switch-over
    /// <summary>Closes the normal Ollama so its port is free. Only ever closes Ollama itself.</summary>
    public async Task FreePublicPort(Action<string> say)
    {
        int pid = Native.ListenerPid(publicPort);
        if (pid == 0) return;
        using var server = Process.GetProcessById(pid);
        if (!IsOllama(server)) throw new InvalidOperationException($"Port {publicPort} is used by {server.ProcessName}, not Ollama.");
        if (Find("ollama.exe") is null) throw new InvalidOperationException("Couldn't find ollama.exe.");

        say("Waiting for a quiet moment…");
        for (var t = Stopwatch.StartNew(); t.Elapsed.TotalSeconds < 45 && Native.HasClients(publicPort);) await Task.Delay(100);
        say("Restarting Ollama behind the gate…");
        if (publicPort == 11434) CloseApps(_ => true);                                   // first, or it would start the server again
        try { server.Kill(true); } catch (InvalidOperationException) { }
        for (int i = 0; i < 50 && Native.ListenerPid(publicPort) != 0; i++) await Task.Delay(100);
    }

    static void CloseApps(Func<Process, bool> which)
    {
        foreach (var p in Process.GetProcessesByName("ollama app"))
            using (p)
                try { if (IsOllama(p) && which(p)) p.Kill(true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Starts the normal Ollama app again, as it was before.</summary>
    public static void StartNormal()
    {
        if (Find("ollama app.exe") is { } app) Process.Start(new ProcessStartInfo(app, "hidden") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(app)! })?.Dispose();
        else if (Find("ollama.exe") is { } exe) Process.Start(new ProcessStartInfo(exe, "serve") { UseShellExecute = false, CreateNoWindow = true })?.Dispose();
    }

    // ---------------------------------------------------------------- keeping it running
    public void Start()
    {
        if (_stop is not null) return;
        _stop = new();
        _loop = Loop(_stop.Token);
    }

    public async Task StopAsync()
    {
        if (_stop is null) return;
        _stop.Cancel();
        try { await _loop!; } catch (OperationCanceledException) { }
        _stop = null;
        Ready = false; Problem = null;
        if (_child is { } c)
        {
            try { c.Kill(true); await c.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception e) when (e is InvalidOperationException or TimeoutException) { }
            c.Dispose(); _child = null;
        }
    }

    async Task Loop(CancellationToken token)
    {
        while (true)
        {
            bool up = await Answers(token);
            if (up) { Ready = true; Problem = null; _fails = 0; }
            else if (_child is null || _child.HasExited)
            {
                Ready = false;
                if (_fails > 0) { Problem = "Ollama stopped. Restarting it…"; await Task.Delay(Math.Min(30, 1 << Math.Min(_fails, 5)) * 1000, token); }
                _fails++;
                Spawn();
            }
            else if (!Ready) Problem ??= "Ollama is starting…";
            // Ollama can take a moment to answer under load: only its process ending counts as down

            // a background copy started by something else (such as an app's own "restart Ollama") can't get its
            // port and would keep retrying. One you open yourself has no "hidden" and is left alone.
            if (publicPort == 11434)
                CloseApps(p => Native.Inspect(p.Id)?.Args.Contains("hidden") == true);
            await Task.Delay(Ready ? 2000 : 300, token);
        }
    }

    async Task<bool> Answers(CancellationToken token)
    {
        try { using var r = await _http.GetAsync(Url + "/api/version", token); return r.IsSuccessStatusCode; }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !token.IsCancellationRequested)) { return false; }
    }

    void Spawn()
    {
        if (Find("ollama.exe") is not { } exe) { Problem = "Couldn't find ollama.exe. Is Ollama installed?"; return; }
        try
        {
            var log = Path.Combine(folder, "ollama.log");
            if (File.Exists(log)) File.Move(log, Path.Combine(folder, "ollama-previous.log"), true);
            var si = new ProcessStartInfo(exe, "serve") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = folder };
            si.Environment["OLLAMA_HOST"] = $"127.0.0.1:{privatePort}";
            _child?.Dispose();
            var p = _child = Process.Start(si)!;
            Native.TieToUs(p);
            DataReceivedEventHandler write = (_, e) =>
            {
                if (e.Data is null) return;
                try { lock (_logLock) if (!File.Exists(log) || new FileInfo(log).Length < 20_000_000) File.AppendAllText(log, e.Data + "\n"); } catch (IOException) { }
            };
            p.ErrorDataReceived += write; p.OutputDataReceived += write;
            p.BeginErrorReadLine(); p.BeginOutputReadLine();
        }
        catch (Exception e) { Problem = "Couldn't start Ollama: " + e.Message; }
    }

    public async Task<bool> WaitReady(TimeSpan max, CancellationToken token)
    {
        for (var t = Stopwatch.StartNew(); !Ready; await Task.Delay(100, token)) if (t.Elapsed > max) return false;
        return true;
    }

    // ---------------------------------------------------------------- models
    public record Loaded(string Name, double Gb);

    public async Task<List<Loaded>> LoadedModels()
    {
        if (!Ready) return [];
        try
        {
            var j = await _http.GetFromJsonAsync<JsonElement>(Url + "/api/ps");
            return [.. j.GetProperty("models").EnumerateArray().Select(m => new Loaded(m.GetProperty("name").GetString()!,
                (m.TryGetProperty("size_vram", out var s) ? s.GetInt64() : 0) / 1e9))];
        }
        catch { return []; }
    }

    public record Installed(string Name, double Gb, string Details);

    /// <summary>null = Ollama couldn't be asked just now.</summary>
    public async Task<List<Installed>?> InstalledModels()
    {
        if (!Ready) return null;
        try
        {
            var j = await _http.GetFromJsonAsync<JsonElement>(Url + "/api/tags");
            static string Text(JsonElement m, string k) => m.TryGetProperty("details", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            return [.. j.GetProperty("models").EnumerateArray().Select(m => new Installed(Store.ModelName(m.GetProperty("name").GetString()!),
                (m.TryGetProperty("size", out var s) ? s.GetInt64() : 0) / 1e9, Text(m, "parameter_size")))];
        }
        catch { return null; }
    }

    public async Task Unload(string? only = null)
    {
        foreach (var m in (await LoadedModels()).Where(m => only is null || Store.ModelName(m.Name) == only))
            try { using var _ = await _http.PostAsJsonAsync(Url + "/api/generate", new { model = m.Name, keep_alive = 0 }); } catch { }
    }
}
