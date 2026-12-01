using System.Text.Json;
using WeChatFileDock.Core;

namespace WeChatFileDock.App.Services;

public sealed class DockSettings
{
    public bool SetupComplete { get; set; }
    public string ArchiveRoot { get; set; } = Path.Combine(SettingsStore.DataDirectory, "Archive");
    public List<SourceFolder> Sources { get; set; } = [];
    public List<FileCategory> Categories { get; set; } = Enum.GetValues<FileCategory>().ToList();
    public bool ImportExisting { get; set; } = true;
    public double Transparency { get; set; } = 55;
    public bool AlwaysOnTop { get; set; }
    public bool ShowOnLaunch { get; set; } = true;
    public bool RunAtLogin { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    public int Width { get; set; } = 380;
    public int Height { get; set; } = 520;
}

public static class SettingsStore
{
    // Optional isolation for diagnostics/tests; never changes production data implicitly.
    public static string DataDirectory { get; } = GetDataDirectory();
    public static string SettingsPath => Path.Combine(DataDirectory, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static string GetDataDirectory()
    {
        var args = Environment.GetCommandLineArgs();
        var i = Array.IndexOf(args, "--data-dir");
        var directory = i >= 0 && i + 1 < args.Length ? Path.GetFullPath(args[i + 1])
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WeChatFileDock");
        // The single-instance identity must match for equivalent directory spellings.
        return Path.TrimEndingDirectorySeparator(directory);
    }
    public static DockSettings Load()
    {
        Directory.CreateDirectory(DataDirectory);
        if (!File.Exists(SettingsPath)) return new();
        try
        {
            var settings = JsonSerializer.Deserialize<DockSettings>(File.ReadAllText(SettingsPath)) ?? new();
            if (string.IsNullOrWhiteSpace(settings.ArchiveRoot) || !Path.IsPathRooted(settings.ArchiveRoot) || settings.Sources is null || settings.Categories is null)
                throw new JsonException("Invalid settings structure.");
            settings.ArchiveRoot = Path.GetFullPath(settings.ArchiveRoot);
            if (settings.Sources.Any(s => s is null || string.IsNullOrWhiteSpace(s.Id) || string.IsNullOrWhiteSpace(s.Path) || !Path.IsPathRooted(s.Path)))
                throw new JsonException("Invalid source directory.");
            settings.Width = Math.Clamp(settings.Width, 320, 1600); settings.Height = Math.Clamp(settings.Height, 360, 1600);
            settings.Transparency = Math.Clamp(settings.Transparency, 0, 100);
            settings.Categories = settings.Categories.Where(c => Enum.IsDefined(c)).Distinct().ToList();
            return settings;
        }
        catch (Exception ex)
        {
            Diagnostics.Write("Settings could not be read; original preserved", ex);
            try { File.Copy(SettingsPath, SettingsPath + ".invalid-" + Guid.NewGuid().ToString("N"), false); } catch (Exception backupError) { Diagnostics.Write("Settings backup failed; original retained", backupError); }
            return new();
        }
    }
    public static void Save(DockSettings settings)
        => WriteAtomic(JsonSerializer.SerializeToUtf8Bytes(settings, Json));

    internal static byte[]? CaptureSnapshot()
        => File.Exists(SettingsPath) ? File.ReadAllBytes(SettingsPath) : null;

    internal static void RestoreSnapshot(byte[]? snapshot)
    {
        if (snapshot is null) File.Delete(SettingsPath);
        else WriteAtomic(snapshot);
    }

    private static void WriteAtomic(byte[] contents)
    {
        Directory.CreateDirectory(DataDirectory);
        var temporary = SettingsPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, SettingsPath, true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch { /* Preserve the original write failure; never touch another save's file. */ }
        }
    }
}

public static class Diagnostics
{
    private static readonly object Gate = new();
    public static string DirectoryPath => Path.Combine(SettingsStore.DataDirectory, "Logs");
    public static void Write(string message, Exception? exception = null)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                var target = Path.Combine(DirectoryPath, "app.log");
                if (File.Exists(target) && new FileInfo(target).Length > 2_000_000)
                {
                    for (var i = 3; i >= 1; --i)
                    {
                        var old = target + "." + i;
                        if (File.Exists(old)) File.Move(old, target + "." + (i + 1), true);
                    }
                    File.Move(target, target + ".1", true);
                }
                File.AppendAllText(target, $"{DateTimeOffset.Now:O} {message} {exception}\n");
            }
            catch { /* Logging must not stop archiving or shutdown. */ }
        }
    }
}
