using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Latch;

/// <summary>Sits on Ollama's usual port. Every request is matched to the program that sent it, then
/// passed on or refused. There is deliberately no way to change the rules over the network.</summary>
public partial class Gate(Store store, OllamaHost ollama, int port)
{
    public static readonly TimeSpan AskWait = TimeSpan.FromSeconds(30);

    class Flight(string key, bool work, CancellationToken client)
    {
        public readonly string Key = key;
        public readonly bool Work = work;
        public volatile string? Model;
        public readonly CancellationTokenSource Cts = CancellationTokenSource.CreateLinkedTokenSource(client);
    }

    readonly ConcurrentDictionary<Flight, byte> _flights = new();
    readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(5), MaxConnectionsPerServer = int.MaxValue
    }) { Timeout = Timeout.InfiniteTimeSpan };
    WebApplication? _app;

    public event Action<AppEntry>? AskNeeded;
    public bool Listening => _app is not null;
    public bool IsWorking(string key) => _flights.Keys.Any(f => f.Work && f.Key == key);
    public bool IsWorking(string key, string model) => _flights.Keys.Any(f => f.Work && f.Key == key && f.Model == model);

    public async Task StartAsync()
    {
        var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = null;             // model uploads
            k.Limits.MinRequestBodyDataRate = null;
            k.Limits.MinResponseDataRate = null;
            k.Listen(IPAddress.Loopback, port, l =>
            {
                l.Protocols = HttpProtocols.Http1;
                l.Use(next => ctx =>
                {
                    // identified on connecting, while the program is certainly still running
                    int pid = ctx.RemoteEndPoint is IPEndPoint ep ? Native.ClientPid(ep.Port, port) : 0;
                    ctx.Items["app"] = AppIdentity.FromPid(pid);
                    return next(ctx);
                });
            });
        });
        b.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));
        var app = b.Build();
        app.Run(Handle);
        try { await app.StartAsync(); }
        catch { await app.DisposeAsync(); throw; }
        _app = app;
        store.RulesChanged += CancelRefused;
    }

    public async Task StopAsync()
    {
        if (_app is not { } app) return;
        _app = null;
        store.RulesChanged -= CancelRefused;
        foreach (var f in _flights.Keys) Cancel(f);
        await app.StopAsync();
        await app.DisposeAsync();
    }

    /// <summary>Blocking an app also stops what it is doing right now.</summary>
    void CancelRefused()
    {
        foreach (var f in _flights.Keys)
            if (store.Decide(f.Key, f.Model) is Verdict.Blocked or Verdict.BlockedAll or Verdict.ModelBlocked) Cancel(f);
    }

    static void Cancel(Flight f) { try { f.Cts.Cancel(); } catch (ObjectDisposedException) { } }

    static bool IsWork(HttpRequest r) => HttpMethods.IsPost(r.Method) && r.Path.Value is { } p
        && (p is "/api/chat" or "/api/generate" or "/api/embed" or "/api/embeddings" || p.StartsWith("/v1/"));

    async Task Handle(HttpContext ctx)
    {
        var id = ctx.Features.Get<IConnectionItemsFeature>()?.Items["app"] as Identity ?? AppIdentity.Unknown;
        var entry = store.Touch(id);

        if (ctx.Request.Path == "/latch/status")
        {
            // with ?model=name the answer is about that model
            var asked = ctx.Request.Query["model"].ToString();
            var access = store.Decide(id.Key, asked.Length > 0 ? Store.ModelName(asked) : null) switch { Verdict.Allowed => "allowed", null => "pending", _ => "blocked" };
            await ctx.Response.WriteAsJsonAsync(new { latch = Updater.Current.ToString(3), app = entry.Name, access, blocked_models = store.BlockedModels().Union(store.Apps().Find(a => a.Key == id.Key)?.BlockedModels ?? []), ollama_ready = ollama.Ready });
            return;
        }

        var flight = new Flight(id.Key, IsWork(ctx.Request), ctx.RequestAborted);
        _flights[flight] = 0;
        try
        {
            var verdict = await Ask(entry, flight.Cts.Token);
            if (verdict != Verdict.Allowed) { await Refuse(ctx, entry, verdict); return; }
            byte[]? body = null;
            if (flight.Work)
            {
                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms, flight.Cts.Token);
                body = ms.ToArray();
                flight.Model = ReadModel(body);                                 // set before deciding, so a rule changed right now still cancels it
                if (store.Decide(id.Key, flight.Model) is Verdict.ModelBlocked) { await Refuse(ctx, entry, Verdict.ModelBlocked, flight.Model); return; }
                Count(flight, u => u.Requests++);
            }
            await Forward(ctx, flight, body);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or HttpRequestException)
        {
            if (ctx.RequestAborted.IsCancellationRequested) return;             // the app itself gave up
            if (ctx.Response.HasStarted) { ctx.Abort(); return; }
            if (store.Decide(id.Key, flight.Model) is (Verdict.Blocked or Verdict.BlockedAll or Verdict.ModelBlocked) and var why) await Refuse(ctx, entry, why, flight.Model);
            else await Error(ctx, 502, "Latch couldn't reach Ollama: " + e.Message);
        }
        finally { _flights.TryRemove(flight, out _); flight.Cts.Dispose(); }
    }

    async Task<Verdict> Ask(AppEntry entry, CancellationToken token)
    {
        var deadline = Task.Delay(AskWait, token);
        bool asked = false;
        while (true)
        {
            var change = store.NextChange;                                      // taken before looking, so no answer is missed
            if (store.Decide(entry.Key) is { } v) return v;
            if (!asked) { asked = true; AskNeeded?.Invoke(entry); }
            if (await Task.WhenAny(change, deadline) == deadline) { token.ThrowIfCancellationRequested(); return Verdict.NotAnswered; }
        }
    }

    void Count(Flight f, Action<Usage> add)
    {
        store.Count(f.Key, add);
        if (f.Model is { Length: > 0 } m) store.Count(Store.ModelKey(f.Key, m), add);
    }

    /// <summary>The model a request asks for. Read the way Ollama does: any letter case, the last one wins. Empty if unreadable.</summary>
    static string ReadModel(byte[] body)
    {
        var model = "";
        try
        {
            var r = new Utf8JsonReader(body);
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return "";
            while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
            {
                bool hit = string.Equals(r.GetString(), "model", StringComparison.OrdinalIgnoreCase);
                r.Read();
                if (hit && r.TokenType == JsonTokenType.String) model = r.GetString()!;
                else r.Skip();
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return ""; }
        return Store.ModelName(model);
    }

    Task Refuse(HttpContext ctx, AppEntry entry, Verdict v, string? model = null)
    {
        store.Count(entry.Key, u => u.Blocked++);
        if (model is { Length: > 0 }) store.Count(Store.ModelKey(entry.Key, model), u => u.Blocked++);
        var (reason, text) = v switch
        {
            Verdict.BlockedAll => ("all", "Blocked by you in Latch: all apps are paused"),
            Verdict.ModelBlocked => ("model", model is { Length: > 0 } ? $"Blocked by you in Latch: {model} for {entry.Name}" : "Latch couldn't tell which model this is for, and some models are blocked"),
            Verdict.NotAnswered => ("pending", $"Latch is waiting for you to allow or block {entry.Name}"),
            _ => ("app", $"Blocked by you in Latch: {entry.Name}")
        };
        ctx.Response.StatusCode = 403;
        ctx.Response.Headers["X-Latch"] = "blocked";
        return ctx.Response.WriteAsJsonAsync(new { error = text, latch = "blocked", reason, model });
    }

    static Task Error(HttpContext ctx, int code, string text)
    {
        ctx.Response.StatusCode = code;
        return ctx.Response.WriteAsJsonAsync(new { error = text });
    }

    static readonly HashSet<string> Hop = new(StringComparer.OrdinalIgnoreCase)
    { "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "TE", "Trailer", "Upgrade", "Expect", "Host" };

    async Task Forward(HttpContext ctx, Flight flight, byte[]? sent)
    {
        var token = flight.Cts.Token;
        if (!await ollama.WaitReady(TimeSpan.FromSeconds(30), token)) { await Error(ctx, 503, "Ollama is not running yet"); return; }

        using var req = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), ollama.Url + ctx.Request.GetEncodedPathAndQuery());
        if (sent is not null) req.Content = new ByteArrayContent(sent);
        else if (ctx.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true) req.Content = new StreamContent(ctx.Request.Body);
        foreach (var (k, v) in ctx.Request.Headers)
            if (!Hop.Contains(k) && !req.Headers.TryAddWithoutValidation(k, (IEnumerable<string?>)v)) req.Content?.Headers.TryAddWithoutValidation(k, (IEnumerable<string?>)v);
        // the original Host goes along: Ollama uses it to refuse web pages posing as local ones
        req.Headers.Host = ctx.Request.Host.Value;

        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
        ctx.Response.StatusCode = (int)res.StatusCode;
        foreach (var (k, v) in res.Headers.Concat(res.Content.Headers))
            if (!Hop.Contains(k)) ctx.Response.Headers[k] = v.ToArray();
        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        await using var body = await res.Content.ReadAsStreamAsync(token);
        var buf = new byte[16384];
        var tail = "";
        int n;
        while ((n = await body.ReadAsync(buf, token)) > 0)
        {
            // read before passing on: the app may hang up the moment it has the last byte
            if (flight.Work) { tail += Encoding.Latin1.GetString(buf, 0, n); if (tail.Length > 4096) tail = tail[^4096..]; }
            await ctx.Response.Body.WriteAsync(buf.AsMemory(0, n), token);
            await ctx.Response.Body.FlushAsync(token);
        }
        if (flight.Work) Count(flight, u =>
        {
            u.TokensIn += Last(InTokens(), tail);
            u.TokensOut += Last(OutTokens(), tail);
            u.Seconds += Last(Duration(), tail) / 1e9;
        });
    }

    static long Last(Regex r, string s) => r.Matches(s) is { Count: > 0 } m && long.TryParse(m[^1].Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;
    [GeneratedRegex(@"""(?:prompt_eval_count|prompt_tokens|input_tokens)""\s*:\s*(\d+)")] private static partial Regex InTokens();
    [GeneratedRegex(@"""(?:eval_count|completion_tokens|output_tokens)""\s*:\s*(\d+)")] private static partial Regex OutTokens();
    [GeneratedRegex(@"""total_duration""\s*:\s*(\d+)")] private static partial Regex Duration();
}
