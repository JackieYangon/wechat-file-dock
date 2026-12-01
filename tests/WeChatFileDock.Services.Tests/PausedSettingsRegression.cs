using System.Diagnostics;
using System.Text.Json;
using WeChatFileDock.App.Services;
using WeChatFileDock.Core;

namespace WeChatFileDock.Services.Tests;

internal static class PausedSettingsRegression
{
    public static async Task RunAsync(string root)
    {
        var source=Path.Combine(root,"paused-source");
        Directory.CreateDirectory(source);
        await using var services=new AppServices();
        await services.InitializeAsync();
        await services.ApplyAsync(new DockSettings
        {
            SetupComplete=true,ImportExisting=true,ArchiveRoot=Path.Combine(root,"paused-archive"),
            Sources=[new SourceFolder("paused",source,"isolated pause/save fixture")],
            Categories=[FileCategory.Document],Transparency=55
        });
        await WaitAsync(()=>Task.FromResult(!services.Engine!.CurrentScanProgress.IsScanning && services.Engine.PendingCount==0));
        services.TogglePause();

        string before=Path.Combine(source,"queued-before-save.txt"),after=Path.Combine(source,"created-after-save.txt");
        await File.WriteAllTextAsync(before,"Document received while the user deliberately paused archiving.");
        await WaitAsync(()=>Task.FromResult(services.Engine!.PendingCount>0));
        Require(services.Engine!.IsPaused,"The fixture was not paused before saving.");

        // SettingsWindow submits a fresh candidate. Only the transparency changes;
        // saving this appearance preference must not act as the separate Resume action.
        var candidate=JsonSerializer.Deserialize<DockSettings>(JsonSerializer.Serialize(services.Settings))!;
        candidate.Transparency=42;
        await services.ApplyAsync(candidate);
        Require(services.Engine!.IsRunning && services.Engine.IsPaused,"Saving an appearance setting changed the user's pause state.");
        Require(services.Settings.Transparency==42 && SettingsStore.Load().Transparency==42,"Preserving pause discarded the new setting.");

        await File.WriteAllTextAsync(after,"Document received after the paused settings save.");
        await WaitAsync(()=>Task.FromResult(!services.Engine.CurrentScanProgress.IsScanning && services.Engine.PendingCount>=2));
        // Longer than the default three one-second stability samples: an
        // accidentally resumed worker would have published the first document.
        await Task.Delay(TimeSpan.FromSeconds(4));
        var paused=await services.Store.StatisticsAsync();
        Require(paused.Count==0 && paused.FailedCount==0 && services.Engine.IsPaused && services.Engine.PendingCount>=2,
            "A queued or newly received document was processed before explicit resume.");
        Require(services.Status.Contains("已暂停归档",StringComparison.Ordinal),"Successful saving displayed an active-archiving status while paused.");
        Console.WriteLine("PAUSED_SAVE paused=True pending="+services.Engine.PendingCount+" archived=0 transparency="+services.Settings.Transparency);

        services.TogglePause();
        await WaitAsync(async()=>!services.Engine.IsPaused && services.Engine.PendingCount==0 && (await services.Store.StatisticsAsync()).Count==2,20);
        var rows=await services.Store.QueryAsync();
        Require(rows.Count==2 && rows.All(row=>row.Status=="Archived"),"Explicit resume did not drain both retained documents.");
        foreach(var path in new[]{before,after})
        {
            var row=rows.Single(item=>item.SourcePath==path);
            Require(File.Exists(path) && await ArchiveEngine.HashAsync(path)==await ArchiveEngine.HashAsync(row.ArchivePath),
                "Settings save/resume lost or changed a received document.");
        }
        Require(services.Settings.Transparency==42 && SettingsStore.Load().Transparency==42,"Resuming reverted the applied appearance setting.");
        Console.WriteLine("PAUSED_SAVE_RESUMED archived=2 sourceHashesPreserved=True");
    }

    private static async Task WaitAsync(Func<Task<bool>> condition,int seconds=5)
    {
        var timer=Stopwatch.StartNew();
        while(timer.Elapsed<TimeSpan.FromSeconds(seconds)) { if(await condition()) return; await Task.Delay(25); }
        throw new TimeoutException("Paused settings fixture did not reach the required real watcher state.");
    }
    private static void Require(bool condition,string message) { if(!condition) throw new InvalidOperationException(message); }
}
