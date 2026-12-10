using System.Globalization;
using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using Notchy.Hub.Modules.HomeAssistant;
using SkiaSharp;

namespace Notchy.Hub.Modules.Focus;

/// <summary>
/// Pomodoro-style focus timer. Idle it is a small clock glyph; running, the pill shows the time
/// left. A one-second timer exists only while a phase runs (no per-frame work). Focus ends → a host
/// reminder and the break starts; break ends → reminder and stop. The running phase is kept in the
/// settings, so a restart resumes it. Optionally Home Assistant switches something on (or runs a
/// scene/script) when focus starts, and off (or another scene/script) when it ends. Finished and abandoned focus sessions go to %LOCALAPPDATA%\Notchy\hub\focus.csv.
/// </summary>
internal sealed class FocusModule : INotchyModule
{
    internal const string ModuleKey = "focus";
    internal const string WidgetId = "dev.notchy.hub." + ModuleKey;
    internal const string SceneStartSetting = "focus.scene.start";
    internal const string SceneEndSetting = "focus.scene.end";
    private const string PhaseSetting = "focus.phase", EndsSetting = "focus.endsUtc", PausedSetting = "focus.pausedSec",
        StartedSetting = "focus.startedUtc", FocusMinSetting = "focus.focusMin", BreakMinSetting = "focus.breakMin";

    internal enum Phase { Idle, Focus, Break }

    private readonly NotchyContext _ctx;
    private readonly object _gate = new();
    private readonly string _logPath;
    private Timer? _tick;
    private Phase _phase;
    private DateTime _endsUtc;          // valid while running
    private TimeSpan? _pausedLeft;      // set while paused
    private DateTime _startedUtc;       // start of the current focus session (for the log)
    private int _focusMin, _breakMin;
    private volatile bool _disposed;
    private (int Sessions, int Minutes) _today;

    public FocusModule(NotchyContext ctx)
    {
        _ctx = ctx;
        _logPath = Path.Combine(ctx.DataDir, "focus.csv");
        _focusMin = Math.Clamp(int.TryParse(ctx.Host.GetSetting(FocusMinSetting, "25"), out var f) ? f : 25, 5, 180);
        _breakMin = Math.Clamp(int.TryParse(ctx.Host.GetSetting(BreakMinSetting, "5"), out var b) ? b : 5, 1, 60);
        Restore();
        _today = ReadToday();
    }

    public string Key => ModuleKey;
    public TimeSpan PollInterval => TimeSpan.Zero;
    public bool IsConfigured => true;
    public IAutoWidthWidget CreateWidget() => new Widget(this);
    public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;

    internal NotchyContext Context => _ctx;

    // ---- state ----

    private bool Running => _phase != Phase.Idle && _pausedLeft == null;

    private TimeSpan Left()
    {
        lock (_gate)
        {
            if (_phase == Phase.Idle) return TimeSpan.FromMinutes(_focusMin);
            if (_pausedLeft is { } p) return p;
            var left = _endsUtc - DateTime.UtcNow;
            return left < TimeSpan.Zero ? TimeSpan.Zero : left;
        }
    }

    private TimeSpan PhaseLength => TimeSpan.FromMinutes(_phase == Phase.Break ? _breakMin : _focusMin);

    private static string Clock(TimeSpan t)
    {
        int total = (int)Math.Ceiling(t.TotalSeconds);
        return total >= 3600
            ? $"{total / 3600}:{total / 60 % 60:00}:{total % 60:00}"
            : $"{total / 60:00}:{total % 60:00}";
    }

    private void Restore()
    {
        var host = _ctx.Host;
        if (!Enum.TryParse(host.GetSetting(PhaseSetting, "Idle"), out Phase phase) || phase == Phase.Idle) return;
        _phase = phase;
        _startedUtc = ParseTicks(host.GetSetting(StartedSetting, "")) ?? DateTime.UtcNow;
        if (double.TryParse(host.GetSetting(PausedSetting, ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) && sec > 0)
            _pausedLeft = TimeSpan.FromSeconds(sec);
        else
            _endsUtc = ParseTicks(host.GetSetting(EndsSetting, "")) ?? DateTime.UtcNow;
        HubLog.Info($"[focus] resumed {phase}{(_pausedLeft != null ? " (paused)" : "")}");
        EnsureTicking();   // an already-expired phase finishes on the first tick
    }

    private static DateTime? ParseTicks(string s)
        => long.TryParse(s, out long t) && t > 0 ? new DateTime(t, DateTimeKind.Utc) : null;

    private void Save()
    {
        var host = _ctx.Host;
        host.SetSetting(PhaseSetting, _phase.ToString());
        host.SetSetting(EndsSetting, _phase == Phase.Idle ? "" : _endsUtc.Ticks.ToString(CultureInfo.InvariantCulture));
        host.SetSetting(PausedSetting, _pausedLeft is { } p ? p.TotalSeconds.ToString(CultureInfo.InvariantCulture) : "");
        host.SetSetting(StartedSetting, _phase == Phase.Idle ? "" : _startedUtc.Ticks.ToString(CultureInfo.InvariantCulture));
    }

    // ---- actions (detail page buttons) ----

    internal void StartFocus()
    {
        lock (_gate)
        {
            _phase = Phase.Focus;
            _pausedLeft = null;
            _startedUtc = DateTime.UtcNow;
            _endsUtc = _startedUtc + TimeSpan.FromMinutes(_focusMin);
        }
        Save();
        HubLog.Info($"[focus] started {_focusMin} min");
        FireScene(SceneStartSetting);
        EnsureTicking();
        Changed(layout: true);
    }

    internal void PauseOrResume()
    {
        lock (_gate)
        {
            if (_phase == Phase.Idle) return;
            if (_pausedLeft is { } p) { _endsUtc = DateTime.UtcNow + p; _pausedLeft = null; }
            else _pausedLeft = _endsUtc - DateTime.UtcNow;
        }
        Save();
        EnsureTicking();
        Changed(layout: false);
    }

    /// <summary>Stops everything. A focus session stopped early is logged as not completed.</summary>
    internal void Stop()
    {
        Phase was;
        lock (_gate)
        {
            was = _phase;
            if (was == Phase.Idle) return;
            _phase = Phase.Idle;
            _pausedLeft = null;
        }
        if (was == Phase.Focus) LogSession(completed: false);
        Save();
        EnsureTicking();
        Changed(layout: true);
    }

    /// <summary>Ends the current phase now as if its time had run out.</summary>
    internal void Skip() => Finish();

    internal void SetPreset(int focusMin, int breakMin)
    {
        _focusMin = Math.Clamp(focusMin, 5, 180);
        _breakMin = Math.Clamp(breakMin, 1, 60);
        _ctx.Host.SetSetting(FocusMinSetting, _focusMin.ToString(CultureInfo.InvariantCulture));
        _ctx.Host.SetSetting(BreakMinSetting, _breakMin.ToString(CultureInfo.InvariantCulture));
        Changed(layout: false);
    }

    internal void AdjustFocus(int deltaMin) => SetPreset(_focusMin + deltaMin, _breakMin);

    internal void OpenScenes() => FocusScenesWindow.Show(this);

    private void Finish()
    {
        Phase was;
        lock (_gate)
        {
            was = _phase;
            if (was == Phase.Idle) return;
            if (was == Phase.Focus)
            {
                _phase = Phase.Break;
                _pausedLeft = null;
                _endsUtc = DateTime.UtcNow + TimeSpan.FromMinutes(_breakMin);
            }
            else
            {
                _phase = Phase.Idle;
                _pausedLeft = null;
            }
        }
        if (was == Phase.Focus)
        {
            LogSession(completed: true);
            FireScene(SceneEndSetting);
            Remind("Foco concluído", $"Hora da pausa de {_breakMin} min.");
            HubLog.Info("[focus] focus done; break started");
        }
        else
        {
            Remind("Pausa encerrada", "Pronto para mais um bloco de foco?", StartFocus);
            HubLog.Info("[focus] break done");
        }
        Save();
        EnsureTicking();
        Changed(layout: true);
    }

    private void Remind(string title, string body, Action? onClick = null)
    {
        try
        {
            _ctx.Host.PostReminder(new ReminderData
            {
                Title = title, Body = body, Source = "Foco", Duration = TimeSpan.FromSeconds(8), OnClick = onClick,
            });
        }
        catch (Exception ex) { HubLog.Warn($"[focus] reminder failed: {ex.Message}"); }
    }

    private void FireScene(string settingKey)
    {
        string id = _ctx.Host.GetSetting(settingKey, "");
        if (id.Length == 0 || !HaRest.IsConfigured(_ctx)) return;
        _ = Task.Run(async () =>
        {
            bool ok = await HaRest.SetAsync(_ctx, id, on: settingKey == SceneStartSetting);
            HubLog.Info($"[focus] HA {(settingKey == SceneStartSetting ? "start" : "end")} action {(ok ? "ok" : "failed")}");
        });
    }

    // ---- ticking: only while a phase runs ----

    private void EnsureTicking()
    {
        lock (_gate)
        {
            bool want = Running && !_disposed;
            if (want && _tick == null)
            {
                // First tick on the next whole second of the countdown, then every second.
                var left = _endsUtc - DateTime.UtcNow;
                int firstMs = Math.Max(10, (int)(left.TotalMilliseconds % 1000));
                _tick = new Timer(_ => OnTick(), null, firstMs, 1000);
            }
            else if (!want && _tick != null)
            {
                _tick.Dispose();
                _tick = null;
            }
        }
    }

    private void OnTick()
    {
        if (_disposed) return;
        if (Running && Left() <= TimeSpan.Zero) { Finish(); return; }
        _ctx.Host.RequestRedraw();
    }

    private void Changed(bool layout)
    {
        if (_disposed) return;
        if (layout) _ctx.Host.InvalidateWidgetLayout();
        _ctx.Host.RequestRedraw();
    }

    // ---- session log ----

    private void LogSession(bool completed)
    {
        var end = DateTime.UtcNow;
        int minutes = (int)Math.Round((end - _startedUtc).TotalMinutes);
        try
        {
            Directory.CreateDirectory(_ctx.DataDir);
            bool header = !File.Exists(_logPath);
            using var w = new StreamWriter(_logPath, append: true);
            if (header) w.WriteLine("start_local,end_local,minutes,planned_minutes,completed");
            w.WriteLine(string.Join(",",
                _startedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                end.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                minutes.ToString(CultureInfo.InvariantCulture), _focusMin.ToString(CultureInfo.InvariantCulture),
                completed ? "1" : "0"));
        }
        catch (Exception ex) { HubLog.Warn($"[focus] log write failed: {ex.Message}"); }
        _today = ReadToday();
    }

    /// <summary>Completed sessions and their minutes today (reads only the end of the file).</summary>
    private (int, int) ReadToday()
    {
        try
        {
            if (!File.Exists(_logPath)) return (0, 0);
            string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            int sessions = 0, minutes = 0;
            foreach (var line in File.ReadLines(_logPath).Reverse().Take(200))
            {
                if (!line.StartsWith(today, StringComparison.Ordinal)) continue;
                var parts = line.Split(',');
                if (parts.Length >= 5 && parts[4] == "1" && int.TryParse(parts[2], out int m)) { sessions++; minutes += m; }
            }
            return (sessions, minutes);
        }
        catch { return (0, 0); }
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        lock (_gate) { _tick?.Dispose(); _tick = null; }
        return ValueTask.CompletedTask;
    }

    // ---- collapsed pill ----

    private sealed class Widget(FocusModule m) : IAutoWidthWidget
    {
        private const float TextSize = 12.5f, IconW = 14f;
        private IPluginHost? _host;

        public string Id => WidgetId;
        public string DisplayName => "Foco";
        public IDetailPage? DetailPage { get; } = new Detail(m);
        public bool WidthVaries => true;

        public Box? Layout(float availableHeight)
        {
            if (m._phase == Phase.Idle) return WidgetKit.Row(WidgetKit.Icon(IconW));
            // Fixed width for the digits so the pill does not wobble every second.
            return WidgetKit.Row(WidgetKit.Icon(IconW), WidgetKit.Gap(6f),
                WidgetKit.Min(MeasureClock(m.Left()), WidgetKit.Text(Clock(m.Left()), TextSize, TextWeight.SemiBold)));
        }

        private static float MeasureClock(TimeSpan t)
        {
            using var p = new SKPaint { TextSize = TextSize, Typeface = WidgetKit.Typeface(TextWeight.SemiBold) };
            return p.MeasureText(t.TotalHours >= 1 ? "0:00:00" : "00:00") + 1f;
        }

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            var c = WidgetKit.ContentRect(rect);
            float cy = c.MidY + frame.TextOffsetY;
            var fg = frame.Theme.TextColor.WithAlpha(frame.Alpha);
            var accent = (m._phase == Phase.Break ? Ui.Good : new SKColor(240, 120, 90)).WithAlpha(frame.Alpha);

            float r = 6f, cx = c.Left + r + 0.5f;
            using var ring = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, Color = fg.WithAlpha((byte)(frame.Alpha * 0.35f)) };
            canvas.DrawCircle(cx, cy, r, ring);
            if (m._phase == Phase.Idle)
            {
                ring.Color = fg;
                canvas.DrawLine(cx, cy, cx, cy - 3.6f, ring);
                canvas.DrawLine(cx, cy, cx + 2.6f, cy + 1.2f, ring);
                return;
            }

            float done = 1f - (float)(m.Left().TotalSeconds / Math.Max(1, m.PhaseLength.TotalSeconds));
            using var arc = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.8f, Color = accent, StrokeCap = SKStrokeCap.Round };
            canvas.DrawArc(new SKRect(cx - r, cy - r, cx + r, cy + r), -90f, Math.Clamp(done, 0f, 1f) * 360f, false, arc);

            using var text = new SKPaint
            {
                IsAntialias = true, TextSize = TextSize, Typeface = WidgetKit.Typeface(TextWeight.SemiBold),
                Color = m._pausedLeft != null ? fg.WithAlpha((byte)(frame.Alpha * 0.55f)) : fg,
            };
            canvas.DrawText(Clock(m.Left()), c.Left + IconW + 6f, cy + 4.5f, text);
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

    private sealed class Detail(FocusModule m) : IDetailPage
    {
        private const float LayoutW = 340f, LayoutH = 196f, PadX = 16f;
        private static readonly SKRect MinusBtn = new(PadX, 70, PadX + 30, 98);
        private static readonly SKRect PlusBtn = new(LayoutW - PadX - 30, 70, LayoutW - PadX, 98);
        private static readonly SKRect Preset25 = new(PadX, 116, PadX + 70, 140);
        private static readonly SKRect Preset50 = new(Preset25.Right + 8, 116, Preset25.Right + 78, 140);
        private static readonly SKRect ScenesBtn = new(LayoutW - PadX - 100, 116, LayoutW - PadX, 140);
        private static readonly SKRect MainBtn = new(PadX, 154, PadX + 120, 182);
        private static readonly SKRect SecondBtn = new(MainBtn.Right + 8, 154, MainBtn.Right + 100, 182);
        private static readonly SKRect ThirdBtn = new(SecondBtn.Right + 8, 154, SecondBtn.Right + 92, 182);

        public float MeasureWidth() => LayoutW;
        public float MeasureHeight() => LayoutH;

        private static float Scale(SKRect rect) => Math.Min(Math.Min(rect.Width / LayoutW, rect.Height / LayoutH), 1f);

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            float scale = Scale(rect);
            canvas.Save();
            canvas.Translate(rect.MidX, rect.MidY);
            canvas.Scale(scale);
            canvas.Translate(-LayoutW * 0.5f, -LayoutH * 0.5f);
            try { DrawContent(canvas, frame); }
            finally { canvas.Restore(); }
        }

        private void DrawContent(SKCanvas canvas, WidgetFrame frame)
        {
            byte a = frame.Alpha;
            var text = frame.Theme.TextColor;
            var sub = frame.Theme.SubTextColor;
            bool idle = m._phase == Phase.Idle;
            string phase = idle ? "Foco" : m._phase == Phase.Focus ? (m._pausedLeft != null ? "Foco · pausado" : "Foco") : (m._pausedLeft != null ? "Pausa · pausada" : "Pausa");

            using var title = Ui.TextPaint(13.5f, text.WithAlpha(a), TextWeight.SemiBold);
            using var small = Ui.TextPaint(11.5f, sub.WithAlpha(a), align: SKTextAlign.Right);
            canvas.DrawText(phase, PadX, 26f, title);
            var (sessions, minutes) = m._today;
            canvas.DrawText(sessions == 0 ? "Hoje: nenhum bloco" : $"Hoje: {sessions} {(sessions == 1 ? "bloco" : "blocos")} · {minutes} min", LayoutW - PadX, 26f, small);

            using var big = Ui.TextPaint(34f, text.WithAlpha(a), TextWeight.SemiBold, SKTextAlign.Center);
            canvas.DrawText(Clock(m.Left()), LayoutW / 2f, 96f, big);

            if (idle)
            {
                Button(canvas, MinusBtn, "−", frame, m._focusMin > 5);
                Button(canvas, PlusBtn, "+", frame, m._focusMin < 180);
            }
            Button(canvas, Preset25, "25 / 5", frame, idle, selected: m._focusMin == 25 && m._breakMin == 5);
            Button(canvas, Preset50, "50 / 10", frame, idle, selected: m._focusMin == 50 && m._breakMin == 10);
            Button(canvas, ScenesBtn, "Casa no foco", frame, true);

            if (idle)
            {
                Button(canvas, MainBtn, "Iniciar foco", frame, true, selected: true);
            }
            else
            {
                Button(canvas, MainBtn, m._pausedLeft != null ? "Continuar" : "Pausar", frame, true, selected: true);
                Button(canvas, SecondBtn, m._phase == Phase.Focus ? "Pular" : "Pular pausa", frame, true);
                Button(canvas, ThirdBtn, "Parar", frame, true);
            }
        }

        private static void Button(SKCanvas canvas, SKRect r, string label, WidgetFrame frame, bool enabled, bool selected = false)
        {
            byte a = (byte)(frame.Alpha * (enabled ? 1f : 0.35f));
            using var bg = new SKPaint { IsAntialias = true, Color = frame.Theme.TextColor.WithAlpha((byte)(a * (selected ? 0.26f : 0.12f))) };
            using var fg = Ui.TextPaint(12f, frame.Theme.TextColor.WithAlpha(a), TextWeight.SemiBold, SKTextAlign.Center);
            canvas.DrawRoundRect(r, 7f, 7f, bg);
            canvas.DrawText(label, r.MidX, r.MidY + 4.2f, fg);
        }

        public WidgetHit HitTest(float x, float y, SKRect rect)
        {
            float scale = Scale(rect);
            if (scale <= 0f) return WidgetHit.None;
            float lx = (x - rect.Width * 0.5f) / scale + LayoutW * 0.5f;
            float ly = (y - rect.Height * 0.5f) / scale + LayoutH * 0.5f;
            bool idle = m._phase == Phase.Idle;
            if (idle && MinusBtn.Contains(lx, ly)) return new WidgetHit("minus");
            if (idle && PlusBtn.Contains(lx, ly)) return new WidgetHit("plus");
            if (idle && Preset25.Contains(lx, ly)) return new WidgetHit("p25");
            if (idle && Preset50.Contains(lx, ly)) return new WidgetHit("p50");
            if (ScenesBtn.Contains(lx, ly)) return new WidgetHit("scenes");
            if (MainBtn.Contains(lx, ly)) return new WidgetHit(idle ? "start" : "pause");
            if (!idle && SecondBtn.Contains(lx, ly)) return new WidgetHit("skip");
            if (!idle && ThirdBtn.Contains(lx, ly)) return new WidgetHit("stop");
            return WidgetHit.None;
        }

        public void OnAction(string? action, float x, float y)
        {
            switch (action)
            {
                case "minus": m.AdjustFocus(-5); break;
                case "plus": m.AdjustFocus(+5); break;
                case "p25": m.SetPreset(25, 5); break;
                case "p50": m.SetPreset(50, 10); break;
                case "scenes": m.OpenScenes(); break;
                case "start": m.StartFocus(); break;
                case "pause": m.PauseOrResume(); break;
                case "skip": m.Skip(); break;
                case "stop": m.Stop(); break;
            }
        }
    }
}
