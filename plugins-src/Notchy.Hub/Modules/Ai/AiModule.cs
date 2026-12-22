using System.Text;
using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using Notchy.Hub.Modules.Clipboard;
using Notchy.Hub.Modules.Screenshot;
using SkiaSharp;

namespace Notchy.Hub.Modules.Ai;

/// <summary>
/// Ask an AI from the island. Ctrl+Alt+P (or "Perguntar") opens the question box; the answer
/// streams into the detail page. Files dropped on the island, the clipboard, the newest screenshot
/// and e-mails (from the Gmail page) can go along with the question. The last 20 exchanges are kept
/// encrypted on disk, and nothing is sent until the user asks. No timer, no polling.
/// </summary>
internal sealed class AiModule : INotchyModule
{
    internal const string ModuleKey = "ai";
    internal const string WidgetId = "dev.notchy.hub." + ModuleKey;
    private const int MaxFiles = 5, MaxTurns = 20;

    private readonly NotchyContext _ctx;
    private readonly Lazy<HttpClient> _http;
    private readonly IAiProvider[] _providers;
    private readonly GlobalHotkey _hotkey;
    private readonly AiHistory _history;
    private readonly object _gate = new();
    private readonly List<AiTurn> _turns = [];
    private readonly List<AiAttachment> _files = [];
    private readonly StringBuilder _answer = new();
    private readonly Dictionary<string, string[]> _models = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loading = new(StringComparer.Ordinal);
    private CancellationTokenSource? _run;
    private string _question = "", _status = "";
    private bool _failed;
    private int _version;
    private long _lastDraw;
    private volatile bool _disposed;

    public AiModule(NotchyContext ctx) : this(ctx, null) { }

    /// <summary>Tests pass their own providers.</summary>
    internal AiModule(NotchyContext ctx, IAiProvider[]? providers)
    {
        _ctx = ctx;
        // Its own client: the shared one gives up after 30 s, and a local model may take longer to load.
        _http = new(() => new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        }) { Timeout = Timeout.InfiniteTimeSpan });
        HttpClient Http() => _http.Value;
        _providers = providers ??
        [
            new ClaudeCliProvider(Path.Combine(ctx.DataDir, "ai")),
            new ClaudeApiProvider(Http, ctx.Vault),
            new OpenAiCompatibleProvider("ollama", "Ollama (neste PC)", "http://127.0.0.1:11434/v1", null,
                "O Ollama não está aberto ou não tem nenhum modelo.", Http, ctx.Vault),
            new OpenAiCompatibleProvider("muse", "Muse (Meta)", "https://api.meta.ai/v1", "meta",
                "Não consegui falar com a API da Meta.", Http, ctx.Vault),
        ];
        _history = new AiHistory(Path.Combine(ctx.DataDir, "ai"));
        _turns.AddRange(_history.Load());
        if (_turns.Count > 0) { _question = _turns[^2].Text; _answer.Append(_turns[^1].Text); }
        _hotkey = new GlobalHotkey(GlobalHotkey.Ctrl | GlobalHotkey.Alt, 'P', OpenPrompt);
        if (!_hotkey.Registered) HubLog.Warn("[ai] Ctrl+Alt+P is taken by another program");
        ctx.AskAi = AskAbout;
    }

    public string Key => ModuleKey;
    public TimeSpan PollInterval => TimeSpan.Zero;
    public bool IsConfigured => true;
    public IAutoWidthWidget CreateWidget() => new Widget(this);
    public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;

    internal bool Busy { get { lock (_gate) return _run != null; } }
    internal string Answer { get { lock (_gate) return _answer.ToString(); } }
    internal string Status { get { lock (_gate) return _status; } }

    // ---- provider and model ----

    private IAiProvider Provider
    {
        get
        {
            string id = _ctx.Host.GetSetting("ai.provider", _providers[0].Id);
            return _providers.FirstOrDefault(p => p.Id == id) ?? _providers[0];
        }
    }

    /// <summary>The chosen model, or the provider's first. "" while the list is unknown.</summary>
    private string Model(IAiProvider p)
    {
        string[]? known;
        lock (_gate) _models.TryGetValue(p.Id, out known);
        if (known == null) { LoadModels(p); known = []; }
        string saved = _ctx.Host.GetSetting("ai.model." + p.Id, "");
        return known.Length == 0 || known.Contains(saved) ? saved : known[0];
    }

    private void LoadModels(IAiProvider p)
    {
        lock (_gate) if (!_loading.Add(p.Id)) return;
        _ = Task.Run(async () =>
        {
            var list = await p.ModelsAsync(CancellationToken.None);
            lock (_gate) { _models[p.Id] = list; _loading.Remove(p.Id); }   // empty = not available; asked again with the next question
            Redraw();
        });
    }

    /// <summary>Drops an empty model list so it is asked for again. Call under the lock.</summary>
    private void Forget(IAiProvider p)
    {
        if (_models.TryGetValue(p.Id, out var list) && list.Length == 0) _models.Remove(p.Id);
    }

    private bool ModelsKnown(IAiProvider p) { lock (_gate) return _models.ContainsKey(p.Id); }

    private void NextProvider()
    {
        if (Busy) return;
        int i = Array.IndexOf(_providers, Provider);
        var next = _providers[(i + 1) % _providers.Length];
        _ctx.Host.SetSetting("ai.provider", next.Id);
        lock (_gate) { Forget(next); _status = ""; _failed = false; }
        Redraw();
    }

    private void NextModel()
    {
        var p = Provider;
        string[]? known;
        lock (_gate) _models.TryGetValue(p.Id, out known);
        if (Busy || known is not { Length: > 1 }) return;
        _ctx.Host.SetSetting("ai.model." + p.Id, known[(Array.IndexOf(known, Model(p)) + 1) % known.Length]);
        Redraw();
    }

    private void OpenKey()
    {
        if (Provider is not { KeyModule: { } module } p) return;
        string where = module == "anthropic" ? "platform.claude.com → API Keys (cobrança por uso)" : "dev.meta.ai → API keys (cobrança por uso)";
        CredentialWindow.Show(_ctx, module, AiPrompt.KeyName, "Chave de API: " + p.Name, where, saved =>
        {
            if (!saved) return;
            lock (_gate) { Forget(p); _status = "Chave salva"; _failed = false; }
            Redraw();
        });
    }

    // ---- attachments ----

    private void Attach(Func<AiAttachment?> read, string nothing)
        => _ = Task.Run(() =>
        {
            string status = "";
            bool failed = false;
            try
            {
                var a = read();
                if (a == null) (status, failed) = (nothing, true);
                else lock (_gate)
                    {
                        if (_files.Count >= MaxFiles) (status, failed) = ($"No máximo {MaxFiles} anexos.", true);
                        else _files.Add(a);
                    }
            }
            catch (AiException ex) { (status, failed) = (ex.Message, true); }
            catch (Exception ex)
            {
                HubLog.Warn($"[ai] attach: {ex.GetType().Name}");
                (status, failed) = ("Não consegui anexar.", true);
            }
            lock (_gate) if (_run == null) { _status = status; _failed = failed; }
            Redraw();
        });

    internal void AttachFiles(string[] paths)
    {
        foreach (string path in paths.Take(MaxFiles)) Attach(() => AiAttachment.FromFile(path), "");
    }

    private void AttachClipboard() => Attach(() =>
    {
        var c = ClipboardListener.ReadNow();
        if (c?.Text != null) return AiAttachment.FromText("Área de transferência", c.Text);
        using var image = c?.Image;
        return image != null ? AiAttachment.FromImage("Imagem copiada", image) : null;
    }, "Nada de texto ou imagem para colar.");

    private void AttachScreenshot() => Attach(() =>
    {
        var dir = new DirectoryInfo(ScreenCapture.ScreenshotsFolder());
        var newest = !dir.Exists ? null : dir.EnumerateFiles()
            .Where(f => f.Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg")
            .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
        return newest == null ? null : AiAttachment.FromFile(newest.FullName);
    }, "Nenhuma captura de tela na pasta.");

    // ---- asking ----

    internal void OpenPrompt()
    {
        if (Busy) { _ctx.Host.OpenDetailPage(WidgetId); return; }
        int files;
        lock (_gate) files = _files.Count;
        TextPromptWindow.Show(_ctx.Host, "Perguntar · " + Provider.Name,
            files > 0 ? $"Vai junto: {files} anexo(s)" : "Enter envia, Esc fecha, Ctrl+V cola", "Escreva a pergunta", "Perguntar",
            Ask, maxLength: 8000);
    }

    /// <summary>Another module asks about something of its own (an e-mail). Starts a new conversation.</summary>
    private void AskAbout(string question, string name, string text)
    {
        if (Busy) return;
        Clear();
        lock (_gate) _files.Add(AiAttachment.FromText(name, text));
        Ask(question);
    }

    internal void Ask(string question)
    {
        var p = Provider;
        AiTurn turn;
        AiTurn[] turns;
        var run = new CancellationTokenSource();
        lock (_gate)
        {
            if (_run != null || _disposed) return;
            if (!p.AcceptsPdf && _files.Concat(_turns.SelectMany(t => t.Files)).Any(f => f.Kind == AiAttachmentKind.Pdf))
            {
                _status = p.Name + " não lê PDF. Troque para o Claude."; _failed = true;
                _version++;
                goto show;
            }
            _run = run;
            turn = new AiTurn(true, question, _files.ToArray());
            turns = [.. _turns, turn];
            _question = question;
            _answer.Clear();
            _status = "Pensando…"; _failed = false;
            _version++;
        }
        _ = Task.Run(() => RunAsync(p, turn, turns, run));
    show:
        _ctx.Host.OpenDetailPage(WidgetId);
        Redraw();
    }

    private async Task RunAsync(IAiProvider p, AiTurn turn, AiTurn[] turns, CancellationTokenSource run)
    {
        string status;
        bool failed = false, keep = false;
        try
        {
            string model = Model(p);
            if (model.Length == 0)
            {
                var list = await p.ModelsAsync(run.Token);
                lock (_gate) if (list.Length > 0) _models[p.Id] = list;
                model = Model(p);
            }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long first = -1;
            var result = await p.StreamAsync(new AiRequest(model, turns), text =>
            {
                if (text.Length == 0) return;
                if (first < 0) first = clock.ElapsedMilliseconds;
                lock (_gate) { _answer.Append(text); _status = "Respondendo…"; _version++; }
                long now = Environment.TickCount64;
                if (now - Interlocked.Read(ref _lastDraw) < 60) return;   // ~16 redraws a second is plenty
                Interlocked.Exchange(ref _lastDraw, now);
                Redraw();
            }, run.Token);
            HubLog.Info($"[ai] {p.Id}: first text {first} ms, done {clock.ElapsedMilliseconds} ms");
            keep = Answer.Length > 0;
            status = result.Note ?? (keep ? $"{result.InputTokens + result.OutputTokens:N0} tokens" : "Resposta vazia.");
            failed = result.Note != null || !keep;
        }
        catch (OperationCanceledException) { status = "Interrompido"; }
        catch (AiException ex) { (status, failed) = (ex.Message, true); }
        catch (HttpRequestException) { (status, failed) = ("Sem conexão com " + p.Name + ".", true); }
        catch (Exception ex)
        {
            HubLog.Error($"[ai] {p.Id}", ex);
            (status, failed) = ("Algo deu errado. Tente de novo.", true);
        }
        lock (_gate)
        {
            if (ReferenceEquals(_run, run))
            {
                _run = null;
                _status = status;
                _failed = failed;
                if (keep)
                {
                    _turns.Add(turn);
                    _turns.Add(new AiTurn(false, _answer.ToString(), []));
                    while (_turns.Count > MaxTurns * 2) _turns.RemoveRange(0, 2);
                    _files.Clear();
                }
                _version++;
            }
        }
        AiTurn[]? save = null;
        if (keep) lock (_gate) save = _turns.ToArray();
        if (save != null) _history.Save(save);
        run.Dispose();
        Redraw();
    }

    private void Stop()
    {
        lock (_gate) _run?.Cancel();
    }

    private void Clear()
    {
        lock (_gate)
        {
            if (_run != null) return;
            _turns.Clear();
            _files.Clear();
            _answer.Clear();
            _question = _status = "";
            _failed = false;
            _version++;
        }
        _history.Save([]);
        Redraw();
    }

    /// <summary>Creates a task: the question as title, the answer as description.</summary>
    private void SendToTodoist()
    {
        if (_ctx.AddTask is not { } add) return;
        string title, answer;
        lock (_gate)
        {
            if (_run != null || _answer.Length == 0) return;
            (title, answer) = (_question, _answer.ToString());
            _status = "Enviando ao Todoist…"; _failed = false;
        }
        Redraw();
        _ = Task.Run(async () =>
        {
            bool ok = await add(title, answer);
            lock (_gate) if (_run == null) { _status = ok ? "Tarefa criada na Entrada do Todoist" : "Não consegui criar a tarefa no Todoist."; _failed = !ok; }
            Redraw();
        });
    }

    private void Redraw()
    {
        if (_disposed) return;
        _ctx.Host.InvalidateDetailPageSize();
        _ctx.Host.RequestRedraw();
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_ctx.AskAi == AskAbout) _ctx.AskAi = null;
        Stop();
        _hotkey.Dispose();
        if (_http.IsValueCreated) _http.Value.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>Word wrap; keeps the text's own line breaks and splits words longer than a line.</summary>
    internal static List<string> Wrap(string text, SKPaint paint, float width)
    {
        var lines = new List<string>();
        foreach (string raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            string rest = raw.TrimEnd().Replace("\t", "    ");
            if (rest.Length == 0) { if (lines.Count > 0) lines.Add(""); continue; }
            while (rest.Length > 0)
            {
                int fit = Math.Max(1, (int)paint.BreakText(rest, width));
                if (fit >= rest.Length) { lines.Add(rest); break; }
                int cut = rest.LastIndexOf(' ', fit);
                if (cut <= 0)
                {
                    cut = fit;
                    if (char.IsHighSurrogate(rest[cut - 1])) cut = cut > 1 ? cut - 1 : 2;
                }
                lines.Add(rest[..cut].TrimEnd());
                rest = rest[cut..].TrimStart();
            }
        }
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    // ---- collapsed pill ----

    private sealed class Widget(AiModule m) : IAutoWidthWidget
    {
        private const float IconW = 14f;
        private IPluginHost? _host;

        public string Id => WidgetId;
        public string DisplayName => "Perguntar à IA";
        public IDetailPage? DetailPage { get; } = new Detail(m);
        public bool WidthVaries => false;
        public bool AcceptsFileDropWhenCollapsed => true;
        public Box? Layout(float availableHeight) => WidgetKit.Row(WidgetKit.Icon(IconW));

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            var c = WidgetKit.ContentRect(rect);
            float cx = c.Left + IconW / 2, cy = c.MidY + frame.TextOffsetY;
            var color = (m.Busy ? Ui.Accent : frame.Theme.TextColor).WithAlpha(frame.Alpha);
            using var p = new SKPaint { IsAntialias = true, Color = color };
            Spark(canvas, p, cx - 1f, cy + 0.5f, 6f);   // a generic spark, no brand logo
            Spark(canvas, p, cx + 5f, cy - 4.5f, 2.6f);
        }

        private static void Spark(SKCanvas canvas, SKPaint p, float x, float y, float r)
        {
            using var path = new SKPath();
            path.MoveTo(x, y - r);
            path.QuadTo(x, y, x + r, y);
            path.QuadTo(x, y, x, y + r);
            path.QuadTo(x, y, x - r, y);
            path.QuadTo(x, y, x, y - r);
            canvas.DrawPath(path, p);
        }

        public WidgetHit HitTest(float x, float y, SKRect rect)
            => x >= 0 && x <= rect.Width && y >= 0 && y <= rect.Height ? new WidgetHit("detail") : WidgetHit.None;

        public void OnLeftClick(string? action, float x, float y)
        {
            if (action == "detail") _host?.ToggleDetailPage(WidgetId);
        }

        public void OnRightClick() { }
        public void OnActivate(IPluginHost host) => _host = host;
        public void OnDeactivate() => _host = null;
    }

    // ---- expanded page ----

    private sealed class Detail(AiModule m) : IDetailPage
    {
        private const float LayoutW = 420f, PadX = 14f, LineH = 17f, TextSize = 12.5f, FootH = 58f;
        private const int Visible = 14;
        private static readonly SKRect ProviderBtn = new(PadX, 12, PadX + 144, 34);
        private static readonly SKRect ModelBtn = new(PadX + 150, 12, PadX + 302, 34);
        private static readonly SKRect KeyBtn = new(LayoutW - PadX - 60, 12, LayoutW - PadX, 34);
        private static readonly string[] Buttons = ["ask", "paste", "shot", "copy", "todoist", "new"];

        private List<string> _lines = [];
        private int _wrapped = -1, _scroll;
        private bool _dragging;

        // One consistent picture of the module for measuring, drawing and hit-testing.
        private (string Question, string Status, bool Failed, bool Busy, string Files, bool HasAnswer) Read()
        {
            lock (m._gate)
            {
                if (_wrapped != m._version)
                {
                    bool fresh = m._answer.Length == 0;
                    using var paint = Ui.TextPaint(TextSize, SKColors.White);
                    _lines = Wrap(m._answer.ToString(), paint, LayoutW - 2 * PadX - 6f);
                    _wrapped = m._version;
                    if (fresh) _scroll = 0;
                }
                return (m._question, m._status, m._failed, m._run != null, string.Join(", ", m._files.Select(f => f.Name)), m._answer.Length > 0);
            }
        }

        private static float TextTop(string question, string files) => 46f + (files.Length > 0 ? 20f : 0f) + (question.Length > 0 ? 20f : 0f);

        private float LayoutH()
        {
            var s = Read();
            return TextTop(s.Question, s.Files) + Math.Clamp(_lines.Count, 1, Visible) * LineH + FootH;
        }

        public float MeasureWidth() => LayoutW;
        public float MeasureHeight() => LayoutH();
        public bool WantsWheel => true;

        // Stay open while the answer arrives; leave time to read it afterwards.
        public TimeSpan AutoCollapseDelay => m.Busy ? TimeSpan.FromSeconds(-1) : _lines.Count > 0 ? TimeSpan.FromSeconds(10) : TimeSpan.Zero;

        private static float Scale(SKRect rect, float h) => Math.Min(Math.Min(rect.Width / LayoutW, rect.Height / h), 1f);

        private static SKRect ButtonRect(int i, float h)
        {
            const float gap = 5f, first = 76f, w = (LayoutW - 2 * PadX - first - 5 * gap) / 5f;
            float x = i == 0 ? PadX : PadX + first + gap + (i - 1) * (w + gap);
            return new SKRect(x, h - 34, x + (i == 0 ? first : w), h - 11);
        }

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            float h = LayoutH(), scale = Scale(rect, h);
            canvas.Save();
            canvas.Translate(rect.MidX, rect.MidY);
            canvas.Scale(scale);
            canvas.Translate(-LayoutW * 0.5f, -h * 0.5f);
            try { DrawContent(canvas, frame, h); }
            finally { canvas.Restore(); }
        }

        private void DrawContent(SKCanvas canvas, WidgetFrame frame, float h)
        {
            var s = Read();
            var p = m.Provider;
            string model = m.Model(p);
            byte a = frame.Alpha;
            var text = frame.Theme.TextColor;
            var sub = frame.Theme.SubTextColor;

            Button(canvas, ProviderBtn, p.Name, frame, !s.Busy);
            Button(canvas, ModelBtn, model.Length > 0 ? model : m.ModelsKnown(p) ? "sem modelo" : "…", frame, !s.Busy);
            if (p.KeyModule != null) Button(canvas, KeyBtn, "Chave", frame, !s.Busy);

            using var small = Ui.TextPaint(11.5f, sub.WithAlpha(a));
            using var body = Ui.TextPaint(TextSize, text.WithAlpha(a));
            float y = 58f;
            if (s.Files.Length > 0)
            {
                using var file = Ui.TextPaint(11.5f, Ui.Accent.WithAlpha(a));
                canvas.DrawText(Ui.Ellipsize("Anexos: " + s.Files, file, LayoutW - 2 * PadX - 50f), PadX, y, file);
                using var remove = Ui.TextPaint(11.5f, sub.WithAlpha(a), align: SKTextAlign.Right);
                if (!s.Busy) canvas.DrawText("Tirar", LayoutW - PadX, y, remove);
                y += 20f;
            }
            if (s.Question.Length > 0)
                canvas.DrawText(Ui.Ellipsize(s.Question, small, LayoutW - 2 * PadX), PadX, y, small);

            float top = TextTop(s.Question, s.Files);
            _scroll = Math.Clamp(_scroll, 0, Math.Max(0, _lines.Count - Visible));
            if (_dragging) canvas.DrawText("Solte para perguntar sobre o arquivo.", PadX, top + 13f, body);
            else if (_lines.Count == 0)
                canvas.DrawText(s.Busy ? "…" : "Pergunte algo, ou solte um arquivo aqui. Atalho: Ctrl+Alt+P", PadX, top + 13f, small);
            else
                for (int i = 0; i < Visible && _scroll + i < _lines.Count; i++)
                    canvas.DrawText(_lines[_scroll + i], PadX, top + 13f + i * LineH, body);

            if (_lines.Count > Visible)
            {
                float trackH = Visible * LineH, thumbH = Math.Max(18f, trackH * Visible / _lines.Count);
                float ty = top + (trackH - thumbH) * _scroll / (_lines.Count - Visible);
                using var bar = new SKPaint { IsAntialias = true, Color = text.WithAlpha((byte)(a * 0.25f)) };
                canvas.DrawRoundRect(new SKRect(LayoutW - 6f, ty, LayoutW - 3f, ty + thumbH), 1.5f, 1.5f, bar);
            }

            using var foot = Ui.TextPaint(11f, (s.Failed ? Ui.Warn : sub).WithAlpha(a));
            canvas.DrawText(Ui.Ellipsize(s.Status, foot, LayoutW - 2 * PadX), PadX, h - 42f, foot);
            for (int i = 0; i < Buttons.Length; i++)
                Button(canvas, ButtonRect(i, h), Label(Buttons[i], s.Busy), frame, Enabled(Buttons[i], s.Busy, s.HasAnswer), primary: i == 0);
        }

        private static string Label(string id, bool busy) => id switch
        {
            "ask" => busy ? "Parar" : "Perguntar",
            "paste" => "Colar",
            "shot" => "Captura",
            "copy" => "Copiar",
            "todoist" => "Todoist",
            _ => "Nova",
        };

        private bool Enabled(string id, bool busy, bool hasAnswer) => id switch
        {
            "ask" => true,
            "copy" => hasAnswer,
            "todoist" => !busy && hasAnswer && m._ctx.AddTask != null,
            "new" => !busy && hasAnswer,
            _ => !busy,
        };

        private static void Button(SKCanvas canvas, SKRect r, string label, WidgetFrame frame, bool enabled, bool primary = false)
        {
            byte a = (byte)(frame.Alpha * (enabled ? 1f : 0.4f));
            using var bg = new SKPaint { IsAntialias = true, Color = (primary ? Ui.Accent : frame.Theme.TextColor).WithAlpha((byte)(a * (primary ? 0.30f : 0.12f))) };
            using var fg = Ui.TextPaint(11.5f, frame.Theme.TextColor.WithAlpha(a), TextWeight.SemiBold, SKTextAlign.Center);
            canvas.DrawRoundRect(r, 6f, 6f, bg);
            canvas.DrawText(Ui.Ellipsize(label, fg, r.Width - 10f), r.MidX, r.MidY + 4f, fg);
        }

        public WidgetHit HitTest(float x, float y, SKRect rect)
        {
            var s = Read();
            float h = LayoutH(), scale = Scale(rect, h);
            if (scale <= 0f) return WidgetHit.None;
            float lx = (x - rect.Width * 0.5f) / scale + LayoutW * 0.5f;
            float ly = (y - rect.Height * 0.5f) / scale + h * 0.5f;
            for (int i = 0; i < Buttons.Length; i++)
                if (ButtonRect(i, h).Contains(lx, ly))
                    return Enabled(Buttons[i], s.Busy, s.HasAnswer) ? new WidgetHit(Buttons[i]) : WidgetHit.None;
            if (s.Busy) return WidgetHit.None;
            if (ProviderBtn.Contains(lx, ly)) return new WidgetHit("provider");
            if (ModelBtn.Contains(lx, ly)) return new WidgetHit("model");
            if (KeyBtn.Contains(lx, ly) && m.Provider.KeyModule != null) return new WidgetHit("key");
            if (s.Files.Length > 0 && new SKRect(LayoutW - PadX - 44, 44, LayoutW - PadX, 64).Contains(lx, ly)) return new WidgetHit("unattach");
            return WidgetHit.None;
        }

        public void OnAction(string? action, float x, float y)
        {
            switch (action)
            {
                case "ask": if (m.Busy) m.Stop(); else m.OpenPrompt(); break;
                case "paste": m.AttachClipboard(); break;
                case "shot": m.AttachScreenshot(); break;
                case "copy": ClipboardWriter.SetText(m.Answer); break;
                case "todoist": m.SendToTodoist(); break;
                case "new": m.Clear(); break;
                case "provider": m.NextProvider(); break;
                case "model": m.NextModel(); break;
                case "key": m.OpenKey(); break;
                case "unattach": lock (m._gate) m._files.Clear(); m.Redraw(); break;
            }
        }

        public void OnWheel(int delta, float x, float y)
        {
            _scroll += delta > 0 ? -2 : 2;
            m._ctx.Host.RequestRedraw();
        }

        public bool OnFilesDragEnter(int count)
        {
            if (m.Busy) return false;
            _dragging = true;
            m._ctx.Host.RequestRedraw();
            return true;
        }

        public void OnFilesDragLeave() { _dragging = false; m._ctx.Host.RequestRedraw(); }

        public void OnFilesDrop(string[] paths)
        {
            _dragging = false;
            m.AttachFiles(paths);
        }
    }
}
