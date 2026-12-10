using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Notchy.Hub.Core;
using SkiaSharp;

namespace Notchy.Hub.Modules.Clipboard;

internal sealed class ClipItem
{
    public string Id { get; set; } = "";
    public DateTime CapturedUtc { get; set; }
    public bool Pinned { get; set; }
    public string? Text { get; set; }
    /// <summary>Encrypted PNG file name under clips\, for image items.</summary>
    public string? ImageFile { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    /// <summary>SHA-256 of the image pixels, to drop duplicate copies.</summary>
    public string? Hash { get; set; }
}

[JsonSerializable(typeof(List<ClipItem>))]
internal sealed partial class ClipJson : JsonSerializerContext;

/// <summary>
/// The history on disk, all encrypted with DPAPI: the item list in clips\history.bin, each image
/// as its own encrypted PNG in clips\. At most 50 unpinned texts and 20 unpinned images; unpinned
/// items expire after 24 h. Image thumbnails (96 px) are decoded only when the detail page draws
/// them and dropped when it has not been drawn for 30 s.
/// </summary>
internal sealed class ClipStore : IDisposable
{
    private const int MaxTexts = 50, MaxImages = 20, ThumbPx = 96;
    private static readonly TimeSpan Expiry = TimeSpan.FromHours(24);
    private static readonly TimeSpan ThumbIdle = TimeSpan.FromSeconds(30);

    private readonly string _dir, _indexPath;
    private readonly object _gate = new();
    private readonly List<ClipItem> _items = new();       // newest first
    private readonly Dictionary<string, SKImage?> _thumbs = new();
    private readonly Timer _saveTimer, _thumbTimer;
    private DateTime _lastThumbUseUtc, _lastPurgeUtc;
    private int _version;

    public ClipStore(string dataDir)
    {
        _dir = Path.Combine(dataDir, "clips");
        _indexPath = Path.Combine(_dir, "history.bin");
        _saveTimer = new Timer(_ => SaveNow(), null, Timeout.Infinite, Timeout.Infinite);
        _thumbTimer = new Timer(_ => DropIdleThumbs(), null, Timeout.Infinite, Timeout.Infinite);
        Load();
    }

    /// <summary>Bumped on every change, so the UI can tell when to re-measure.</summary>
    public int Version => Volatile.Read(ref _version);

    public ClipItem[] Snapshot()
    {
        lock (_gate)
        {
            if (DateTime.UtcNow - _lastPurgeUtc > TimeSpan.FromMinutes(1)) PurgeLocked();
            return _items.ToArray();
        }
    }

    // ---- adding ----

    public void Add(ClipContent content)
    {
        if (content.Text != null) AddText(content.Text);
        else if (content.Image != null)
        {
            using var bmp = content.Image;
            AddImage(bmp);
        }
    }

    private void AddText(string text)
    {
        lock (_gate)
        {
            var existing = _items.FirstOrDefault(i => i.Text == text);
            if (existing != null) _items.Remove(existing);
            var item = existing ?? new ClipItem { Id = NewId(), Text = text };
            item.CapturedUtc = DateTime.UtcNow;
            _items.Insert(0, item);
            PurgeLocked();
            ChangedLocked();
        }
    }

    private void AddImage(SKBitmap bmp)
    {
        string hash = Convert.ToHexString(SHA256.HashData(bmp.Bytes));
        lock (_gate)
        {
            var existing = _items.FirstOrDefault(i => i.Hash == hash);
            if (existing != null)
            {
                _items.Remove(existing);
                existing.CapturedUtc = DateTime.UtcNow;
                _items.Insert(0, existing);
                ChangedLocked();
                return;
            }
        }

        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        if (data == null) return;
        string id = NewId(), file = id + ".bin";
        try
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllBytes(Path.Combine(_dir, file), Dpapi.Protect(data.Span));
        }
        catch (Exception ex)
        {
            HubLog.Warn($"[clip] image save failed: {ex.GetType().Name}");
            return;
        }
        lock (_gate)
        {
            _items.Insert(0, new ClipItem
            {
                Id = id, CapturedUtc = DateTime.UtcNow, ImageFile = file, Width = bmp.Width, Height = bmp.Height, Hash = hash,
            });
            PurgeLocked();
            ChangedLocked();
        }
    }

    // ---- editing ----

    public void TogglePin(string id)
    {
        lock (_gate)
        {
            var item = _items.FirstOrDefault(i => i.Id == id);
            if (item == null) return;
            item.Pinned = !item.Pinned;
            ChangedLocked();
        }
    }

    public void Remove(string id)
    {
        lock (_gate)
        {
            var item = _items.FirstOrDefault(i => i.Id == id);
            if (item == null) return;
            _items.Remove(item);
            DeleteFilesLocked(item);
            ChangedLocked();
        }
    }

    /// <summary>Removes everything except pinned items.</summary>
    public void ClearUnpinned()
    {
        lock (_gate)
        {
            foreach (var item in _items.Where(i => !i.Pinned).ToList())
            {
                _items.Remove(item);
                DeleteFilesLocked(item);
            }
            ChangedLocked();
        }
    }

    private void PurgeLocked()
    {
        _lastPurgeUtc = DateTime.UtcNow;
        var cutoff = DateTime.UtcNow - Expiry;
        int texts = 0, images = 0;
        foreach (var item in _items.ToList())
        {
            if (item.Pinned) continue;
            bool isImage = item.ImageFile != null;
            bool overLimit = isImage ? ++images > MaxImages : ++texts > MaxTexts;
            if (item.CapturedUtc < cutoff || overLimit)
            {
                _items.Remove(item);
                DeleteFilesLocked(item);
                Interlocked.Increment(ref _version);
                _saveTimer.Change(1000, Timeout.Infinite);
            }
        }
    }

    private void DeleteFilesLocked(ClipItem item)
    {
        if (item.ImageFile != null)
        {
            try { File.Delete(Path.Combine(_dir, item.ImageFile)); } catch { }
        }
        if (_thumbs.Remove(item.Id, out var thumb)) thumb?.Dispose();
    }

    private void ChangedLocked()
    {
        Interlocked.Increment(ref _version);
        _saveTimer.Change(1000, Timeout.Infinite);   // coalesce bursts of copies into one write
    }

    // ---- images ----

    /// <summary>Full image, decoded on demand (for copying back). Caller disposes.</summary>
    public SKBitmap? LoadImage(ClipItem item)
    {
        if (item.ImageFile == null) return null;
        try
        {
            var plain = Dpapi.Unprotect(File.ReadAllBytes(Path.Combine(_dir, item.ImageFile)));
            return plain == null ? null : SKBitmap.Decode(plain);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 96 px thumbnail. Never blocks the render thread: the first call starts a background decode
    /// and returns null; when it is ready <see cref="ThumbnailReady"/> fires (the page redraws).
    /// Dropped after 30 s without use.
    /// </summary>
    public SKImage? Thumbnail(ClipItem item)
    {
        lock (_gate)
        {
            _lastThumbUseUtc = DateTime.UtcNow;
            if (_thumbs.TryGetValue(item.Id, out var cached)) return cached;
            _thumbs[item.Id] = null;   // pending
        }
        _ = Task.Run(() =>
        {
            SKImage? thumb = null;
            using (var full = LoadImage(item))
            {
                if (full != null)
                {
                    float s = Math.Min(1f, (float)ThumbPx / Math.Max(full.Width, full.Height));
                    var info = new SKImageInfo(Math.Max(1, (int)(full.Width * s)), Math.Max(1, (int)(full.Height * s)));
                    using var small = full.Resize(info, SKFilterQuality.Medium);
                    if (small != null) thumb = SKImage.FromBitmap(small);
                }
            }
            lock (_gate)
            {
                if (!_thumbs.ContainsKey(item.Id)) { thumb?.Dispose(); return; }   // removed meanwhile
                _thumbs[item.Id] = thumb;
                _thumbTimer.Change(ThumbIdle, ThumbIdle);
            }
            ThumbnailReady?.Invoke();
        });
        return null;
    }

    public event Action? ThumbnailReady;

    private void DropIdleThumbs()
    {
        lock (_gate)
        {
            if (_thumbs.Count == 0 || DateTime.UtcNow - _lastThumbUseUtc < ThumbIdle) return;
            foreach (var t in _thumbs.Values) t?.Dispose();
            _thumbs.Clear();
            _thumbTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    // ---- disk ----

    private void Load()
    {
        try
        {
            if (!File.Exists(_indexPath)) return;
            var plain = Dpapi.Unprotect(File.ReadAllBytes(_indexPath));
            if (plain == null) { HubLog.Warn("[clip] history could not be decrypted; starting empty"); return; }
            var list = JsonSerializer.Deserialize(plain, ClipJson.Default.ListClipItem) ?? [];
            Array.Clear(plain);
            lock (_gate)
            {
                _items.AddRange(list.OrderByDescending(i => i.CapturedUtc));
                PurgeLocked();
            }
            DeleteOrphans();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            HubLog.Warn($"[clip] history load failed: {ex.GetType().Name}");
        }
    }

    private void DeleteOrphans()
    {
        HashSet<string> keep;
        lock (_gate) keep = _items.Where(i => i.ImageFile != null).Select(i => i.ImageFile!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(_dir, "*.bin"))
        {
            string name = Path.GetFileName(f);
            if (name.Equals("history.bin", StringComparison.OrdinalIgnoreCase) || keep.Contains(name)) continue;
            try { File.Delete(f); } catch { }
        }
    }

    private void SaveNow()
    {
        byte[] json;
        lock (_gate) json = JsonSerializer.SerializeToUtf8Bytes(_items, ClipJson.Default.ListClipItem);
        try
        {
            Directory.CreateDirectory(_dir);
            string tmp = _indexPath + ".tmp";
            File.WriteAllBytes(tmp, Dpapi.Protect(json));
            File.Move(tmp, _indexPath, overwrite: true);
        }
        catch (Exception ex) { HubLog.Warn($"[clip] history save failed: {ex.GetType().Name}"); }
        finally { Array.Clear(json); }
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..12];

    public void Dispose()
    {
        _saveTimer.Dispose();
        _thumbTimer.Dispose();
        SaveNow();
        lock (_gate)
        {
            foreach (var t in _thumbs.Values) t?.Dispose();
            _thumbs.Clear();
        }
    }
}
