using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Latch;

[JsonConverter(typeof(JsonStringEnumConverter<Access>))]
public enum Access { Ask, Allow, Block }

public class AppEntry
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>What was actually started the last time it asked for Ollama.</summary>
    public string Launched { get; set; } = "";
    /// <summary>A picture you chose for it; empty = look for one.</summary>
    public string Picture { get; set; } = "";
    public Access Access { get; set; }
    /// <summary>Models this app may not use, although it may use Ollama.</summary>
    public List<string> BlockedModels { get; set; } = [];
    [JsonIgnore] public string Location => Launched.Length > 0 ? Launched : Path;
    public DateTime? LastSeen { get; set; }
}

public class Config
{
    public bool Enabled { get; set; }
    public bool PausedAll { get; set; }
    public Access NewApps { get; set; } = Access.Ask;
    public List<string> ProjectFolders { get; set; } = [];
    public double UpdateHours { get; set; } = 1;
    public DateTime? LastLooked { get; set; }
    /// <summary>Models no app may use.</summary>
    public List<string> BlockedModels { get; set; } = [];
    public List<AppEntry> Apps { get; set; } = [];
}

public class Usage
{
    public int Requests { get; set; }
    public int Blocked { get; set; }
    public long TokensIn { get; set; }
    public long TokensOut { get; set; }
    public double Seconds { get; set; }
}

public enum Verdict { Allowed, Blocked, BlockedAll, NotAnswered, ModelBlocked }

/// <summary>The rules and the counters. Prompts and answers are never stored.</summary>
public class Store
{
    readonly object _lock = new();
    readonly string _config, _usage;
    readonly Timer _timer;
    bool _dirty;
    TaskCompletionSource _changed = New();
    Dictionary<string, Dictionary<string, Usage>> _days = [];
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string Folder { get; }
    public Config Config { get; private set; } = new();
    public event Action? RulesChanged;

    static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Store(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
        _config = Path.Combine(folder, "rules.json");
        _usage = Path.Combine(folder, "usage.json");
        Config = Load<Config>(_config) ?? new();
        _days = Load<Dictionary<string, Dictionary<string, Usage>>>(_usage) ?? [];
        AppIdentity.SetProjectFolders(Config.ProjectFolders);
        _timer = new(_ => Flush(), null, 5000, 5000);
    }

    static T? Load<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path)); }
        catch { File.Copy(path, path + ".damaged", true); return null; }   // keep the evidence, start clean
    }

    static void Write(string path, string text)
    {
        File.WriteAllText(path + ".tmp", text);
        File.Move(path + ".tmp", path, true);
    }

    void Save() { try { Write(_config, JsonSerializer.Serialize(Config, Json)); } catch (IOException) { _dirty = true; } }

    public void Flush()
    {
        lock (_lock)
        {
            if (!_dirty) return;
            _dirty = false;
            try { Write(_usage, JsonSerializer.Serialize(_days, Json)); Save(); } catch (Exception) { _dirty = true; }
        }
    }

    public void Change(Action<Config> edit)
    {
        TaskCompletionSource old;
        lock (_lock) { edit(Config); AppIdentity.SetProjectFolders(Config.ProjectFolders); Save(); old = _changed; _changed = New(); }
        old.TrySetResult();
        RulesChanged?.Invoke();
    }

    public Task NextChange { get { lock (_lock) return _changed.Task; } }

    public void SetAccess(string key, Access a) => Change(c => { if (c.Apps.Find(x => x.Key == key) is { } e) e.Access = a; });

    public AppEntry Touch(Identity id)
    {
        lock (_lock)
        {
            var e = Config.Apps.Find(x => x.Key == id.Key);
            if (e is null)
            {
                Config.Apps.Add(e = new() { Key = id.Key, Name = id.Name, Path = id.Path, Launched = id.Launched, Access = Config.NewApps });
                Save();
            }
            if (id.Launched.Length > 0) e.Launched = id.Launched;
            e.LastSeen = DateTime.Now;
            _dirty = true;
            return e;
        }
    }

    /// <summary>One spelling per model, the way Ollama reads names: "Qwen3" and "library/qwen3:latest" are the same.</summary>
    public static string ModelName(string name)
    {
        var s = name.Trim().ToLowerInvariant();
        foreach (var prefix in new[] { "https://", "http://", "registry.ollama.ai/", "library/" }) if (s.StartsWith(prefix)) s = s[prefix.Length..];
        int at = s.IndexOf('@'); if (at > 0) s = s[..at];
        return s.Length == 0 || s.LastIndexOf(':') > s.LastIndexOf('/') ? s : s + ":latest";
    }

    static void Put(List<string> list, string model, bool present) { list.Remove(model); if (present) list.Add(model); }
    public void SetModel(string model, bool blocked) => Change(c => Put(c.BlockedModels, model, blocked));
    public void SetModelForApp(string key, string model, bool blocked) => Change(c => { if (c.Apps.Find(x => x.Key == key) is { } e) Put(e.BlockedModels, model, blocked); });
    public List<string> BlockedModels() { lock (_lock) return [.. Config.BlockedModels]; }

    /// <summary>Whether the app may use this model. An empty name (couldn't be read) is refused if any model rule could apply.</summary>
    public bool ModelAllowed(string key, string model)
    {
        lock (_lock)
        {
            var own = Config.Apps.Find(x => x.Key == key)?.BlockedModels ?? [];
            return model.Length == 0 ? own.Count + Config.BlockedModels.Count == 0 : !own.Contains(model) && !Config.BlockedModels.Contains(model);
        }
    }

    /// <summary>The app rule first, then the model rule.</summary>
    public Verdict? Decide(string key, string? model) =>
        Decide(key) is not Verdict.Allowed and var v ? v : model is null || ModelAllowed(key, model) ? Verdict.Allowed : Verdict.ModelBlocked;

    /// <summary>Usage per model is kept next to the app's own total.</summary>
    public static string ModelKey(string app, string model) => app + "|model:" + model;

    /// <summary>null = the user has to be asked.</summary>
    public Verdict? Decide(string key)
    {
        lock (_lock)
        {
            if (Config.PausedAll) return Verdict.BlockedAll;
            // an app forgotten mid-request counts as new
            return (Config.Apps.Find(x => x.Key == key)?.Access ?? Config.NewApps) switch
            { Access.Allow => Verdict.Allowed, Access.Block => Verdict.Blocked, _ => null };
        }
    }

    public void Count(string key, Action<Usage> add)
    {
        lock (_lock)
        {
            var day = DateTime.Now.ToString("yyyy-MM-dd");
            if (!_days.TryGetValue(day, out var apps))
            {
                _days[day] = apps = [];
                foreach (var old in _days.Keys.Order().SkipLast(90).ToList()) _days.Remove(old);
            }
            if (!apps.TryGetValue(key, out var u)) apps[key] = u = new();
            add(u);
            _dirty = true;
        }
    }

    /// <summary>Requests per day, oldest first.</summary>
    public int[] Daily(string key, int days)
    {
        lock (_lock)
            return [.. Enumerable.Range(0, days).Reverse().Select(i => _days.TryGetValue(DateTime.Now.AddDays(-i).ToString("yyyy-MM-dd"), out var apps) && apps.TryGetValue(key, out var u) ? u.Requests : 0)];
    }

    public Usage Total(string key, int days)
    {
        var sum = new Usage();
        lock (_lock)
            for (int i = 0; i < days; i++)
                if (_days.TryGetValue(DateTime.Now.AddDays(-i).ToString("yyyy-MM-dd"), out var apps) && apps.TryGetValue(key, out var u))
                { sum.Requests += u.Requests; sum.Blocked += u.Blocked; sum.TokensIn += u.TokensIn; sum.TokensOut += u.TokensOut; sum.Seconds += u.Seconds; }
        return sum;
    }

    /// <summary>Every model that has been used in the last days, installed or not.</summary>
    public List<string> UsedModels(int days)
    {
        lock (_lock)
            return [.. _days.Where(d => string.CompareOrdinal(d.Key, DateTime.Now.AddDays(1 - days).ToString("yyyy-MM-dd")) >= 0).SelectMany(d => d.Value.Keys)
                .Select(k => k.LastIndexOf("|model:")is var i and >= 0 ? k[(i + 7)..] : "").Where(m => m.Length > 0).Distinct()];
    }

    public List<AppEntry> Apps()
    {
        lock (_lock) return [.. Config.Apps.Select(a => new AppEntry { Key = a.Key, Name = a.Name, Path = a.Path, Launched = a.Launched, Picture = a.Picture, BlockedModels = [.. a.BlockedModels], Access = a.Access, LastSeen = a.LastSeen })];
    }
}
