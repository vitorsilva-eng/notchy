using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Notchy.Hub.Core;

namespace Notchy.Hub.Modules.HomeAssistant;

/// <summary>
/// One-off Home Assistant REST calls, usable by any module (the focus timer fires scenes with it)
/// whether or not the Home Assistant module is turned on. Reads the same URL and token.
/// </summary>
internal static class HaRest
{
    public static bool IsConfigured(NotchyContext ctx)
        => HaModule.NormalizeUrl(ctx.Host.GetSetting(HaModule.UrlSetting, "")) != null
           && ctx.Vault.Has(HaModule.ModuleKey, HaModule.TokenName);

    /// <summary>GET /api/states filtered by <paramref name="keep"/>, sorted by domain then name. Throws on failure.</summary>
    public static async Task<List<HaEntity>> GetStatesAsync(NotchyContext ctx, Func<string, bool> keep, CancellationToken ct)
    {
        using var req = NewRequest(ctx, HttpMethod.Get, "api/states");
        using var res = await ctx.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)res.StatusCode}", null, res.StatusCode);
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, default, ct);
        var list = new List<HaEntity>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            string? id = item.TryGetProperty("entity_id", out var idEl) ? idEl.GetString() : null;
            if (id == null || !keep(id)) continue;
            string state = item.TryGetProperty("state", out var s) ? s.ToString() : "";
            string name = item.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object
                          && attrs.TryGetProperty("friendly_name", out var fn) && fn.ValueKind == JsonValueKind.String
                ? fn.GetString() ?? id
                : id;
            list.Add(new HaEntity(id, name, state));
        }
        list.Sort((a, b) =>
        {
            int d = string.CompareOrdinal(a.Domain, b.Domain);
            return d != 0 ? d : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        });
        return list;
    }

    /// <summary>
    /// Switches the entity on or off (scenes, scripts and buttons just run). Returns false on any
    /// failure; never throws.
    /// </summary>
    public static async Task<bool> SetAsync(NotchyContext ctx, string entityId, bool on)
    {
        if (!HaDomains.Supported(entityId)) return false;
        try
        {
            var (domain, service) = HaDomains.ServiceFor(entityId, on);
            using var req = NewRequest(ctx, HttpMethod.Post, $"api/services/{domain}/{service}");
            req.Content = new StringContent(JsonSerializer.Serialize(new Dictionary<string, string> { ["entity_id"] = entityId }, HubJson.Default.DictionaryStringString),
                Encoding.UTF8, "application/json");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var res = await ctx.Http.SendAsync(req, cts.Token);
            if (!res.IsSuccessStatusCode) HubLog.Warn($"[ha] REST {domain}.{service} → HTTP {(int)res.StatusCode}");
            return res.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            HubLog.Warn($"[ha] REST call failed: {ex.GetType().Name}");
            return false;
        }
    }

    private static HttpRequestMessage NewRequest(NotchyContext ctx, HttpMethod method, string path)
    {
        var baseUri = HaModule.NormalizeUrl(ctx.Host.GetSetting(HaModule.UrlSetting, ""))
                      ?? throw new InvalidOperationException("Home Assistant URL not set");
        string token = ctx.Vault.Read(HaModule.ModuleKey, HaModule.TokenName)
                       ?? throw new InvalidOperationException("Home Assistant token not set");
        var req = new HttpRequestMessage(method, new Uri(baseUri, path));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }
}
