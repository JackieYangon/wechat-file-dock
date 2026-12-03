using System.Text.Json;

namespace WeChatFileDock.App.Services;

public sealed class UpdatePreferences
{
    public bool AutomaticChecks { get; set; } = true;
    public DateTimeOffset? LastAttemptUtc { get; set; }
    public string? LastPromptedVersion { get; set; }

    public bool ShouldCheck(DateTimeOffset now)
        => AutomaticChecks && (LastAttemptUtc is not { } last || last > now || now - last >= TimeSpan.FromHours(24));
}

public sealed class UpdatePreferencesStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;

    public UpdatePreferencesStore(string? path = null)
        => _path = Path.GetFullPath(path ?? Path.Combine(SettingsStore.DataDirectory, "updates.json"));

    public UpdatePreferences Load()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string contents;
        // Missing preferences are a normal upgrade. Access failures must propagate,
        // otherwise defaults could replace a user's disabled update preference.
        try { contents = File.ReadAllText(_path); }
        catch (FileNotFoundException) { return new(); }

        try
        {
            return JsonSerializer.Deserialize<UpdatePreferences>(contents)
                ?? throw new JsonException("Update preferences must be an object.");
        }
        catch (JsonException)
        {
            // Publish defaults only after the original bytes have been preserved.
            File.Copy(_path, _path + ".invalid-" + Guid.NewGuid().ToString("N"), overwrite: false);
            return new();
        }
    }

    public void Save(UpdatePreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var contents = JsonSerializer.SerializeToUtf8Bytes(preferences, Json);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch { /* Retain the original failure and never remove another save's temporary file. */ }
        }
    }
}
