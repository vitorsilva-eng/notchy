using NotchPeninsula;

namespace Notchy.Hub.Core;

/// <summary>Writes to the host log (%LOCALAPPDATA%\Notchy\app.log) with a "[Hub]" prefix. Never log secrets.</summary>
internal static class HubLog
{
    public static void Info(string msg) => Logger.Info("[Hub] " + msg);
    public static void Warn(string msg) => Logger.Warn("[Hub] " + msg);
    public static void Error(string msg, Exception? ex = null) => Logger.Error("[Hub] " + msg, ex);
}
