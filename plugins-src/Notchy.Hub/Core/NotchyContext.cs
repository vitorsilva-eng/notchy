using System.Net;
using NotchPeninsula.Plugins;

namespace Notchy.Hub.Core;

/// <summary>
/// What every module shares: the host, one HttpClient, the token vault, the scheduler and a small
/// disk cache. Expensive pieces (the HTTP stack) are built on first use, so a Hub with no module
/// enabled costs almost nothing.
/// </summary>
internal sealed class NotchyContext : IDisposable
{
    public NotchyContext(IPluginHost host)
    {
        Host = host;
        Vault = new TokenVault();
        Scheduler = new Scheduler(host);
        DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Notchy", "hub");   // same folder as the host data (AppIdentity is internal to the host)
        Cache = new JsonCache(Path.Combine(DataDir, "cache"));
        _http = new Lazy<HttpClient>(CreateHttp, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public IPluginHost Host { get; }
    public TokenVault Vault { get; }
    public Scheduler Scheduler { get; }
    public JsonCache Cache { get; }

    /// <summary>%LOCALAPPDATA%\Notchy\hub — created on first write, removed (with the user's OK) on uninstall.</summary>
    public string DataDir { get; }

    /// <summary>
    /// Set while the AI module is on: (question, attachment name, attachment text). Lets another
    /// module offer "ask about this" without knowing the AI module.
    /// </summary>
    public Action<string, string, string>? AskAi { get; set; }

    /// <summary>Set while the Todoist module is on: (title, description) → true when the task was created.</summary>
    public Func<string, string, Task<bool>>? AddTask { get; set; }

    private readonly Lazy<HttpClient> _http;
    private CountingHandler? _counter;

    /// <summary>The one HttpClient for all modules. Created on first use.</summary>
    public HttpClient Http => _http.Value;

    public bool HttpCreated => _http.IsValueCreated;

    /// <summary>HTTP requests sent so far (for the "≤ 1 request/min at idle" budget).</summary>
    public long HttpRequests => _counter?.Count ?? 0;

    public bool IsModuleEnabled(string key) => Host.GetSetting("module." + key, "0") == "1";

    private HttpClient CreateHttp()
    {
        var sockets = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        _counter = new CountingHandler(sockets);
        var client = new HttpClient(_counter) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Notchy/{typeof(NotchyContext).Assembly.GetName().Version?.ToString(3)}");
        HubLog.Info("HTTP client created");
        return client;
    }

    public void Dispose()
    {
        Scheduler.Dispose();
        if (_http.IsValueCreated) _http.Value.Dispose();
    }

    private sealed class CountingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private long _count;
        public long Count => Interlocked.Read(ref _count);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _count);
            return base.SendAsync(request, ct);
        }
    }
}
