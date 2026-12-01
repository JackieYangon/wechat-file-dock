using Microsoft.Data.Sqlite;
using WeChatFileDock.Core;

internal static class ReviewJournalStoreRegression
{
    public static async Task OwnerIsolation()
    {
        await using var fixture=await Fixture.Create();
        string root=Path.Combine(fixture.Root,"Ä-source_%"),sibling=root+"_sibling";
        Directory.CreateDirectory(root); Directory.CreateDirectory(sibling);
        var first=new SourceFolder("same-ID",root,"owned journal fixture");
        var second=first with { Path=sibling };
        var differentId=first with { Id="same-id" };
        var disabled=first with { Path=Path.Combine(fixture.Root,"disabled") };
        var offline=first with { Path=Path.Combine(fixture.Root,"offline") };
        SourceFolder[] all=[first,second,differentId,disabled,offline];
        var loaded=await fixture.Store.LoadReviewSnapshotAsync(all);
        Require(loaded.LoadedOwners.Count==5,"Distinct roots or exact source IDs were merged.");
        var owner=Owner(first);
        var aliasOwner=new ReviewOwner(first.Id,Path.Combine(fixture.Root,"ä-source_%")+Path.DirectorySeparatorChar);
        await fixture.Store.ReplaceReviewSnapshotAsync(new(loaded.LoadedOwners,
        [
            new(owner,ReviewScope.Source,"",ReviewFlags.Content),
            new(owner,ReviewScope.Path,Path.Combine(root,"Ä.txt"),ReviewFlags.Content),
            new(aliasOwner,ReviewScope.Path,Path.Combine(aliasOwner.SourceRoot,"ä.txt"),ReviewFlags.Content|ReviewFlags.ChangedSinceBaseline),
            FileIntent(second),FileIntent(differentId),FileIntent(disabled),FileIntent(offline)
        ]));

        var selected=await fixture.Store.LoadReviewSnapshotAsync(
            [first with { Path=aliasOwner.SourceRoot },second,disabled with { Enabled=false },offline]);
        Require(selected.LoadedOwners.Count==3 && selected.Intents.Count==4,"Loading omitted an offline owner or included a disabled/unselected owner.");
        var merged=selected.Intents.Single(intent=>ReviewOwner.Comparer.Equals(intent.Owner,owner) && intent.Scope==ReviewScope.Path);
        Require(merged.Flags==(ReviewFlags.Content|ReviewFlags.ChangedSinceBaseline),"Unicode path aliases did not merge their strongest review flags.");
        Require(selected.Intents.Any(intent=>intent.Owner.SourceRoot==offline.Path),"An offline root lost its pending intent.");

        // Replacing an empty owned snapshot clears only that exact root+ID, even
        // with a Unicode/trailing-separator alias and a shared ID in a sibling.
        await fixture.Store.ReplaceReviewSnapshotAsync(new([aliasOwner],[]));
        var remaining=await fixture.Store.LoadReviewSnapshotAsync(all);
        Require(remaining.Intents.Count==4 && remaining.Intents.All(intent=>!ReviewOwner.Comparer.Equals(intent.Owner,owner)),
            "An empty snapshot cleared unrelated owners or retained the selected owner's intents.");
        foreach(var retained in new[]{second,differentId,disabled,offline})
            Require(remaining.Intents.Any(intent=>ReviewOwner.Comparer.Equals(intent.Owner,Owner(retained))),"Replacement deleted an unowned source journal.");
        var none=await fixture.Store.LoadReviewSnapshotAsync([disabled with { Enabled=false }]);
        Require(none.LoadedOwners.Count==0 && none.Intents.Count==0,"Disabled source acquired snapshot ownership.");
        await fixture.Store.ReplaceReviewSnapshotAsync(none);
        Require((await fixture.Store.LoadReviewSnapshotAsync(all)).Intents.Count==4,"An unowned empty snapshot changed stored intent.");
    }

    public static async Task AtomicReplacement()
    {
        await using var fixture=await Fixture.Create();
        var first=fixture.Sources[0];
        var second=new SourceFolder("other",Path.Combine(fixture.Root,"other"),"owned journal fixture");
        SourceFolder[] sources=[first,second];
        var loaded=await fixture.Store.LoadReviewSnapshotAsync(sources);
        await fixture.Store.ReplaceReviewSnapshotAsync(new(loaded.LoadedOwners,[FileIntent(first),FileIntent(second)]));

        using var connection=new SqliteConnection("Data Source="+fixture.Db);
        await connection.OpenAsync();
        connection.CreateCollation("WFD_PATH",(left,right)=>StringComparer.OrdinalIgnoreCase.Compare(left,right));
        using(var trigger=ArchiveStore.Command(connection,"""
            CREATE TRIGGER reject_review_snapshot BEFORE INSERT ON review_intents
            BEGIN SELECT RAISE(ABORT,'owned fixture rejects journal insertion'); END;
            """)) await trigger.ExecuteNonQueryAsync();
        bool failed=false;
        try
        {
            await fixture.Store.ReplaceReviewSnapshotAsync(new([Owner(first)],
                [FileIntent(first) with { Flags=ReviewFlags.Content|ReviewFlags.ChangedSinceBaseline }]));
        }
        catch(SqliteException error) when(error.SqliteErrorCode==19) { failed=true; }
        Require(failed,"The real SQLite insertion failure did not propagate.");
        await VerifyOriginal();
        using(var drop=ArchiveStore.Command(connection,"DROP TRIGGER reject_review_snapshot")) await drop.ExecuteNonQueryAsync();

        await Reject(new([Owner(first)],[FileIntent(second)]));
        await Reject(new([Owner(first)],[FileIntent(first) with { Path=Path.Combine(second.Path,"escape.txt") }]));
        await Reject(new([Owner(first)],[FileIntent(first) with { Path="relative.txt" }]));
        await Reject(new([Owner(first)],[FileIntent(first) with { Flags=ReviewFlags.ChangedSinceBaseline }]));
        await Reject(new([Owner(first)],[new(Owner(first),ReviewScope.Source,"",ReviewFlags.Content|ReviewFlags.ChangedSinceBaseline)]));
        await Reject(new([Owner(first)],[new(Owner(first),ReviewScope.Source,first.Path,ReviewFlags.Content)]));
        await VerifyOriginal();
        using(var check=ArchiveStore.Command(connection,"PRAGMA integrity_check"))
            Require((string?)await check.ExecuteScalarAsync()=="ok","Journal rollback damaged the owned database.");

        async Task VerifyOriginal()
        {
            var current=await fixture.Store.LoadReviewSnapshotAsync(sources);
            Require(current.Intents.Count==2 && current.Intents.All(intent=>intent.Flags==ReviewFlags.Content),
                "Failed snapshot replacement did not preserve all prior owner rows.");
            Require(sources.All(source=>current.Intents.Any(intent=>ReviewOwner.Comparer.Equals(intent.Owner,Owner(source)))),
                "Failed replacement lost the owner deleted before the failing INSERT.");
        }
        async Task Reject(ReviewSnapshot invalid)
        {
            bool rejected=false;
            try { await fixture.Store.ReplaceReviewSnapshotAsync(invalid); }
            catch(ArgumentException) { rejected=true; }
            Require(rejected,"Invalid review scope/flags/path or unowned intent was accepted.");
        }
    }

    private static ReviewOwner Owner(SourceFolder source)=>new(source.Id,PathPolicy.Normalize(source.Path));
    private static ReviewIntent FileIntent(SourceFolder source)=>new(Owner(source),ReviewScope.Path,Path.Combine(source.Path,"review.txt"),ReviewFlags.Content);
    private static void Require(bool condition,string message) { if(!condition) throw new InvalidOperationException(message); }
}
