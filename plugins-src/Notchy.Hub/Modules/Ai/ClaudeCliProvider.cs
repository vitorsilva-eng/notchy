using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Notchy.Hub.Core;

namespace Notchy.Hub.Modules.Ai;

/// <summary>
/// Claude through the "claude" command the user is already signed in to, so questions count
/// against their plan instead of an API key. One short-lived process per answer, nothing at idle.
/// It runs as a plain chat: no tools, no MCP servers, no project settings, no saved session. The
/// question goes through stdin, never the command line.
/// </summary>
internal sealed class ClaudeCliProvider(string workDir, string? exePath = null) : IAiProvider
{
    private static readonly TimeSpan Silence = TimeSpan.FromMinutes(2);

    public string Id => "claude-cli";
    public string Name => "Claude (assinatura)";
    public string? KeyModule => null;
    public bool AcceptsPdf => true;
    public Task<string[]> ModelsAsync(CancellationToken ct) => Task.FromResult(new[] { "haiku", "sonnet", "opus" });

    public async Task<AiResult> StreamAsync(AiRequest request, Action<string> onText, CancellationToken ct)
    {
        string exe = exePath ?? Find() ?? throw new AiException("Não achei o comando \"claude\" neste PC. Instale o Claude Code ou troque de provedor.");
        Directory.CreateDirectory(workDir);
        using var p = new Process { StartInfo = StartInfo(exe, request.Model) };
        try { p.Start(); }
        catch (Win32Exception) { throw new AiException("Não consegui abrir o comando \"claude\"."); }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var kill = limit.Token.Register(() => Kill(p));
        limit.CancelAfter(Silence);
        try
        {
            var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await p.StandardInput.BaseStream.WriteAsync(InputLine(request.Turns), limit.Token);
                p.StandardInput.Close();
            }
            catch (IOException) { }   // it exited early; the output below says why

            AiResult? result = null;
            string? failure = null;
            bool streamed = false;
            while (await p.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                limit.CancelAfter(Silence);
                if (line.Length == 0 || line[0] != '{') continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string? type = root.TryGetProperty("type", out var ty) ? ty.GetString() : null;
                if (type == "stream_event")
                {
                    var ev = root.GetProperty("event");
                    if (ev.GetProperty("type").GetString() == "content_block_delta"
                        && ev.GetProperty("delta") is var d && d.GetProperty("type").GetString() == "text_delta")
                    {
                        streamed = true;
                        onText(d.GetProperty("text").GetString() ?? "");
                    }
                }
                else if (type == "result")
                {
                    string text = root.TryGetProperty("result", out var rt) && rt.ValueKind == JsonValueKind.String ? rt.GetString()! : "";
                    if (root.TryGetProperty("is_error", out var err) && err.ValueKind == JsonValueKind.True) failure = text;
                    else
                    {
                        if (!streamed) onText(text);
                        long input = 0, output = 0;
                        if (root.TryGetProperty("usage", out var u))
                        {
                            input = AiHttp.Long(u, "input_tokens") + AiHttp.Long(u, "cache_read_input_tokens") + AiHttp.Long(u, "cache_creation_input_tokens");
                            output = AiHttp.Long(u, "output_tokens");
                        }
                        result = new AiResult(input, output, null);
                    }
                }
            }
            if (result != null) return result;
            await p.WaitForExitAsync(limit.Token);
            string errors = await stderr;
            HubLog.Warn($"[ai] claude exited with {p.ExitCode}");
            throw new AiException(Explain(failure is { Length: > 0 } ? failure : errors));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException && limit.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw new AiException("O Claude demorou demais para responder.");
        }
        finally { Kill(p); }
    }

    private static string Explain(string text)
    {
        text = text.Trim();
        if (text.Contains("/login", StringComparison.OrdinalIgnoreCase) || text.Contains("authenticat", StringComparison.OrdinalIgnoreCase))
            return "O comando \"claude\" não está conectado. Num terminal, rode: claude auth login";
        if (text.Length == 0) return "O comando \"claude\" terminou sem responder.";
        return "Claude: " + (text.Length > 200 ? text[..200] + "…" : text);
    }

    private ProcessStartInfo StartInfo(string exe, string model)
    {
        var si = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workDir,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string a in new[]
        {
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
            "--tools", "", "--strict-mcp-config", "--safe-mode", "--no-session-persistence",
            "--system-prompt", AiPrompt.System, "--model", model,
        }) si.ArgumentList.Add(a);
        // The point of this provider is the plan: a stray key would silently bill the API instead.
        si.Environment.Remove("ANTHROPIC_API_KEY");
        si.Environment.Remove("ANTHROPIC_AUTH_TOKEN");
        return si;
    }

    /// <summary>One user message. Earlier turns go in front as a transcript, since no session is kept.</summary>
    internal static byte[] InputLine(IReadOnlyList<AiTurn> turns)
    {
        var last = turns[^1];
        string text = last.Text;
        if (turns.Count > 1)
        {
            var sb = new StringBuilder("<conversation_so_far>\n");
            foreach (var t in turns.Take(turns.Count - 1)) sb.Append(t.FromUser ? "User: " : "You: ").Append(t.Text).Append('\n');
            text = sb.Append("</conversation_so_far>\n\n").Append(last.Text).ToString();
        }
        var files = turns.SelectMany(t => t.Files).ToArray();
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("type", "user");
            w.WritePropertyName("message");
            ClaudeApiProvider.WriteTurn(w, new AiTurn(true, text, files));
            w.WriteEndObject();
        }
        buffer.WriteByte((byte)'\n');
        return buffer.ToArray();
    }

    /// <summary>The real claude.exe: native install, npm's package, or PATH. Never the .cmd shim (it would go through cmd.exe).</summary>
    internal static string? Find()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
        var candidates = new List<string>
        {
            Path.Combine(home, ".local", "bin", "claude.exe"),
            Path.Combine(npm, "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe"),
        };
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Path.IsPathFullyQualified(dir)) candidates.Add(Path.Combine(dir, "claude.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    private static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }
}
