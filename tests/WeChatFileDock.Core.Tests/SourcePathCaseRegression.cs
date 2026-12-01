using Microsoft.Data.Sqlite;
using WeChatFileDock.Core;

internal static class SourcePathCaseRegression
{
    public static async Task DeletedAlias(string originalName,string aliasName)
    {
        foreach(bool changedTime in new[]{false,true})
        {
            await using var f=await CreateFixture();
            string original=await f.Write(originalName,"one physical source file"),alias=Path.Combine(f.Source,aliasName);
            Require(File.Exists(alias) && Directory.GetFiles(f.Source).Length==1,"Fixture aliases were not one physical source file");
            string hash=await ArchiveEngine.HashAsync(original);
            var archived=(await f.Engine.ArchiveFileAsync(original,"account"))!;
            await f.Store.DeleteAsync(archived.Id); await f.Engine.ArchiveFileAsync(original,"account");
            Require((await f.Store.StatisticsAsync()).Count==0,"Original source spelling bypassed ignore");
            if(changedTime) File.SetLastWriteTimeUtc(original,archived.SourceModifiedAt.UtcDateTime.AddMinutes(1));
            await f.Engine.ArchiveFileAsync(alias,"account");
            var stats=await f.Store.StatisticsAsync();
            Require(stats.Count==0 && stats.IgnoredCount==1 && Directory.GetFiles(f.Archive,"*",SearchOption.AllDirectories).Length==0,
                "Source case alias bypassed ignore; changedTime="+changedTime);
            Require(await ArchiveEngine.HashAsync(original)==hash && await ArchiveEngine.HashAsync(alias)==hash,"Ignoring a case alias changed source content");
            await f.Store.ReimportIgnoredAsync(); var reimported=await f.Engine.ArchiveFileAsync(alias,"account");
            Require(reimported?.Status=="Archived" && reimported.ContentHash==hash,"Explicit reimport did not release the source ignore");
        }
    }

    public static async Task FailureAliases()
    {
        foreach(var recovery in new[]{"signature","content","new-content","replace-failure"})
        {
            await using var f=await CreateFixture();
            if(recovery=="signature")
                await LogPlan(f.Store,"source hash lookup","SELECT id FROM records WHERE source_id='account' AND source_path=$path COLLATE WFD_PATH AND hash='probe'",Path.Combine(f.Source,"Ä.txt"));
            string original=await f.Write("Ä.txt","original content"),alias=Path.Combine(f.Source,"ä.txt");
            if(recovery=="replace-failure")
            {
                File.Delete(original); await f.Engine.ArchiveFileAsync(original,"account"); await f.Engine.ArchiveFileAsync(alias,"account");
                Require((await f.Store.StatisticsAsync()).FailedCount==1,"Case aliases created duplicate failed tasks");
                continue;
            }
            var archived=(await f.Engine.ArchiveFileAsync(original,"account"))!;
            File.Delete(original); await f.Engine.ArchiveFileAsync(alias,"account");
            Require((await f.Store.StatisticsAsync()).FailedCount==1,"Missing alias did not create the intended failure");
            await File.WriteAllTextAsync(original,recovery=="new-content"?"new content after failure":"original content");
            File.SetLastWriteTimeUtc(original,archived.SourceModifiedAt.UtcDateTime.AddMinutes(recovery=="signature"?0:1));
            await f.Engine.ArchiveFileAsync(original,"account");
            var stats=await f.Store.StatisticsAsync();
            Require(stats.FailedCount==0 && stats.Count==(recovery=="new-content"?2:1),"Recovery retained a case-alias failure: "+recovery);
        }
    }

    public static async Task FirstSeenAliases()
    {
        await using var f=await CreateFixture();
        string original=await f.Write("Ä.txt","first seen content"),alias=Path.Combine(f.Source,"ä.txt");
        long earliest=DateTimeOffset.UtcNow.AddDays(-10).UtcTicks,later=earliest+TimeSpan.TicksPerDay;
        using(var c=new SqliteConnection("Data Source="+f.Db))
        {
            await c.OpenAsync();
            c.CreateCollation("WFD_PATH",(left,right)=>StringComparer.OrdinalIgnoreCase.Compare(left,right));
            using var seed=ArchiveStore.Command(c,"INSERT INTO first_seen(source_id,path,ticks) VALUES('account',$upper,$early),('account',$lower,$later),('other-id',$upper,$other)",
                ("$upper",original),("$lower",alias),("$early",earliest),("$later",later),("$other",earliest-TimeSpan.TicksPerDay));
            await seed.ExecuteNonQueryAsync();
        }
        await LogPlan(f.Store,"first seen lookup","SELECT min(ticks) FROM first_seen WHERE source_id='account' AND path=$path COLLATE WFD_PATH",alias);
        Require((await f.Store.RememberDiscoveryAsync("account",alias)).UtcTicks==earliest,"Historical Unicode aliases lost their earliest discovery time");
        Require((await f.Store.RememberDiscoveryAsync("account",original)).UtcTicks==earliest,"Original spelling changed the earliest discovery time");
        var archived=(await f.Engine.ArchiveFileAsync(alias,"account"))!;
        Require(archived.DiscoveredAt.UtcTicks==earliest,"Archived alias did not retain its original discovery time");
        string fresh=Path.Combine(f.Source,"Ö.txt"),freshAlias=Path.Combine(f.Source,"ö.txt");
        var first=await f.Store.RememberDiscoveryAsync("account",fresh);
        Require(await f.Store.RememberDiscoveryAsync("account",freshAlias)==first,"New Unicode spelling created a second discovery time");
        using var countConnection=new SqliteConnection("Data Source="+f.Db); await countConnection.OpenAsync();
        using var count=ArchiveStore.Command(countConnection,"SELECT count(*) FROM first_seen WHERE source_id='account'");
        Require((long)(await count.ExecuteScalarAsync())! == 3,"Discovery created new rows for equivalent Unicode aliases");
    }

    public static async Task BaselineAliases()
    {
        await using var f=await CreateFixture();
        string root=Path.Combine(f.Root,"Ä-folder"),alias=Path.Combine(f.Root,"ä-folder"); Directory.CreateDirectory(root);
        Require(Directory.Exists(alias) && Directory.GetDirectories(f.Root).Count(p=>Path.GetFileName(p).Equals("Ä-folder",StringComparison.OrdinalIgnoreCase))==1,"Baseline fixture was not one physical directory");
        var source=new SourceFolder("account",root,"isolated baseline fixture");
        await f.Store.CompleteBaselineAsync(source);
        await LogPlan(f.Store,"baseline lookup","SELECT count(*) FROM baseline_sources WHERE id='account' AND path=$path COLLATE WFD_PATH",alias);
        Require(await f.Store.HasBaselineAsync(source with {Path=alias}),"Unicode source spelling lost its existing baseline");
        Require(!await f.Store.HasBaselineAsync(source with {Id="other-id",Path=alias}),"Baseline matching crossed source IDs");
        await f.Store.CompleteBaselineAsync(source with {Path=alias});
        using var c=new SqliteConnection("Data Source="+f.Db); await c.OpenAsync();
        using var count=ArchiveStore.Command(c,"SELECT count(*) FROM baseline_sources WHERE id='account'");
        Require((long)(await count.ExecuteScalarAsync())! == 1,"Unicode source spelling created duplicate baseline rows");
    }

    private static async Task LogPlan(ArchiveStore store,string name,string sql,string path)
    {
        using var c=new SqliteConnection("Data Source="+store.DatabasePath); await c.OpenAsync();
        c.CreateCollation("WFD_PATH",(left,right)=>StringComparer.OrdinalIgnoreCase.Compare(left,right));
        using var command=ArchiveStore.Command(c,"EXPLAIN QUERY PLAN "+sql,("$path",path));
        using var reader=await command.ExecuteReaderAsync();
        while(await reader.ReadAsync()) Console.WriteLine("PLAN "+name+": "+reader.GetString(3));
    }
    private static Task<Fixture> CreateFixture() => Fixture.Create(new ArchiveOptions {StabilityInterval=TimeSpan.FromMilliseconds(1),StableSamples=1,RetryCount=1});
    private static void Require(bool condition,string message) { if(!condition) throw new InvalidOperationException(message); }
}
