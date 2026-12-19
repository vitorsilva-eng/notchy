using System.Diagnostics;
using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using SkiaSharp;

namespace Notchy.Hub.Modules.Google;

/// <summary>Bits the Gmail and Calendar pages share: the account button, its text and drawing helpers.</summary>
internal static class GoogleUi
{
    /// <summary>The account action for the current state: label and action id.</summary>
    public static (string Label, string Action) AccountButton(GoogleAuth auth) => auth.State switch
    {
        GoogleAuthState.NoClient => ("Configurar", "g:setup"),
        GoogleAuthState.SigningIn => ("Aguardando…", "g:none"),
        GoogleAuthState.SignedIn => ("Sair", "g:signout"),
        _ => ("Entrar", "g:signin"),
    };

    /// <summary>Message for the empty page, or null when signed in.</summary>
    public static string? AccountMessage(GoogleAuth auth) => auth.State switch
    {
        GoogleAuthState.NoClient => "Configure o cliente OAuth do Google em \"Configurar\".",
        GoogleAuthState.SigningIn => "Conclua o login na janela do navegador.",
        GoogleAuthState.SignedOut => auth.LastError ?? "Entre com sua conta Google.",
        GoogleAuthState.Failed => auth.LastError ?? "O login falhou. Tente de novo.",
        _ => null,
    };

    /// <summary>Handles a "g:" action. Returns true when it was one.</summary>
    public static bool HandleAction(string? action, NotchyContext ctx, GoogleAuth auth)
    {
        switch (action)
        {
            case "g:setup": GoogleSetupWindow.Show(ctx.Host, auth); return true;
            case "g:signin": if (auth.HasClient) auth.StartSignIn(); else GoogleSetupWindow.Show(ctx.Host, auth); return true;
            case "g:signout": auth.SignOut(); return true;
            case "g:none": return true;
            default: return false;
        }
    }

    public static void Open(string url)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { HubLog.Warn($"[google] open link: {ex.Message}"); }
    }

    public static void Button(SKCanvas canvas, SKRect r, string label, WidgetFrame frame, bool enabled = true, bool primary = false)
    {
        byte a = (byte)(frame.Alpha * (enabled ? 1f : 0.4f));
        var baseColor = primary ? Ui.Accent : frame.Theme.TextColor;
        using var bg = new SKPaint { IsAntialias = true, Color = baseColor.WithAlpha((byte)(a * (primary ? 0.30f : 0.12f))) };
        using var fg = Ui.TextPaint(11.5f, frame.Theme.TextColor.WithAlpha(a), TextWeight.SemiBold, SKTextAlign.Center);
        canvas.DrawRoundRect(r, 6f, 6f, bg);
        canvas.DrawText(label, r.MidX, r.MidY + 4f, fg);
    }

    /// <summary>"agora", "5 min", "3 h", "ontem", "12/12".</summary>
    public static string Age(DateTime local, DateTime now)
    {
        var d = now - local;
        if (d.TotalMinutes < 1) return "agora";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes} min";
        if (local.Date == now.Date) return local.ToString("HH:mm");
        if (local.Date == now.Date.AddDays(-1)) return "ontem";
        return local.ToString("dd/MM");
    }
}
