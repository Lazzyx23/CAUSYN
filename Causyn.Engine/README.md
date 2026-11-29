# Causyn.Engine

`Causyn.Engine` explains potential change impact from an explicitly authored dependency map. It targets .NET 10 and has no package dependencies. The library does no I/O and does not discover relationships.

## Try the Orders example

Copy `Examples/orders.json` from the source tree (or `examples/orders.json` from the package) into your working directory. In a console project referencing `Causyn.Engine`, use:

```csharp
using Causyn.Engine;

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

// This is a trusted, small local fixture. Bound reads at your own I/O boundary
// before allocating a buffer for externally supplied files or request bodies.
var bytes = await File.ReadAllBytesAsync("orders.json", stop.Token);
var load = DependencyMapReader.Load(bytes, stop.Token);
if (load.Snapshot is not { } snapshot)
{
    Console.Error.WriteLine($"{load.Status}: {load.Issue?.Code} at {load.Issue?.Location}");
    return;
}

var result = ImpactAnalyzer.AnalyzeImpact(snapshot, "orders-table", maxDepth: 6, cancellationToken: stop.Token);
if (result.Status != ImpactStatus.Success)
{
    Console.Error.WriteLine(result.Status);
    return;
}

foreach (var path in result.Paths)
    Console.WriteLine(string.Join(" -> ", path.Resources.Select(resource => resource.Name)));
Console.WriteLine($"{result.ReturnedPathCount} paths; capped: {result.ResultLimitReached}");

foreach (var link in snapshot.Links.Where(link => !link.PropagatesImpact))
    Console.WriteLine($"Inventory only: {link.From} -> {link.To} ({link.Kind})");
```

One of the five paths is `POST /orders → OrdersController → IOrderService → OrderService → OrdersDbContext → orders`. The route’s request and response DTOs are other dependencies of the route, not dependents of the table. The migration’s `modifies-schema` link identifies its affected table and remains visible in `snapshot.Links`; it does not create a runtime impact path. `Source` is a recorded reference such as `Program.cs`, not a file the library reads or verifies.

## Schema 1

The engine blueprint’s map shape is `schemaVersion`, `datasetId`, `resources`, and `dependencies`. The reader accepts strict UTF-8 JSON without a BOM, comments, trailing commas, duplicate keys, or unknown fields under schema 1. The first issue is reported with a code and location; invalid input never yields a partial snapshot. Array positions in locations are zero-based. JSON parser failures, including duplicate keys and excessive depth, are `MalformedJson`.

- Dataset and resource IDs use the existing tested grammar: an ASCII letter followed by up to 63 ASCII letters, digits, `_`, or `-`. Comparison is ordinal, with no trimming or case folding.
- A resource has `id`, `name`, `kind`, and `owner`, plus optional `description`. Original kinds: `application`, `service`, `database`, `external-api`. This package adds `endpoint`, `controller`, `interface`, `dto`, `db-context`, `table`, and `migration`. The Orders migration’s `name` records its migration identifier. Name, owner, and description are trimmed and limited to 100, 80, and 240 UTF-16 code units respectively; if supplied they must be nonempty.
- A dependency has `from`, `to`, `required` (explicit boolean), `source` (trimmed, 1–200 UTF-16 code units), and `lastVerifiedAt` (ISO 8601 with `T` and explicit `Z` or `±HH:mm`, exposed as UTC). A new optional `kind` defaults to `depends-on`, preserving existing draft maps. Both endpoints must exist; self-links are rejected. This extends the draft’s ordered-pair uniqueness to `(from, to, kind)`: two kinds can connect the same nodes and can yield separate paths with identical nodes and different edge evidence.
- Propagating kinds: `depends-on`, `handled-by`, `calls`, `configured-binding`, `accepts`, `returns`, `uses`, `connects-to`, and `reads-writes`. `configured-binding` is an explicit interface-to-implementation link for the recorded configuration. `modifies-schema` is inventory only. `required: false` is an optional dependency; it still propagates potential impact.
- Input limits: 1 MiB, JSON depth 16, 1–100 resources, and 0–300 links. Keep the input bytes stable until `Load` returns. The snapshot owns materialized data and may be reused across queries.

## Impact results

`A → B` means A depends on B for propagating links. The analyzer follows incoming links, returns dependent-first paths with aligned edge evidence, and never repeats a resource within one path. Depth counts edges and must be 1–6 (default 4). `TargetNotFound` is distinct from a successful empty result. Paths are unordered by contract. The result is capped at 100 paths and reports truncation only if it found another qualifying path. `AffectedResources` contains distinct starts of returned paths, sorted by ordinal ID; it can be partial when truncated. Both operations throw `OperationCanceledException` on cancellation. Results describe potential impact in the supplied map.
