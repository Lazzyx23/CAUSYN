namespace Causyn.Engine;

public enum ImpactStatus
{
    Success,
    InvalidTargetId,
    InvalidDepth,
    TargetNotFound
}

public sealed class ImpactPath
{
    internal ImpactPath(Resource[] resources, DependencyLink[] links)
    {
        Resources = Array.AsReadOnly(resources);
        Links = Array.AsReadOnly(links);
    }

    public IReadOnlyList<Resource> Resources { get; }
    public IReadOnlyList<DependencyLink> Links { get; }
}

public sealed class ImpactResult
{
    internal ImpactResult(ImpactStatus status, string datasetId, string? targetId, int maxDepth,
        List<ImpactPath> paths, bool resultLimitReached)
    {
        Status = status;
        DatasetId = datasetId;
        TargetId = targetId;
        MaxDepth = maxDepth;
        Paths = paths.AsReadOnly();
        AffectedResources = Array.AsReadOnly(paths.Select(path => path.Resources[0])
            .DistinctBy(resource => resource.Id, StringComparer.Ordinal)
            .OrderBy(resource => resource.Id, StringComparer.Ordinal)
            .ToArray());
        ResultLimitReached = resultLimitReached;
    }

    public ImpactStatus Status { get; }
    public string DatasetId { get; }
    public string? TargetId { get; }
    public int MaxDepth { get; }
    public IReadOnlyList<ImpactPath> Paths { get; }
    public IReadOnlyList<Resource> AffectedResources { get; }
    public int ReturnedPathCount => Paths.Count;
    public int ReturnedResourceCount => AffectedResources.Count;
    public bool ResultLimitReached { get; }
}

public static class ImpactAnalyzer
{
    private const int PathLimit = 100;

    public static ImpactResult AnalyzeImpact(
        DependencySnapshot snapshot, string? targetId, int maxDepth = 4, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(snapshot);
        var paths = new List<ImpactPath>();
        if (maxDepth is < 1 or > 6)
            return new(ImpactStatus.InvalidDepth, snapshot.DatasetId, targetId, maxDepth, paths, false);
        if (!ResourceIdRules.IsValid(targetId))
            return new(ImpactStatus.InvalidTargetId, snapshot.DatasetId, targetId, maxDepth, paths, false);
        if (!snapshot.Contains(targetId))
            return new(ImpactStatus.TargetNotFound, snapshot.DatasetId, targetId, maxDepth, paths, false);

        var onPath = new HashSet<string>(StringComparer.Ordinal) { targetId };
        var reverseLinks = new List<DependencyLink>(maxDepth);
        bool truncated = Walk(targetId);
        var result = new ImpactResult(ImpactStatus.Success, snapshot.DatasetId, targetId, maxDepth, paths, truncated);
        cancellationToken.ThrowIfCancellationRequested();
        return result;

        bool Walk(string current)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var link in snapshot.Incoming(current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!onPath.Add(link.From))
                    continue;
                if (paths.Count == PathLimit)
                    return true;

                reverseLinks.Add(link);
                var links = reverseLinks.ToArray();
                Array.Reverse(links);
                var resources = new Resource[links.Length + 1];
                for (int index = 0; index < links.Length; index++)
                    resources[index] = snapshot.ResourceById(links[index].From);
                resources[^1] = snapshot.ResourceById(targetId);
                paths.Add(new(resources, links));

                if (reverseLinks.Count < maxDepth && Walk(link.From))
                    return true;
                reverseLinks.RemoveAt(reverseLinks.Count - 1);
                onPath.Remove(link.From);
            }
            return false;
        }
    }
}
