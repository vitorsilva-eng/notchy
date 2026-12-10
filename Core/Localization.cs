using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace NotchPeninsula
{
    /// <summary>
    /// Notchy fork: UI translation applied at draw time.
    ///
    /// Upstream draws Chinese literals directly with <c>canvas.DrawText</c> / <c>MeasureText</c>
    /// and also uses many of the same literals as data (process names, toast text matching,
    /// stored settings). Translating at the literal would break that logic and conflict with
    /// every upstream merge, so instead every string that reaches a draw or measure call goes
    /// through <see cref="T"/>, which looks it up in <c>data/i18n/pt-BR.json</c>:
    ///
    ///  * exact entries: <c>"设置": "Configurações"</c>
    ///  * template entries for interpolated strings: <c>"系统音量 {0}%": "Volume do sistema {0}%"</c>
    ///    ({0}, {1}… match any text and are re-inserted, in any order, in the translation).
    ///
    /// Strings with no CJK characters return immediately; results are cached, so the per-frame
    /// cost is one dictionary lookup. A missing entry falls back to the original text.
    /// Set <c>HKCU\SOFTWARE\Notchy\Language = zh</c> to see the original Chinese UI.
    /// </summary>
    internal static class L
    {
        private const int MaxCache = 4096;

        private static readonly Dictionary<string, string> _exact = new(StringComparer.Ordinal);
        private static readonly List<(Regex Pattern, string Target)> _templates = new();
        private static readonly ConcurrentDictionary<string, string> _cache = new(StringComparer.Ordinal);
        private static bool _enabled;

        public static string Language { get; private set; } = "pt-BR";

        static L()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AppIdentity.RegistryPath);
                if (key?.GetValue("Language") is string lang && lang.Length > 0) Language = lang;
            }
            catch { }

            if (Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return;
            Load($"data/i18n/{Language}.json");
        }

        private static void Load(string resource)
        {
            try
            {
                string? json = DataResources.ReadAllText(resource);
                if (string.IsNullOrEmpty(json)) { Logger.Warn($"[i18n] {resource} not found"); return; }

                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (p.Name.StartsWith('_') || p.Value.ValueKind != JsonValueKind.String) continue;
                    string target = p.Value.GetString() ?? "";
                    if (target.Length == 0) continue;
                    if (Regex.IsMatch(p.Name, @"\{\d+(:[^}]*)?\}"))
                        _templates.Add((BuildPattern(p.Name), target));
                    else
                        _exact[p.Name] = target;
                }
                // Longer templates first: the most specific pattern wins.
                _templates.Sort((a, b) => b.Pattern.ToString().Length.CompareTo(a.Pattern.ToString().Length));
                _enabled = _exact.Count > 0 || _templates.Count > 0;
                Logger.Info($"[i18n] {Language}: {_exact.Count} strings, {_templates.Count} templates");
            }
            catch (Exception ex)
            {
                Logger.Error($"[i18n] failed to load {resource}", ex);
            }
        }

        private static Regex BuildPattern(string template)
        {
            var sb = new StringBuilder("^");
            int last = 0;
            foreach (Match m in Regex.Matches(template, @"\{(\d+)(:[^}]*)?\}"))
            {
                sb.Append(Regex.Escape(template[last..m.Index]));
                sb.Append($"(?<p{m.Groups[1].Value}>.*?)");
                last = m.Index + m.Length;
            }
            sb.Append(Regex.Escape(template[last..])).Append('$');
            return new Regex(sb.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant);
        }

        /// <summary>Translate a string about to be drawn or measured.</summary>
        public static string T(string? text)
        {
            if (text == null) return "";
            if (!_enabled || text.Length == 0 || !HasCjk(text)) return text;
            if (_cache.TryGetValue(text, out var hit)) return hit;

            string result = Translate(text);
            if (_cache.Count >= MaxCache) _cache.Clear();
            _cache[text] = result;
            return result;
        }

        private static string Translate(string text)
        {
            if (_exact.TryGetValue(text, out var exact)) return exact;

            foreach (var (pattern, target) in _templates)
            {
                var m = pattern.Match(text);
                if (!m.Success) continue;
                return Regex.Replace(target, @"\{(\d+)\}", r =>
                {
                    var g = m.Groups["p" + r.Groups[1].Value];
                    return g.Success ? T(g.Value) : r.Value;   // placeholders may hold translatable text too
                });
            }

            // Strings composed of parts, e.g. $"{version} · {origin}{when}": translate each part.
            foreach (string sep in Separators)
            {
                if (!text.Contains(sep)) continue;
                string[] parts = text.Split(sep);
                bool changed = false;
                for (int i = 0; i < parts.Length; i++)
                {
                    string t = HasCjk(parts[i]) ? Translate(parts[i]) : parts[i];
                    if (!ReferenceEquals(t, parts[i]) && t != parts[i]) { parts[i] = t; changed = true; }
                }
                if (changed) return string.Join(sep, parts);
            }

            // Labels such as "设置：" or "（推荐）": translate the core and keep the punctuation.
            string trimmed = text.Trim().TrimEnd('：', ':', '…').Trim();
            if (trimmed.Length > 0 && trimmed.Length < text.Length && _exact.TryGetValue(trimmed, out var core))
                return text.Replace(trimmed, core).Replace('：', ':');

            return text;
        }

        private static readonly string[] Separators = [" · ", "｜", " / "];

        private static bool HasCjk(string s)
        {
            foreach (char c in s)
                if (c >= '　' && c <= '鿿' || c >= '＀' && c <= '￯') return true;
            return false;
        }
    }
}
