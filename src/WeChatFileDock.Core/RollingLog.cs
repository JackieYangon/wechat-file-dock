namespace WeChatFileDock.Core;

public sealed class RollingLog
{
    private readonly string _directory;
    private readonly object _sync = new();
    public RollingLog(string directory) { _directory = directory; }
    public void Write(string message, Exception? error = null)
    {
        // No source bytes, decoded content, or image data are ever logged.
        lock (_sync)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                string path = Path.Combine(_directory, "diagnostics.log");
                if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024)
                {
                    for (int i = 4; i >= 1; i--)
                    {
                        var old = path + "." + i; var next = path + "." + (i + 1);
                        if (File.Exists(old)) File.Move(old, next, true);
                    }
                    File.Move(path, path + ".1", true);
                }
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{(error == null ? "" : " | " + error)}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Logging must not stop archiving. */ }
        }
    }
}
