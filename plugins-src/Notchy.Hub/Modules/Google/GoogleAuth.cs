using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Notchy.Hub.Core;

namespace Notchy.Hub.Modules.Google;

internal enum GoogleAuthState { NoClient, SignedOut, SigningIn, SignedIn, Failed }

/// <summary>
/// One Google sign-in shared by Gmail and Calendar (installed-app flow: PKCE + loopback redirect to
/// http://127.0.0.1:&lt;random port&gt;/, RFC 8252). The OAuth client (a "Desktop app" client from the
/// user's own Google Cloud project) and the refresh token live in Credential Manager under
/// Notchy/google/…; the access token only in memory. Read-only scopes.
/// </summary>
internal sealed class GoogleAuth
{
    internal const string VaultModule = "google";
    private const string ClientIdName = "client_id", ClientSecretName = "client_secret", RefreshName = "refresh_token";
    internal const string Scopes = "https://www.googleapis.com/auth/gmail.readonly https://www.googleapis.com/auth/calendar.readonly";
    private const string AuthUrl = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);

    private static readonly object InstanceGate = new();
    private static GoogleAuth? _instance;

    /// <summary>The one instance for this Hub (Gmail and Calendar share it).</summary>
    public static GoogleAuth For(NotchyContext ctx)
    {
        lock (InstanceGate) return _instance is { } i && i._ctx == ctx ? i : _instance = new GoogleAuth(ctx);
    }

    private readonly NotchyContext _ctx;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private string? _accessToken;
    private DateTime _accessExpiresUtc;
    private CancellationTokenSource? _signIn;

    private GoogleAuth(NotchyContext ctx)
    {
        _ctx = ctx;
        State = !HasClient ? GoogleAuthState.NoClient : ctx.Vault.Has(VaultModule, RefreshName) ? GoogleAuthState.SignedIn : GoogleAuthState.SignedOut;
    }

    public GoogleAuthState State { get; private set; }
    public string? LastError { get; private set; }
    public event Action? Changed;

    public bool HasClient => _ctx.Vault.Has(VaultModule, ClientIdName) && _ctx.Vault.Has(VaultModule, ClientSecretName);
    public bool SignedIn => State == GoogleAuthState.SignedIn;

    private void Set(GoogleAuthState s, string? error = null)
    {
        State = s;
        LastError = error;
        Changed?.Invoke();
    }

    /// <summary>Saves the OAuth client from the setup window. A new client invalidates the old sign-in.</summary>
    public bool SaveClient(string clientId, string clientSecret)
    {
        bool ok = _ctx.Vault.Write(VaultModule, ClientIdName, clientId) && _ctx.Vault.Write(VaultModule, ClientSecretName, clientSecret);
        _ctx.Vault.Delete(VaultModule, RefreshName);
        _accessToken = null;
        Set(ok ? GoogleAuthState.SignedOut : GoogleAuthState.NoClient, ok ? null : "Não foi possível salvar o cliente OAuth.");
        return ok;
    }

    public void SignOut()
    {
        string? refresh = _ctx.Vault.Read(VaultModule, RefreshName);
        _ctx.Vault.Delete(VaultModule, RefreshName);
        _accessToken = null;
        Set(HasClient ? GoogleAuthState.SignedOut : GoogleAuthState.NoClient);
        HubLog.Info("[google] signed out");
        if (refresh != null)   // best effort: revoke at Google too
            _ = Task.Run(async () =>
            {
                try
                {
                    using var content = new FormUrlEncodedContent([new("token", refresh)]);
                    using var _ = await _ctx.Http.PostAsync("https://oauth2.googleapis.com/revoke", content);
                }
                catch { }
            });
    }

    // ---- sign-in (browser + loopback) ----

    public void StartSignIn()
    {
        if (State == GoogleAuthState.SigningIn || !HasClient) return;
        _signIn?.Dispose();
        _signIn = new CancellationTokenSource(SignInTimeout);
        _ = SignInAsync(_signIn.Token);
    }

    private async Task SignInAsync(CancellationToken ct)
    {
        Set(GoogleAuthState.SigningIn);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            string clientId = _ctx.Vault.Read(VaultModule, ClientIdName)!;
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            string redirect = $"http://127.0.0.1:{port}/";
            string verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
            string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            string state = Base64Url(RandomNumberGenerator.GetBytes(16));
            string url = AuthUrl + "?" + Query(
                ("client_id", clientId), ("redirect_uri", redirect), ("response_type", "code"), ("scope", Scopes),
                ("code_challenge", challenge), ("code_challenge_method", "S256"), ("state", state),
                ("access_type", "offline"), ("prompt", "consent"));
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            HubLog.Info($"[google] sign-in opened in the browser (loopback port {port})");

            var (code, error) = await WaitForRedirectAsync(listener, state, ct).ConfigureAwait(false);
            if (code == null) { Set(GoogleAuthState.Failed, error ?? "Login cancelado."); return; }

            using var doc = await PostTokenAsync(
            [
                new("code", code), new("client_id", clientId),
                new("client_secret", _ctx.Vault.Read(VaultModule, ClientSecretName)!),
                new("redirect_uri", redirect), new("grant_type", "authorization_code"), new("code_verifier", verifier),
            ], ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (!root.TryGetProperty("refresh_token", out var rt) || rt.GetString() is not { Length: > 0 } refresh)
            {
                Set(GoogleAuthState.Failed, "O Google não devolveu um refresh token.");
                return;
            }
            if (!_ctx.Vault.Write(VaultModule, RefreshName, refresh)) { Set(GoogleAuthState.Failed, "Não foi possível salvar o login."); return; }
            TakeAccess(root);
            HubLog.Info("[google] signed in");
            Set(GoogleAuthState.SignedIn);
        }
        catch (OperationCanceledException) { Set(GoogleAuthState.Failed, "Tempo esgotado (5 min)."); }
        catch (Exception ex)
        {
            HubLog.Warn($"[google] sign-in failed: {ex.Message}");
            Set(GoogleAuthState.Failed, "Falha no login: " + ex.Message);
        }
        finally { listener.Stop(); }
    }

    /// <summary>Answers the browser's redirect and returns the code (or Google's error).</summary>
    private static async Task<(string? Code, string? Error)> WaitForRedirectAsync(TcpListener listener, string state, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);   // "GET /?code=…&state=… HTTP/1.1"
            string target = line?.Split(' ') is { Length: >= 2 } parts ? parts[1] : "";
            var q = ParseQuery(target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "");
            bool isCallback = q.ContainsKey("code") || q.ContainsKey("error");
            string html = !isCallback ? "" :
                q.ContainsKey("code") && q.GetValueOrDefault("state") == state
                    ? "<h2>Notchy conectado ao Google.</h2><p>Pode fechar esta aba.</p>"
                    : "<h2>O login não foi concluído.</h2><p>Volte ao Notchy e tente de novo.</p>";
            byte[] body = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>Notchy</title><body style=\"font:16px system-ui;margin:40px\">{html}</body>");
            string head = isCallback
                ? $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"
                : "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
            if (isCallback) await stream.WriteAsync(body, ct).ConfigureAwait(false);
            if (!isCallback) continue;   // favicon and the like
            if (q.GetValueOrDefault("state") != state) return (null, "Resposta de login inválida.");
            if (q.TryGetValue("error", out var err)) return (null, err == "access_denied" ? "Acesso negado no Google." : "Google: " + err);
            return (q["code"], null);
        }
    }

    // ---- access tokens ----

    /// <summary>A valid access token, refreshed when needed. Null when signed out or the sign-in was revoked.</summary>
    public async Task<string?> GetAccessTokenAsync(CancellationToken ct)
    {
        if (_accessToken != null && DateTime.UtcNow < _accessExpiresUtc) return _accessToken;
        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_accessToken != null && DateTime.UtcNow < _accessExpiresUtc) return _accessToken;
            string? refresh = _ctx.Vault.Read(VaultModule, RefreshName);
            string? id = _ctx.Vault.Read(VaultModule, ClientIdName), secret = _ctx.Vault.Read(VaultModule, ClientSecretName);
            if (refresh == null || id == null || secret == null) return null;
            try
            {
                using var doc = await PostTokenAsync(
                [
                    new("refresh_token", refresh), new("client_id", id), new("client_secret", secret), new("grant_type", "refresh_token"),
                ], ct).ConfigureAwait(false);
                TakeAccess(doc.RootElement);
                if (State != GoogleAuthState.SignedIn) Set(GoogleAuthState.SignedIn);
                return _accessToken;
            }
            catch (GoogleTokenException ex) when (ex.Error is "invalid_grant" or "unauthorized_client" or "invalid_client")
            {
                // Revoked, expired (7 days while the consent screen is in "Testing"), or a new client.
                HubLog.Warn($"[google] refresh refused ({ex.Error}); sign in again");
                _ctx.Vault.Delete(VaultModule, RefreshName);
                _accessToken = null;
                Set(GoogleAuthState.SignedOut, "O login expirou. Entre de novo.");
                return null;
            }
        }
        finally { _refreshLock.Release(); }
    }

    /// <summary>Drops the cached access token (after a 401) so the next call refreshes it.</summary>
    public void InvalidateAccess() => _accessToken = null;

    private void TakeAccess(JsonElement root)
    {
        _accessToken = root.GetProperty("access_token").GetString();
        int seconds = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out int s) ? s : 3600;
        _accessExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, seconds - 120));
    }

    private async Task<JsonDocument> PostTokenAsync(KeyValuePair<string, string>[] form, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        using var resp = await _ctx.Http.PostAsync(TokenUrl, content, ct).ConfigureAwait(false);
        await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
        if (resp.IsSuccessStatusCode) return doc;
        string error = doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String ? err.GetString()! : $"HTTP {(int)resp.StatusCode}";
        doc.Dispose();
        throw new GoogleTokenException(error);
    }

    /// <summary>GET a Google API URL with the access token; one retry after a 401. Null when signed out.</summary>
    public async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            string? token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
            if (token == null) return null;
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var resp = await _ctx.Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) { InvalidateAccess(); continue; }
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"Google API HTTP {(int)resp.StatusCode}", null, resp.StatusCode);
            await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
        }
        return null;
    }

    // ---- helpers ----

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Query(params (string K, string V)[] parts)
        => string.Join("&", parts.Select(p => Uri.EscapeDataString(p.K) + "=" + Uri.EscapeDataString(p.V)));

    internal static Dictionary<string, string> ParseQuery(string q)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string k = Uri.UnescapeDataString((eq < 0 ? part : part[..eq]).Replace('+', ' '));
            string v = eq < 0 ? "" : Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            d[k] = v;
        }
        return d;
    }

    private sealed class GoogleTokenException(string error) : Exception("token endpoint: " + error)
    {
        public string Error { get; } = error;
    }
}
