using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Threading;

namespace Latch;

/// <summary>Looks at the GitHub releases for a newer version. It only tells you; it never installs anything.</summary>
public partial class Updater(Store store, string? repo, string api)
{
    public static readonly Version Current = typeof(Updater).Assembly.GetName().Version!;
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15), DefaultRequestHeaders = { { "User-Agent", "Latch" }, { "Accept", "application/vnd.github+json" } } };
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    string? _page;
    DateTime _tried = DateTime.MinValue;

    public Version? Newer { get; private set; }
    public bool Looking { get; private set; }
    public string Message { get; private set; } = "Hasn't looked yet.";

    [GeneratedRegex(@"^[\w.-]+/[\w.-]+$")] private static partial Regex Repo();

    /// <summary>repo.txt next to the program holds "owner/name"; null while it still has the example in it.</summary>
    public static string? RepoFromFile()
    {
        try
        {
            var s = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "repo.txt")).Trim().TrimEnd('/');
            s = s.Replace("https://github.com/", "", StringComparison.OrdinalIgnoreCase);
            return Repo().IsMatch(s) && !s.StartsWith("your-name/") ? s : null;
        }
        catch (IOException) { return null; }
    }

    public void Start()
    {
        _timer.Tick += async (_, _) => { if (DateTime.Now - _tried >= TimeSpan.FromHours(store.Config.UpdateHours)) await Look(); };
        _timer.Start();
        _ = Look();
    }

    public async Task Look()
    {
        if (Looking) return;
        _tried = DateTime.Now;
        if (repo is null) { Message = "Updates aren't set up: repo.txt needs the GitHub address."; return; }
        Looking = true;
        try
        {
            using var r = await _http.GetAsync($"{api}/repos/{repo}/releases/latest");
            if (r.StatusCode == HttpStatusCode.NotFound) { Newer = null; Message = "No release has been published yet."; return; }
            if (r.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests) { Message = "GitHub asked to wait a while before looking again."; return; }
            r.EnsureSuccessStatusCode();
            var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
            if (!Version.TryParse(j.GetProperty("tag_name").GetString()!.TrimStart('v', 'V'), out var v)) { Message = "The newest release has no version number in its tag."; return; }
            var page = j.GetProperty("html_url").GetString()!;
            _page = page.StartsWith("https://github.com/") ? page : $"https://github.com/{repo}/releases/latest";
            v = new(v.Major, v.Minor, Math.Max(v.Build, 0));
            Newer = v > new Version(Current.Major, Current.Minor, Current.Build) ? v : null;
            Message = Newer is null ? "This is the newest version." : "A new version is available.";
            store.Change(c => c.LastLooked = DateTime.Now);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) { Message = "Couldn't reach GitHub."; }
        finally { Looking = false; }
    }

    public void OpenPage() { if (_page is not null) Process.Start(new ProcessStartInfo(_page) { UseShellExecute = true })?.Dispose(); }
}
