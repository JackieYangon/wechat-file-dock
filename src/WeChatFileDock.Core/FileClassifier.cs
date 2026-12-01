using System.Text;
namespace WeChatFileDock.Core;

public static class FileClassifier
{
    public static async Task<Classification> ClassifyAsync(string path, CancellationToken token = default)
    {
        byte[] header = new byte[32];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
        int count = await stream.ReadAsync(header, token);
        return Classify(Path.GetExtension(path), header.AsSpan(0, count));
    }
    public static Classification Classify(string extension, ReadOnlySpan<byte> h)
    {
        string ext = extension.ToLowerInvariant();
        byte[] head = h.ToArray();
        bool Has(params byte[] bytes) => head.Length >= bytes.Length && head.AsSpan(0, bytes.Length).SequenceEqual(bytes);
        string ascii = Encoding.ASCII.GetString(h);
        string? image = Has(0x89,0x50,0x4E,0x47,0x0D,0x0A,0x1A,0x0A) ? ".png" : Has(0xFF,0xD8,0xFF) ? ".jpg" :
            ascii.StartsWith("GIF87a") || ascii.StartsWith("GIF89a") ? ".gif" : Has(0x42,0x4D) ? ".bmp" :
            (Has(0x49,0x49,0x2A,0) || Has(0x4D,0x4D,0,0x2A)) ? ".tif" :
            ascii.StartsWith("RIFF") && ascii.Length >= 12 && ascii.Substring(8,4) == "WEBP" ? ".webp" : null;
        if (image != null) return new(FileCategory.Image, image, ext is ".dat" or "" ? "依据文件头识别为普通图片；未解密，也不保证是原图。" : null);
        if (ascii.Length >= 12 && ascii.Substring(4,4) == "ftyp")
        {
            if (ascii.Contains("heic") || ascii.Contains("heif") || ascii.Contains("avif")) return new(FileCategory.Other, null, "HEIF/AVIF 缓存未验证，暂不预览。");
            if (ascii.Contains("M4A ") || ascii.Contains("M4B ")) return new(FileCategory.Audio, ".m4a");
            return new(FileCategory.Video, ".mp4");
        }
        if (Has(0x1A,0x45,0xDF,0xA3)) return new(FileCategory.Video, ext == ".webm" ? ".webm" : ".mkv");
        if (ascii.StartsWith("RIFF") && ascii.Length >= 12 && ascii.Substring(8,4) == "AVI ") return new(FileCategory.Video, ".avi");
        if (ascii.StartsWith("RIFF") && ascii.Length >= 12 && ascii.Substring(8,4) == "WAVE") return new(FileCategory.Audio, ".wav");
        if (ascii.StartsWith("fLaC")) return new(FileCategory.Audio, ".flac");
        if (ascii.StartsWith("OggS")) return new(FileCategory.Audio, ".ogg");
        if (ascii.StartsWith("ID3") || (h.Length > 1 && h[0] == 0xFF && (h[1] & 0xE0) == 0xE0)) return new(FileCategory.Audio, ".mp3");
        if (ascii.StartsWith("%PDF-")) return new(FileCategory.Document, ".pdf");
        if (Has(0x50,0x4B,0x03,0x04) || Has(0x50,0x4B,0x05,0x06))
            return new(new[] { ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp" }.Contains(ext) ? FileCategory.Document : FileCategory.Archive, ".zip");
        if (ascii.StartsWith("Rar!") || Has(0x37,0x7A,0xBC,0xAF,0x27,0x1C) || Has(0x1F,0x8B)) return new(FileCategory.Archive);
        if (new[] { ".txt", ".md", ".csv", ".tsv", ".rtf", ".doc", ".xls", ".ppt", ".json", ".xml", ".html" }.Contains(ext)) return new(FileCategory.Document);
        if (ext == ".tar") return new(FileCategory.Archive);
        return new(FileCategory.Other, null, ext == ".dat" ? "未知或加密的微信缓存，未解码，不能当作可用原图。" : "未识别文件头，按其他文件保存。");
    }
}


