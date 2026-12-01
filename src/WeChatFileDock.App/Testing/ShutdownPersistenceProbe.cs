using System.Text.Json;
using Microsoft.Data.Sqlite;
using WeChatFileDock.App.Services;
using WeChatFileDock.Core;

namespace WeChatFileDock.App.Testing;

/// <summary>Arms a real journal write failure in a new synthetic smoke profile.</summary>
internal static class ShutdownPersistenceProbe
{
    public static async Task ArmAsync(AppServices services)
    {
        var args = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(args, "--data-dir");
        if (!args.Contains("--smoke-test") || !args.Contains("--shutdown-failure-probe") || index < 0 || index + 1 >= args.Length)
            throw new InvalidOperationException("Shutdown probing requires --smoke-test --shutdown-failure-probe --data-dir <new directory>.");
        var root = PathPolicy.Normalize(args[index + 1]);
        if (!root.Equals(SettingsStore.DataDirectory, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Shutdown probe profile differs from the isolated data directory.");
        PathPolicy.RejectLinks(root);
        using (var marker = new FileStream(Path.Combine(root, ".shutdown-probe-owner"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            marker.WriteByte(1);

        var source = Path.Combine(root, "ShutdownSource");
        Directory.CreateDirectory(source);
        await services.ApplyAsync(new DockSettings
        {
            ArchiveRoot = Path.Combine(root, "ShutdownArchive"),
            Sources = [new SourceFolder("shutdown-probe", source, "Isolated shutdown test")],
            SetupComplete = true
        });
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while ((services.Engine!.CurrentScanProgress.IsScanning || services.Engine.PendingCount != 0) && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(50);
        if (services.Engine.CurrentScanProgress.IsScanning || services.Engine.PendingCount != 0)
            throw new IOException("The empty source scan did not settle before the shutdown probe.");
        services.Engine.Pause();
        await File.WriteAllTextAsync(Path.Combine(source, "pending.txt"), "Synthetic pending shutdown review");
        deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (services.Engine.PendingCount == 0 && DateTimeOffset.UtcNow < deadline) await Task.Delay(50);
        if (services.Engine.PendingCount == 0) throw new IOException("No file event was queued before the shutdown probe.");

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = services.Store.DatabasePath }.ToString());
        await connection.OpenAsync();
        connection.CreateCollation("WFD_PATH", (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left, right));
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER shutdown_probe_reject BEFORE INSERT ON review_intents
            BEGIN SELECT RAISE(ABORT, 'Injected shutdown journal rejection'); END;
            """;
        await command.ExecuteNonQueryAsync();
        await File.WriteAllTextAsync(Path.Combine(root, "smoke-result.json"), JsonSerializer.Serialize(new
        {
            Probe = "Shutdown persistence failure",
            JournalFailureArmed = true,
            PendingBeforeShutdown = services.Engine.PendingCount,
            DefaultSmokeExecuted = false,
            Interactive = Environment.UserInteractive,
            VisualOrCrossProcessDragTested = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
