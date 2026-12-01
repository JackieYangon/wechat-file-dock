namespace WeChatFileDock.Core;

internal enum ReviewScope { Source = 0, Path = 1 }
[Flags] internal enum ReviewFlags { Content = 1, ChangedSinceBaseline = 2 }

internal sealed record ReviewOwner(string SourceId, string SourceRoot)
{
    // Owners are normalized at journal/engine boundaries. IDs retain their exact
    // identity while Windows roots follow the same comparison as PathPolicy.
    internal static IEqualityComparer<ReviewOwner> Comparer { get; } = new OwnerComparer();
    private sealed class OwnerComparer : IEqualityComparer<ReviewOwner>
    {
        public bool Equals(ReviewOwner? left, ReviewOwner? right) =>
            ReferenceEquals(left, right) || (left is not null && right is not null &&
                StringComparer.Ordinal.Equals(left.SourceId, right.SourceId) &&
                StringComparer.OrdinalIgnoreCase.Equals(left.SourceRoot, right.SourceRoot));
        public int GetHashCode(ReviewOwner owner) => HashCode.Combine(
            StringComparer.Ordinal.GetHashCode(owner.SourceId), StringComparer.OrdinalIgnoreCase.GetHashCode(owner.SourceRoot));
    }
}

internal sealed record ReviewIntent(ReviewOwner Owner, ReviewScope Scope, string Path, ReviewFlags Flags);
internal sealed record ReviewSnapshot(IReadOnlyList<ReviewOwner> LoadedOwners, IReadOnlyList<ReviewIntent> Intents);
