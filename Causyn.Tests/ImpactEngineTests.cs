using System.Text;
using System.Text.Json;
using Causyn.Engine;

namespace Causyn.Tests;

public class ImpactEngineTests
{
    [Fact]
    public void OrdersMapExplainsImpactAndKeepsInventoryInspectable()
    {
        var snapshot = Snapshot(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Examples", "orders.json")));
        var result = ImpactAnalyzer.AnalyzeImpact(snapshot, "orders-table", maxDepth: 6);

        Assert.Equal(ImpactStatus.Success, result.Status);
        Assert.Equal("orders-example", result.DatasetId);
        Assert.Equal(5, result.ReturnedPathCount);
        Assert.Equal(5, result.ReturnedResourceCount);
        Assert.False(result.ResultLimitReached);
        var route = Assert.Single(result.Paths, path => path.Resources[0].Id == "post-orders");
        Assert.Equal(new[]
        {
            "post-orders", "orders-controller", "order-service-contract", "order-service", "orders-context", "orders-table"
        }, route.Resources.Select(resource => resource.Id));
        Assert.Equal(new[] { LinkKind.HandledBy, LinkKind.Calls, LinkKind.ConfiguredBinding, LinkKind.Uses, LinkKind.ReadsWrites },
            route.Links.Select(link => link.Kind));
        Assert.Equal("Program.cs", route.Links[2].Source);
        AssertAligned(result);
        Assert.DoesNotContain(result.AffectedResources, r =>
            r.Id is "create-order-request" or "order-response" or "orders-db" or "add-orders-migration");
        var migration = Assert.Single(snapshot.Links, link => !link.PropagatesImpact);
        Assert.Equal(LinkKind.ModifiesSchema, migration.Kind);
        Assert.Equal("orders-table", migration.To);
        Assert.Equal("20261127090000_AddOrders", Assert.Single(snapshot.Resources, r => r.Id == migration.From).Name);
        var requestImpact = ImpactAnalyzer.AnalyzeImpact(snapshot, "create-order-request");
        Assert.Equal("post-orders", Assert.Single(requestImpact.AffectedResources).Id);
    }

    [Fact]
    public void DiamondKeepsBothExplanationsAndOptionalEdgeEvidence()
    {
        var snapshot = Snapshot(Map(["a", "b", "c", "t"], [Link("a", "b"), Link("a", "c"), Link("b", "t"), Link("c", "t")]));
        var result = ImpactAnalyzer.AnalyzeImpact(snapshot, "t", maxDepth: 2);

        Assert.Equal(4, result.ReturnedPathCount);
        Assert.Equal(new[] { "a", "b", "c" }, result.AffectedResources.Select(resource => resource.Id));
        Assert.Equal(new[] { "b", "c" }, result.Paths.Where(path => path.Resources[0].Id == "a")
            .Select(path => path.Resources[1].Id).Order(StringComparer.Ordinal));
        AssertAligned(result);
        Assert.All(result.Paths.SelectMany(path => path.Links), link =>
        {
            Assert.False(link.Required);
            Assert.Equal(LinkKind.DependsOn, link.Kind);
            Assert.Equal(new DateTimeOffset(2026, 9, 30, 8, 0, 0, TimeSpan.Zero), link.LastVerifiedAt);
        });
        Assert.Equal(2, ImpactAnalyzer.AnalyzeImpact(snapshot, "t", maxDepth: 1).ReturnedPathCount);
    }

    [Fact]
    public void ParallelLinkKindsKeepDistinctEdgeEvidence()
    {
        var snapshot = Snapshot(Map(["a", "t"], [Link("a", "t", "accepts"), Link("a", "t", "returns")]));
        var result = ImpactAnalyzer.AnalyzeImpact(snapshot, "t");
        Assert.Equal(2, result.ReturnedPathCount);
        Assert.Equal(1, result.ReturnedResourceCount);
        Assert.Contains(result.Paths, path => path.Links[0].Kind == LinkKind.Accepts);
        Assert.Contains(result.Paths, path => path.Links[0].Kind == LinkKind.Returns);
        AssertAligned(result);
    }

    [Fact]
    public void CycleDoesNotRevisitTargetAndIsolatedTargetIsNotMissing()
    {
        var snapshot = Snapshot(Map(["a", "b", "Isolated"], [Link("a", "b"), Link("b", "a")]));
        var result = ImpactAnalyzer.AnalyzeImpact(snapshot, "a", maxDepth: 6);
        Assert.Equal(new[] { "b", "a" }, Assert.Single(result.Paths).Resources.Select(resource => resource.Id));

        var isolated = ImpactAnalyzer.AnalyzeImpact(snapshot, "Isolated");
        Assert.Equal(ImpactStatus.Success, isolated.Status);
        Assert.Empty(isolated.Paths);
        Assert.Equal(4, isolated.MaxDepth);
        Assert.Equal(ImpactStatus.TargetNotFound, ImpactAnalyzer.AnalyzeImpact(snapshot, "isolated").Status);
        Assert.Equal(ImpactStatus.InvalidTargetId, ImpactAnalyzer.AnalyzeImpact(snapshot, "bad id").Status);
        Assert.Equal(ImpactStatus.InvalidDepth, ImpactAnalyzer.AnalyzeImpact(snapshot, "a", maxDepth: 7).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProvesTruncationOnlyWhenAnotherQualifyingPathExists(bool addSentinel)
    {
        var intermediate = Enumerable.Range(1, 10).Select(n => $"i{n}").ToArray();
        var upstream = Enumerable.Range(1, 9).Select(n => $"u{n}").ToArray();
        var links = intermediate.Select(id => Link(id, "t"))
            .Concat(upstream.SelectMany(source => intermediate.Select(target => Link(source, target)))).ToList();
        if (addSentinel)
            links.Add(Link("extra", intermediate[0]));
        var snapshot = Snapshot(Map(["t", "extra", .. intermediate, .. upstream], links));
        var result = ImpactAnalyzer.AnalyzeImpact(snapshot, "t", maxDepth: 2);

        Assert.Equal(100, result.ReturnedPathCount);
        Assert.Equal(addSentinel, result.ResultLimitReached);
        AssertAligned(result);
    }

    [Theory]
    [InlineData("{", MapLoadStatus.MalformedJson, MapIssueCode.MalformedJson, "$")]
    [InlineData("""{"schemaVersion":1,"schema\u0056ersion":2}""", MapLoadStatus.MalformedJson, MapIssueCode.MalformedJson, "$")]
    [InlineData("""{"schemaVersion":2,"extension":{"x":1,"x":2}}""", MapLoadStatus.MalformedJson, MapIssueCode.MalformedJson, "$")]
    [InlineData("""{"schemaVersion":2,"extension":null}""", MapLoadStatus.UnsupportedSchemaVersion, MapIssueCode.UnsupportedSchemaVersion, "$.schemaVersion")]
    [InlineData("""{"schemaVersion":2147483648}""", MapLoadStatus.UnsupportedSchemaVersion, MapIssueCode.UnsupportedSchemaVersion, "$.schemaVersion")]
    [InlineData("""{"schemaVersion":1.0}""", MapLoadStatus.InvalidMap, MapIssueCode.InvalidValue, "$.schemaVersion")]
    [InlineData("""{"schemaVersion":1,"unknown":true}""", MapLoadStatus.InvalidMap, MapIssueCode.UnknownField, "$")]
    [InlineData("""{"schemaVersion":1,"datasetId":"demo","resources":[null]}""", MapLoadStatus.InvalidMap, MapIssueCode.InvalidValue, "$.resources[0]")]
    public void RejectsMalformedOrUnknownMaps(string json, MapLoadStatus status, MapIssueCode code, string location)
    {
        var result = DependencyMapReader.Load(Encoding.UTF8.GetBytes(json));
        Assert.Equal(status, result.Status);
        Assert.Null(result.Snapshot);
        Assert.Equal(new MapIssue(code, location), result.Issue);
    }

    [Fact]
    public void RejectsBrokenReferencesAndDuplicateDefinitions()
    {
        Assert.Equal(new MapIssue(MapIssueCode.DuplicateResourceId, "$.resources[1].id"),
            DependencyMapReader.Load(Map(["a", "a"], [])).Issue);
        Assert.Equal(new MapIssue(MapIssueCode.UnknownResource, "$.dependencies[0].to"),
            DependencyMapReader.Load(Map(["a"], [Link("a", "missing")])).Issue);
        Assert.Equal(new MapIssue(MapIssueCode.SelfLink, "$.dependencies[0].to"),
            DependencyMapReader.Load(Map(["a"], [Link("a", "a")])).Issue);
        Assert.Equal(new MapIssue(MapIssueCode.DuplicateLink, "$.dependencies[1]"),
            DependencyMapReader.Load(Map(["a", "b"], [Link("a", "b"), Link("a", "b", "depends-on")])).Issue);
    }

    [Fact]
    public void RejectsExcessiveBytesResourcesAndLinks()
    {
        Assert.Equal(MapLoadStatus.LimitExceeded, DependencyMapReader.Load(new byte[1024 * 1024 + 1]).Status);
        Assert.Equal(MapLoadStatus.LimitExceeded, DependencyMapReader.Load(Map(Enumerable.Repeat("a", 101), [])).Status);
        Assert.Equal(MapLoadStatus.LimitExceeded,
            DependencyMapReader.Load(Map(["a", "b"], Enumerable.Repeat(Link("a", "b"), 301))).Status);
    }

    [Fact]
    public void SnapshotDoesNotRetainCallerBuffer()
    {
        var bytes = Map(["a", "t"], [Link("a", "t")]);
        var snapshot = Snapshot(bytes);
        Array.Clear(bytes);
        Assert.Equal("a", Assert.Single(ImpactAnalyzer.AnalyzeImpact(snapshot, "t").AffectedResources).Id);
    }

    [Fact]
    public void CancellationThrowsForBothOperations()
    {
        var bytes = Map(["t"], []);
        var snapshot = Snapshot(bytes);
        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.Equal(source.Token, Assert.Throws<OperationCanceledException>(() =>
            DependencyMapReader.Load(bytes, source.Token)).CancellationToken);
        Assert.Equal(source.Token, Assert.Throws<OperationCanceledException>(() =>
            ImpactAnalyzer.AnalyzeImpact(snapshot, "t", cancellationToken: source.Token)).CancellationToken);
    }

    private static void AssertAligned(ImpactResult result)
    {
        foreach (var path in result.Paths)
        {
            Assert.Equal(result.TargetId, path.Resources[^1].Id);
            Assert.Equal(path.Resources.Count - 1, path.Links.Count);
            Assert.Equal(path.Resources.Count, path.Resources.Select(resource => resource.Id).Distinct().Count());
            for (int index = 0; index < path.Links.Count; index++)
            {
                Assert.Equal(path.Resources[index].Id, path.Links[index].From);
                Assert.Equal(path.Resources[index + 1].Id, path.Links[index].To);
            }
        }
    }

    private static DependencySnapshot Snapshot(byte[] bytes)
    {
        var result = DependencyMapReader.Load(bytes);
        Assert.True(result.Status == MapLoadStatus.Success, result.Issue?.ToString());
        return Assert.IsType<DependencySnapshot>(result.Snapshot);
    }

    private static byte[] Map(IEnumerable<string> ids, IEnumerable<object> links) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            datasetId = "synthetic",
            resources = ids.Select(id => new { id, name = id, kind = "service", owner = "test" }),
            dependencies = links
        });

    private static Dictionary<string, object> Link(string from, string to, string? kind = null)
    {
        var link = new Dictionary<string, object>
        {
            ["from"] = from,
            ["to"] = to,
            ["required"] = false,
            ["source"] = "manual:test",
            ["lastVerifiedAt"] = "2026-09-30T10:00:00+02:00"
        };
        if (kind is not null)
            link["kind"] = kind;
        return link;
    }
}
