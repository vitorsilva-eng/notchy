using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Notchy.Hub.Core;

namespace Notchy.Hub.Modules.Todoist;

/// <summary>A task with a due date (only those matter on the island).</summary>
internal sealed record TodoTask(string Id, string Content, DateOnly DueDate, DateTime? DueLocal, bool Recurring, int Priority)
{
    public bool IsOverdue(DateTime now)
        => DueDate < DateOnly.FromDateTime(now) || (DueLocal is { } t && t < now);
}

internal enum TodoistState { NotConfigured, Ok, AuthFailed, Error }

/// <summary>
/// Todoist API v1 through the Sync endpoint: one full sync, then incremental syncs with
/// <c>sync_token</c>, so a poll that finds nothing new returns a few hundred bytes. Only tasks that
/// have a due date and are still open are kept. The state (token + tasks) is cached on disk,
/// encrypted with DPAPI, so the pill is right at start-up and the next sync stays incremental.
/// </summary>
internal sealed class TodoistClient
{
    internal const string ApiBase = "https://api.todoist.com/api/v1/";
    private readonly NotchyContext _ctx;
    private readonly Func<string?> _token;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly Dictionary<string, TodoTask> _tasks = new(StringComparer.Ordinal);
    private string _syncToken = "*";
    private readonly string _stateFile;

    public TodoistClient(NotchyContext ctx, Func<string?> token)
    {
        _ctx = ctx;
        _token = token;
        _stateFile = Path.Combine(ctx.DataDir, "todoist", "state.bin");
        LoadState();
    }

    public TodoistState State { get; private set; } = TodoistState.NotConfigured;
    public DateTime? LastSyncUtc { get; private set; }
    public event Action? Changed;

    public TodoTask[] Snapshot()
    {
        lock (_gate) return _tasks.Values.ToArray();
    }

    /// <summary>Overdue and today's tasks: overdue first, then by time, then by priority (p1 first).</summary>
    public TodoTask[] Today(DateTime now)
    {
        var today = DateOnly.FromDateTime(now);
        return Snapshot()
            .Where(t => t.DueDate <= today)
            .OrderByDescending(t => t.IsOverdue(now))
            .ThenBy(t => t.DueDate)
            .ThenBy(t => t.DueLocal ?? DateTime.MaxValue)
            .ThenByDescending(t => t.Priority)
            .ThenBy(t => t.Content, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    // ---- sync ----

    public async Task SyncAsync(CancellationToken ct, string? commandsJson = null)
    {
        string? token = _token();
        if (string.IsNullOrEmpty(token)) { SetState(TodoistState.NotConfigured); return; }
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string since;
            lock (_gate) since = _syncToken;
            var form = new List<KeyValuePair<string, string>>
            {
                new("sync_token", since),
                new("resource_types", "[\"items\"]"),
            };
            if (commandsJson != null) form.Add(new("commands", commandsJson));
            using var req = new HttpRequestMessage(HttpMethod.Post, ApiBase + "sync") { Content = new FormUrlEncodedContent(form) };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await _ctx.Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                SetState(TodoistState.AuthFailed);
                return;
            }
            if (!resp.IsSuccessStatusCode)
            {
                SetState(TodoistState.Error);
                throw new HttpRequestException($"todoist sync HTTP {(int)resp.StatusCode}");
            }
            await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
            int changed = Apply(doc.RootElement, out bool full);
            if (commandsJson != null) LogCommandStatus(doc.RootElement);
            LastSyncUtc = DateTime.UtcNow;
            SetState(TodoistState.Ok, force: true);
            if (full || changed > 0) SaveState();
            if (full) HubLog.Info($"[todoist] full sync: {_tasks.Count} tasks with a due date");
        }
        catch (Exception) when (!ct.IsCancellationRequested && State != TodoistState.AuthFailed)
        {
            if (State == TodoistState.Ok || State == TodoistState.NotConfigured) SetState(TodoistState.Error);
            throw;
        }
        finally { _syncLock.Release(); }
    }

    /// <summary>Applies one sync response. Returns how many tasks were added, changed or removed.</summary>
    internal int Apply(JsonElement root, out bool full)
    {
        full = root.TryGetProperty("full_sync", out var fs) && fs.ValueKind == JsonValueKind.True;
        int changed = 0;
        lock (_gate)
        {
            if (full) { changed = _tasks.Count; _tasks.Clear(); }
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in items.EnumerateArray())
                {
                    string? id = Str(it, "id");
                    if (id == null) continue;
                    var task = Parse(it);
                    if (task == null) { if (_tasks.Remove(id)) changed++; }
                    else { _tasks[id] = task; changed++; }
                }
            }
            if (Str(root, "sync_token") is { } next) _syncToken = next;
        }
        return changed;
    }

    /// <summary>A due, open, not deleted task, or null when the island should not show it.</summary>
    internal static TodoTask? Parse(JsonElement it)
    {
        if (Bool(it, "checked") || Bool(it, "is_deleted")) return null;
        if (!it.TryGetProperty("due", out var due) || due.ValueKind != JsonValueKind.Object) return null;
        string? date = Str(due, "date");
        if (date == null || date.Length < 10) return null;
        if (!DateOnly.TryParseExact(date[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return null;
        DateTime? at = null;
        if (date.Length > 10)
        {
            // "…Z" is a fixed moment; without Z it is a floating local time (Todoist's convention).
            if (date.EndsWith('Z') && DateTime.TryParse(date, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc))
                at = DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();
            else if (date.Length >= 19 && DateTime.TryParseExact(date[..19], "yyyy-MM-ddTHH:mm:ss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
                at = local;
            if (at != null) day = DateOnly.FromDateTime(at.Value);
        }
        int priority = it.TryGetProperty("priority", out var p) && p.TryGetInt32(out int pv) ? pv : 1;
        bool recurring = Bool(due, "is_recurring");
        return new TodoTask(Str(it, "id")!, Str(it, "content") ?? "", day, at, recurring, priority);
    }

    private static void LogCommandStatus(JsonElement root)
    {
        if (!root.TryGetProperty("sync_status", out var st) || st.ValueKind != JsonValueKind.Object) return;
        foreach (var kv in st.EnumerateObject())
            if (kv.Value.ValueKind != JsonValueKind.String || kv.Value.GetString() != "ok")
                HubLog.Warn($"[todoist] command failed: {(kv.Value.ValueKind == JsonValueKind.Object && kv.Value.TryGetProperty("error_tag", out var tag) ? tag.GetString() : "?")}");
    }

    /// <summary>Completes a task (a recurring one moves to its next date). The row disappears at once.</summary>
    public async Task<bool> CloseAsync(string id, CancellationToken ct)
    {
        lock (_gate) _tasks.Remove(id);
        Changed?.Invoke();
        string uuid = Guid.NewGuid().ToString();
        string commands = $"[{{\"type\":\"item_close\",\"uuid\":\"{uuid}\",\"args\":{{\"id\":{Json(id)}}}}}]";
        try { await SyncAsync(ct, commands).ConfigureAwait(false); return State == TodoistState.Ok; }
        catch (Exception ex) { HubLog.Warn($"[todoist] close failed: {ex.Message}"); return false; }
    }

    /// <summary>Todoist quick add: natural-language dates, #project, @label, p1–p4, in the account's language.</summary>
    public async Task<bool> QuickAddAsync(string text, CancellationToken ct)
    {
        string? token = _token();
        if (string.IsNullOrEmpty(token)) return false;
        try
        {
            string json = "{\"text\":" + Json(text) + "}";
            using var req = new HttpRequestMessage(HttpMethod.Post, ApiBase + "tasks/quick")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await _ctx.Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                HubLog.Warn($"[todoist] quick add HTTP {(int)resp.StatusCode}");
                return false;
            }
            await SyncAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            HubLog.Warn($"[todoist] quick add failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Creates one Inbox task with exactly this title (no date or "#project" parsing) and description.</summary>
    public async Task<bool> AddTaskAsync(string title, string description, CancellationToken ct)
    {
        string? token = _token();
        if (string.IsNullOrEmpty(token)) return false;
        try
        {
            if (title.Length > 500) title = title[..499] + "…";
            if (description.Length > 16000) description = description[..15999] + "…";
            using var req = new HttpRequestMessage(HttpMethod.Post, ApiBase + "tasks")
            {
                Content = new StringContent("{\"content\":" + Json(title) + ",\"description\":" + Json(description) + "}", Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await _ctx.Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) HubLog.Warn($"[todoist] add task HTTP {(int)resp.StatusCode}");
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            HubLog.Warn($"[todoist] add task failed: {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>Forget everything (new token, or the user removed it).</summary>
    public void Reset()
    {
        lock (_gate) { _tasks.Clear(); _syncToken = "*"; }
        try { File.Delete(_stateFile); } catch { }
        SetState(TodoistState.NotConfigured);
    }

    private void SetState(TodoistState s, bool force = false)
    {
        if (State == s && !force) return;
        State = s;
        Changed?.Invoke();
    }

    // ---- encrypted state file ----

    private void SaveState()
    {
        try
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                lock (_gate)
                {
                    w.WriteString("sync_token", _syncToken);
                    w.WriteStartArray("tasks");
                    foreach (var t in _tasks.Values)
                    {
                        w.WriteStartObject();
                        w.WriteString("id", t.Id);
                        w.WriteString("content", t.Content);
                        w.WriteString("day", t.DueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                        if (t.DueLocal is { } at) w.WriteString("at", at.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
                        w.WriteBoolean("rec", t.Recurring);
                        w.WriteNumber("p", t.Priority);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            byte[] cipher = Dpapi.Protect(ms.GetBuffer().AsSpan(0, (int)ms.Length));
            Directory.CreateDirectory(Path.GetDirectoryName(_stateFile)!);
            string tmp = _stateFile + ".tmp";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, _stateFile, overwrite: true);
        }
        catch (Exception ex) { HubLog.Warn($"[todoist] save state: {ex.Message}"); }
    }

    private void LoadState()
    {
        try
        {
            if (!File.Exists(_stateFile)) return;
            byte[]? plain = Dpapi.Unprotect(File.ReadAllBytes(_stateFile));
            if (plain == null) return;
            using var doc = JsonDocument.Parse(plain);
            var root = doc.RootElement;
            lock (_gate)
            {
                _syncToken = Str(root, "sync_token") ?? "*";
                foreach (var t in root.GetProperty("tasks").EnumerateArray())
                {
                    var day = DateOnly.ParseExact(Str(t, "day")!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                    DateTime? at = Str(t, "at") is { } s ? DateTime.ParseExact(s, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : null;
                    var task = new TodoTask(Str(t, "id")!, Str(t, "content") ?? "", day, at, Bool(t, "rec"), t.GetProperty("p").GetInt32());
                    _tasks[task.Id] = task;
                }
            }
            Array.Clear(plain);
        }
        catch (Exception ex)
        {
            HubLog.Warn($"[todoist] cached state unreadable, starting over: {ex.Message}");
            lock (_gate) { _tasks.Clear(); _syncToken = "*"; }
        }
    }

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        } : null;

    private static string Json(string s) => "\"" + JsonEncodedText.Encode(s).ToString() + "\"";

    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
