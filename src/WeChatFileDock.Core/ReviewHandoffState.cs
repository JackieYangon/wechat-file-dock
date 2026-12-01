namespace WeChatFileDock.Core;

/// <summary>
/// Immutable, in-process state from a failed review-journal save. Only a successor
/// using the same ArchiveStore may accept it, before that engine's first Start.
/// This is not a live snapshot, a serialized backup, or a concurrent-writer token.
/// </summary>
public sealed class ReviewHandoffState
{
    private readonly ArchiveStore _store;
    private readonly string _databasePath;
    private readonly ReviewSnapshot _snapshot;

    internal ReviewHandoffState(ArchiveStore store, ReviewSnapshot snapshot)
    {
        _store = store;
        _databasePath = PathPolicy.Normalize(store.DatabasePath);
        _snapshot = Combine(snapshot);
    }

    internal ReviewSnapshot CopyFor(ArchiveStore store)
    {
        if (!ReferenceEquals(store, _store) ||
            !StringComparer.OrdinalIgnoreCase.Equals(PathPolicy.Normalize(store.DatabasePath), _databasePath))
            throw new ArgumentException("待保存复核状态只能交给使用同一数据库实例的引擎。");
        return Combine(_snapshot);
    }

    // Snapshots never expose arrays held by a token. Records and strings are immutable;
    // copying the owner/intent collections is sufficient to isolate the complete state.
    internal static ReviewSnapshot Combine(params ReviewSnapshot?[] snapshots)
    {
        var present = snapshots.OfType<ReviewSnapshot>().ToArray();
        var owners = present.SelectMany(snapshot => snapshot.LoadedOwners)
            .Distinct(ReviewOwner.Comparer).ToArray();
        var intents = present.SelectMany(snapshot => snapshot.Intents)
            .GroupBy(intent => intent.Owner, ReviewOwner.Comparer)
            .SelectMany(owner => owner.GroupBy(intent => (intent.Scope, intent.Path), LocationComparer.Instance)
                .Select(location => new ReviewIntent(owner.Key, location.Key.Scope, location.Key.Path,
                    location.Aggregate((ReviewFlags)0, (flags, intent) => flags | intent.Flags))))
            .ToArray();
        return new ReviewSnapshot(owners, intents);
    }

    private sealed class LocationComparer : IEqualityComparer<(ReviewScope Scope, string Path)>
    {
        internal static readonly LocationComparer Instance = new();
        public bool Equals((ReviewScope Scope, string Path) left, (ReviewScope Scope, string Path) right)
            => left.Scope == right.Scope && StringComparer.OrdinalIgnoreCase.Equals(left.Path, right.Path);
        public int GetHashCode((ReviewScope Scope, string Path) value)
            => HashCode.Combine(value.Scope, StringComparer.OrdinalIgnoreCase.GetHashCode(value.Path));
    }
}
