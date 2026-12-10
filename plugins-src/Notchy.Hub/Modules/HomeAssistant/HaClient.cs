using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using Notchy.Hub.Core;

namespace Notchy.Hub.Modules.HomeAssistant;

internal enum HaLinkState { NotConfigured, Connecting, Connected, AuthFailed, Offline }

/// <summary>
/// Home Assistant WebSocket client (<c>/api/websocket</c>). It subscribes only to the pinned
/// entities with <c>subscribe_entities</c>, so HA pushes just their changes: no polling, and a busy
/// HA instance does not flood the PC. Reconnects with exponential backoff (2 s → 5 min) after HA
/// restarts or the network drops; a rejected token stops retrying until the settings change.
/// </summary>
internal sealed class HaClient : IAsyncDisposable
{
    private const int MaxMessageBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    private readonly Func<(Uri? BaseUri, string? Token)> _config;
    private readonly Func<IReadOnlyList<string>> _pins;
    private readonly Action _changed;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, HaEntity> _entities = new(StringComparer.Ordinal);
    private readonly Dictionary<int, TaskCompletionSource<bool>> _pending = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private volatile CancellationTokenSource? _attempt;
    private volatile ClientWebSocket? _ws;
    private Task? _loop;
    private int _nextId;
    private int _subscriptionId;
    private volatile bool _authenticated;   // this attempt got past auth (resets the backoff even if it later fails)

    /// <param name="config">Read at every connection attempt, so a new URL or token takes effect on <see cref="Restart"/>.</param>
    /// <param name="pins">Entity ids to subscribe to.</param>
    /// <param name="changed">Called (on a background thread) when the link state or a pinned entity changes.</param>
    public HaClient(Func<(Uri? BaseUri, string? Token)> config, Func<IReadOnlyList<string>> pins, Action changed)
    {
        _config = config;
        _pins = pins;
        _changed = changed;
    }

    public HaLinkState State { get; private set; } = HaLinkState.Connecting;

    /// <summary>Short reason for the last failure, safe to show (never contains the token).</summary>
    public string? LastError { get; private set; }

    public long Connections => Interlocked.Read(ref _connections);
    private long _connections;

    public long MessagesReceived => Interlocked.Read(ref _messages);
    private long _messages;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_cts.Token));

    /// <summary>Drops the current connection (or wait) and reconnects now with fresh settings and pins.</summary>
    public void Restart()
    {
        try { _attempt?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public HaEntity? Get(string entityId)
    {
        lock (_entities) return _entities.TryGetValue(entityId, out var e) ? e : null;
    }

    /// <summary>Calls the entity's click service (toggle / turn_on / press). True when HA accepted it.</summary>
    public async Task<bool> ActivateAsync(string entityId)
    {
        if (!HaDomains.Supported(entityId)) return false;   // never locks, alarms, climate…, whatever the caller asks
        var ws = _ws;
        if (ws == null || State != HaLinkState.Connected) return false;
        var (domain, service) = HaDomains.ServiceFor(entityId);
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending) _pending[id] = tcs;
        try
        {
            await SendAsync(ws, w =>
            {
                w.WriteNumber("id", id);
                w.WriteString("type", "call_service");
                w.WriteString("domain", domain);
                w.WriteString("service", service);
                w.WriteStartObject("target");
                w.WriteString("entity_id", entityId);
                w.WriteEndObject();
            }, _cts.Token);
            var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(10), _cts.Token));
            return done == tcs.Task && tcs.Task.Result;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            lock (_pending) _pending.Remove(id);
        }
    }

    // ---- connection loop ----

    private async Task RunAsync(CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _attempt = attempt;
            var (baseUri, token) = _config();
            if (baseUri == null || string.IsNullOrEmpty(token))
            {
                SetState(HaLinkState.NotConfigured, null);
                await WaitAsync(Timeout.InfiniteTimeSpan, attempt.Token);
                failures = 0;
                continue;
            }

            SetState(HaLinkState.Connecting, null);
            bool authFailed = false;
            string? error = null;
            _authenticated = false;
            try
            {
                await SessionAsync(baseUri, token, attempt.Token);
                error = "conexão encerrada pelo Home Assistant";
            }
            catch (HaAuthException) { authFailed = true; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested)
            {
                failures = 0;   // Restart(): reconnect at once with the new settings
                continue;
            }
            catch (Exception ex) { error = Describe(ex); }
            finally
            {
                _ws = null;
                FailPending();
            }

            if (ct.IsCancellationRequested) break;
            if (authFailed)
            {
                HubLog.Warn("[ha] token rejected; waiting for new settings");
                SetState(HaLinkState.AuthFailed, "token recusado");
                await WaitAsync(Timeout.InfiniteTimeSpan, attempt.Token);
                failures = 0;
                continue;
            }

            if (_authenticated) failures = 0;   // it worked before dropping: start again from 2 s
            var delay = Backoff(failures++);
            HubLog.Info($"[ha] offline ({error}); retry in {delay.TotalSeconds:0}s");
            SetState(HaLinkState.Offline, error);
            await WaitAsync(delay, attempt.Token);
        }
    }

    private static TimeSpan Backoff(int failures)
    {
        double seconds = Math.Min(2 * Math.Pow(2, Math.Min(failures, 10)), MaxBackoff.TotalSeconds);
        return TimeSpan.FromSeconds(seconds * (0.8 + Random.Shared.NextDouble() * 0.4));
    }

    private static async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { }
    }

    /// <summary>One connection; returns when HA closes it, throws on errors.</summary>
    private async Task SessionAsync(Uri baseUri, string token, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(ConnectTimeout);
            await ws.ConnectAsync(WebSocketUri(baseUri), connectCts.Token);
        }

        var buffer = new ArrayBufferWriter<byte>(16 * 1024);
        using (var hello = await ReceiveAsync(ws, buffer, ct))
        {
            if (hello == null || TypeOf(hello) != "auth_required") throw new InvalidDataException("resposta inesperada");
        }
        await SendAsync(ws, w => { w.WriteString("type", "auth"); w.WriteString("access_token", token); }, ct);
        using (var auth = await ReceiveAsync(ws, buffer, ct))
        {
            string? type = auth == null ? null : TypeOf(auth);
            if (type == "auth_invalid") throw new HaAuthException();
            if (type != "auth_ok") throw new InvalidDataException("resposta inesperada");
        }

        _ws = ws;
        _authenticated = true;
        Interlocked.Increment(ref _connections);
        var pins = _pins();
        lock (_entities)
        {
            foreach (var id in _entities.Keys.Where(k => !pins.Contains(k)).ToList()) _entities.Remove(id);
        }
        if (pins.Count > 0)
        {
            int subId = Interlocked.Increment(ref _nextId);
            Volatile.Write(ref _subscriptionId, subId);
            await SendAsync(ws, w =>
            {
                w.WriteNumber("id", subId);
                w.WriteString("type", "subscribe_entities");
                w.WriteStartArray("entity_ids");
                foreach (var p in pins) w.WriteStringValue(p);
                w.WriteEndArray();
            }, ct);
        }
        HubLog.Info($"[ha] connected; subscribed to {pins.Count} entities");
        SetState(HaLinkState.Connected, null);

        while (!ct.IsCancellationRequested)
        {
            using var msg = await ReceiveAsync(ws, buffer, ct);
            if (msg == null) return;   // closed by HA (restart, shutdown)
            Interlocked.Increment(ref _messages);
            Handle(msg.RootElement);
        }
        ct.ThrowIfCancellationRequested();
    }

    private void Handle(JsonElement root)
    {
        // HA may batch several messages into one JSON array.
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray()) Handle(item);
            return;
        }
        if (root.ValueKind != JsonValueKind.Object) return;
        string? type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
        int id = root.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int i) ? i : -1;

        if (type == "event" && id == Volatile.Read(ref _subscriptionId) && root.TryGetProperty("event", out var ev))
        {
            if (ApplyEntityEvent(ev)) _changed();
        }
        else if (type == "result")
        {
            bool ok = root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
            TaskCompletionSource<bool>? tcs;
            lock (_pending) _pending.TryGetValue(id, out tcs);
            tcs?.TrySetResult(ok);
            if (!ok && id == Volatile.Read(ref _subscriptionId))
            {
                HubLog.Warn("[ha] subscribe_entities rejected");
                LastError = "inscrição recusada";
            }
        }
    }

    /// <summary>
    /// Applies a <c>subscribe_entities</c> event: "a" adds full states, "c" carries diffs
    /// ("+" changed fields), "r" lists removed ids. Fields are compressed: s = state, a = attributes.
    /// </summary>
    private bool ApplyEntityEvent(JsonElement ev)
    {
        bool changed = false;
        lock (_entities)
        {
            if (ev.TryGetProperty("a", out var added) && added.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in added.EnumerateObject())
                {
                    string state = p.Value.TryGetProperty("s", out var s) ? s.ToString() : "unknown";
                    string name = FriendlyName(p.Value) ?? p.Name;
                    _entities[p.Name] = new HaEntity(p.Name, name, state);
                    changed = true;
                }
            }
            if (ev.TryGetProperty("c", out var diffs) && diffs.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in diffs.EnumerateObject())
                {
                    if (!p.Value.TryGetProperty("+", out var plus)) continue;
                    _entities.TryGetValue(p.Name, out var old);
                    string state = plus.TryGetProperty("s", out var s) ? s.ToString() : old?.State ?? "unknown";
                    string name = FriendlyName(plus) ?? old?.Name ?? p.Name;
                    var next = new HaEntity(p.Name, name, state);
                    if (next != old) { _entities[p.Name] = next; changed = true; }
                }
            }
            if (ev.TryGetProperty("r", out var removed) && removed.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in removed.EnumerateArray())
                    if (r.GetString() is { } rid && _entities.Remove(rid)) changed = true;
            }
        }
        return changed;
    }

    private static string? FriendlyName(JsonElement obj)
        => obj.TryGetProperty("a", out var attrs) && attrs.ValueKind == JsonValueKind.Object
           && attrs.TryGetProperty("friendly_name", out var fn) && fn.ValueKind == JsonValueKind.String
            ? fn.GetString()
            : null;

    // ---- framing ----

    private static async Task<JsonDocument?> ReceiveAsync(ClientWebSocket ws, ArrayBufferWriter<byte> buffer, CancellationToken ct)
    {
        buffer.ResetWrittenCount();
        while (true)
        {
            var mem = buffer.GetMemory(8 * 1024);
            var r = await ws.ReceiveAsync(mem, ct);
            if (r.MessageType == WebSocketMessageType.Close)
            {
                try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } catch { }
                return null;
            }
            buffer.Advance(r.Count);
            if (buffer.WrittenCount > MaxMessageBytes) throw new InvalidDataException("mensagem grande demais");
            if (r.EndOfMessage) break;
        }
        return JsonDocument.Parse(buffer.WrittenMemory);
    }

    private async Task SendAsync(ClientWebSocket ws, Action<Utf8JsonWriter> body, CancellationToken ct)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }
        await _sendLock.WaitAsync(ct);
        try { await ws.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, ct); }
        finally
        {
            buffer.Clear();   // the auth message held the token
            _sendLock.Release();
        }
    }

    private static string? TypeOf(JsonDocument doc)
        => doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;

    internal static Uri WebSocketUri(Uri baseUri)
    {
        var b = new UriBuilder(baseUri)
        {
            Scheme = baseUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
            Path = baseUri.AbsolutePath.TrimEnd('/') + "/api/websocket",
        };
        if (b.Uri.IsDefaultPort) b.Port = -1;
        return b.Uri;
    }

    private static string Describe(Exception ex) => ex switch
    {
        WebSocketException { InnerException: { } inner } => inner.Message,
        WebSocketException w => w.Message,
        InvalidDataException d => d.Message,
        OperationCanceledException => "tempo esgotado",
        _ => ex.GetType().Name,
    };

    private void SetState(HaLinkState state, string? error)
    {
        bool changed = State != state || LastError != error;
        State = state;
        LastError = error;
        if (changed) _changed();
    }

    private void FailPending()
    {
        lock (_pending)
        {
            foreach (var tcs in _pending.Values) tcs.TrySetResult(false);
            _pending.Clear();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        var ws = _ws;
        if (ws != null)
        {
            try { ws.Abort(); } catch { }
        }
        if (_loop != null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
        _cts.Dispose();
        _sendLock.Dispose();
    }

    private sealed class HaAuthException : Exception;
}
