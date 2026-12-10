namespace Notchy.Hub.Core;

/// <summary>
/// Last-known data per module, so the island shows something right after start-up instead of an
/// empty pill while the first refresh runs. Plain UTF-8 JSON files, one per key, written atomically.
/// Never put secrets here: they go in <see cref="TokenVault"/>.
/// </summary>
internal sealed class JsonCache(string dir)
{
    private const int MaxBytes = 256 * 1024;

    public string? Read(string key)
    {
        try
        {
            string path = PathFor(key);
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > MaxBytes) return null;
            return File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            HubLog.Warn($"cache read {key}: {ex.Message}");
            return null;
        }
    }

    public void Write(string key, string json)
    {
        if (json.Length > MaxBytes) { HubLog.Warn($"cache write {key}: too large, skipped"); return; }
        try
        {
            Directory.CreateDirectory(dir);
            string path = PathFor(key);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            HubLog.Warn($"cache write {key}: {ex.Message}");
        }
    }

    public void Delete(string key)
    {
        try { File.Delete(PathFor(key)); } catch { }
    }

    private string PathFor(string key)
    {
        foreach (char c in key)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                throw new ArgumentException("cache key must be [A-Za-z0-9._-]", nameof(key));
        return Path.Combine(dir, key + ".json");
    }
}
