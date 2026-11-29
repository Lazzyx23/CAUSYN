using System.Collections.Frozen;

namespace Causyn.Engine;

public sealed record Resource(string Id, string Name, string Kind, string Owner, string? Description);

public enum LinkKind
{
    DependsOn,
    HandledBy,
    Calls,
    ConfiguredBinding,
    Accepts,
    Returns,
    Uses,
    ConnectsTo,
    ReadsWrites,
    ModifiesSchema
}

public sealed record DependencyLink(
    string From, string To, LinkKind Kind, bool Required, string Source, DateTimeOffset LastVerifiedAt)
{
    public bool PropagatesImpact => Kind is LinkKind.DependsOn or LinkKind.HandledBy or LinkKind.Calls
        or LinkKind.ConfiguredBinding or LinkKind.Accepts or LinkKind.Returns or LinkKind.Uses
        or LinkKind.ConnectsTo or LinkKind.ReadsWrites;
}

public sealed class DependencySnapshot
{
    private readonly FrozenDictionary<string, Resource> byId;
    private readonly FrozenDictionary<string, DependencyLink[]> incoming;

    internal DependencySnapshot(string datasetId, List<Resource> resources, List<DependencyLink> links)
    {
        DatasetId = datasetId;
        Resources = resources.AsReadOnly();
        Links = links.AsReadOnly();
        byId = resources.ToFrozenDictionary(resource => resource.Id, StringComparer.Ordinal);
        incoming = links.Where(link => link.PropagatesImpact)
            .GroupBy(link => link.To, StringComparer.Ordinal)
            .ToFrozenDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
    }

    public string DatasetId { get; }
    public IReadOnlyList<Resource> Resources { get; }
    public IReadOnlyList<DependencyLink> Links { get; }

    internal bool Contains(string id) => byId.ContainsKey(id);
    internal Resource ResourceById(string id) => byId[id];
    internal ReadOnlySpan<DependencyLink> Incoming(string id) => incoming.GetValueOrDefault(id);
}
