using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace WeChatFileDock.App.Native;

/// <summary>Call from the UI thread for visible rows only. Bounded shell work and a 160-item LRU.</summary>
public sealed class ThumbnailService
{
    private readonly SemaphoreSlim _slots = new(3);
    private readonly Dictionary<string, BitmapImage?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _recent = new();
    private readonly Dictionary<string, Task<BitmapImage?>> _pending = new(StringComparer.OrdinalIgnoreCase);
    private int _generation;

    public Task<BitmapImage?> GetAsync(string archivePath)
    {
        if (_cache.TryGetValue(archivePath, out var cached))
        {
            _recent.Remove(archivePath);
            _recent.AddLast(archivePath);
            return Task.FromResult(cached);
        }
        if (_pending.TryGetValue(archivePath, out var existing)) return existing;
        var task = LoadAsync(archivePath, _generation);
        _pending[archivePath] = task;
        return task;
    }

    private async Task<BitmapImage?> LoadAsync(string path, int generation)
    {
        // Ensures the caller can register the in-flight task before any synchronous failure.
        await Task.Yield();
        await _slots.WaitAsync();
        BitmapImage? image = null;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var thumb = await file.GetThumbnailAsync(ThumbnailMode.ListView, 64, ThumbnailOptions.UseCurrentScale);
            if (thumb is not null && thumb.Size > 0)
            {
                image = new BitmapImage { DecodePixelWidth = 96 };
                await image.SetSourceAsync(thumb);
            }
        }
        catch (Exception ex)
        {
            // Shell thumbnail handlers are external providers and can report other HRESULT mappings.
            // A failed preview must leave the row usable with its neutral category glyph.
            System.Diagnostics.Trace.TraceWarning("Thumbnail unavailable: {0}", ex.Message);
        }
        finally
        {
            _slots.Release();
            _pending.Remove(path);
        }
        if (generation != _generation) return image;
        _cache[path] = image;
        _recent.Remove(path);
        _recent.AddLast(path);
        while (_recent.Count > 160)
        {
            var oldest = _recent.First!.Value;
            _recent.RemoveFirst();
            _cache.Remove(oldest);
        }
        return image;
    }

    public void Reset()
    {
        _generation++;
        _cache.Clear();
        _recent.Clear();
    }
}

