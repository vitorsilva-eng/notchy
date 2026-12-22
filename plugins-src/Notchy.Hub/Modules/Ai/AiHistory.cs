using System.Text.Json;
using Notchy.Hub.Core;

namespace Notchy.Hub.Modules.Ai;

/// <summary>
/// The last conversation on disk, encrypted with DPAPI, so a follow-up still works after a restart.
/// Only the text of questions and answers is kept; attachments are not.
/// </summary>
internal sealed class AiHistory(string dir)
{
    private readonly string _file = Path.Combine(dir, "history.bin");
    private readonly object _io = new();

    public List<AiTurn> Load()
    {
        var turns = new List<AiTurn>();
        lock (_io)
        {
            try
            {
                if (!File.Exists(_file) || Dpapi.Unprotect(File.ReadAllBytes(_file)) is not { } plain) return turns;
                using var doc = JsonDocument.Parse(plain);
                foreach (var e in doc.RootElement.EnumerateArray())
                    turns.Add(new AiTurn(turns.Count % 2 == 0, e.GetString() ?? "", []));
                Array.Clear(plain);
                if (turns.Count % 2 != 0) turns.Clear();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                HubLog.Warn($"[ai] history not read: {ex.GetType().Name}");
                turns.Clear();
            }
        }
        return turns;
    }

    /// <summary>Texts in order: question, answer, question, answer… An empty list deletes the file.</summary>
    public void Save(IReadOnlyList<AiTurn> turns)
    {
        lock (_io)
        {
            try
            {
                if (turns.Count == 0) { File.Delete(_file); return; }
                var buffer = new MemoryStream();
                using (var w = new Utf8JsonWriter(buffer))
                {
                    w.WriteStartArray();
                    foreach (var t in turns) w.WriteStringValue(t.Text);
                    w.WriteEndArray();
                }
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(_file + ".tmp", Dpapi.Protect(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
                File.Move(_file + ".tmp", _file, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                HubLog.Warn($"[ai] history not saved: {ex.GetType().Name}");
            }
        }
    }
}
