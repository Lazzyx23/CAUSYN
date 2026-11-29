using System.Text;
using System.Text.Json;

namespace Causyn.Engine;

public enum MapLoadStatus
{
    Success,
    MalformedJson,
    UnsupportedSchemaVersion,
    LimitExceeded,
    InvalidMap
}

public enum MapIssueCode
{
    MalformedJson,
    UnsupportedSchemaVersion,
    LimitExceeded,
    MissingField,
    UnknownField,
    InvalidValue,
    InvalidIdentifier,
    DuplicateResourceId,
    DuplicateLink,
    UnknownResource,
    SelfLink
}

public sealed record MapIssue(MapIssueCode Code, string Location);

public sealed class MapLoadResult
{
    internal MapLoadResult(DependencySnapshot snapshot)
    {
        Status = MapLoadStatus.Success;
        Snapshot = snapshot;
    }

    internal MapLoadResult(MapLoadStatus status, MapIssueCode code, string location)
    {
        Status = status;
        Issue = new(code, location);
    }

    public MapLoadStatus Status { get; }
    public DependencySnapshot? Snapshot { get; }
    public MapIssue? Issue { get; }
}

public static class DependencyMapReader
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static MapLoadResult Load(ReadOnlyMemory<byte> utf8Json, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (utf8Json.Length > 1024 * 1024)
            return Finish(new(MapLoadStatus.LimitExceeded, MapIssueCode.LimitExceeded, "$"));

        try
        {
            // JsonDocument can defer UTF-8 decoding of property values.
            Utf8.GetCharCount(utf8Json.Span);
            using var document = JsonDocument.Parse(utf8Json, new JsonDocumentOptions
            {
                MaxDepth = 16,
                AllowDuplicateProperties = false
            });
            var root = document.RootElement;
            var version = Field(root, "schemaVersion", "$");
            if (version.ValueKind != JsonValueKind.Number ||
                version.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') >= 0)
                throw new MapException(MapIssueCode.InvalidValue, "$.schemaVersion");
            if (!version.TryGetInt32(out int schemaVersion) || schemaVersion != 1)
                return Finish(new(MapLoadStatus.UnsupportedSchemaVersion, MapIssueCode.UnsupportedSchemaVersion, "$.schemaVersion"));

            CheckFields(root, "$", "schemaVersion", "datasetId", "resources", "dependencies");
            string datasetId = Identifier(root, "datasetId", "$");
            var resources = ReadResources(root, cancellationToken);
            var links = ReadLinks(root, resources, cancellationToken);
            return Finish(new(new DependencySnapshot(datasetId, resources, links)));
        }
        catch (MapException error)
        {
            var status = error.Code == MapIssueCode.LimitExceeded ? MapLoadStatus.LimitExceeded : MapLoadStatus.InvalidMap;
            return Finish(new(status, error.Code, error.Location));
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            return Finish(new(MapLoadStatus.MalformedJson, MapIssueCode.MalformedJson, "$"));
        }

        MapLoadResult Finish(MapLoadResult result)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
    }

    private static List<Resource> ReadResources(JsonElement root, CancellationToken token)
    {
        var resources = new List<Resource>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Items(root, "resources", min: 1, max: 100))
        {
            token.ThrowIfCancellationRequested();
            string location = $"$.resources[{resources.Count}]";
            CheckFields(item, location, "id", "name", "kind", "owner", "description");
            string id = Identifier(item, "id", location);
            if (!ids.Add(id))
                throw new MapException(MapIssueCode.DuplicateResourceId, $"{location}.id");
            string kind = Text(item, "kind", location, 32, trim: false);
            if (kind is not ("application" or "service" or "database" or "external-api" or
                             "endpoint" or "controller" or "interface" or "dto" or "db-context" or "table" or "migration"))
                throw new MapException(MapIssueCode.InvalidValue, $"{location}.kind");
            resources.Add(new(id, Text(item, "name", location, 100), kind, Text(item, "owner", location, 80),
                item.TryGetProperty("description", out _) ? Text(item, "description", location, 240) : null));
        }
        return resources;
    }

    private static List<DependencyLink> ReadLinks(JsonElement root, List<Resource> resources, CancellationToken token)
    {
        var links = new List<DependencyLink>();
        var ids = resources.Select(resource => resource.Id).ToHashSet(StringComparer.Ordinal);
        var keys = new HashSet<(string From, string To, LinkKind Kind)>();
        foreach (var item in Items(root, "dependencies", min: 0, max: 300))
        {
            token.ThrowIfCancellationRequested();
            string location = $"$.dependencies[{links.Count}]";
            CheckFields(item, location, "from", "to", "kind", "required", "source", "lastVerifiedAt");
            string from = Identifier(item, "from", location);
            string to = Identifier(item, "to", location);
            if (!ids.Contains(from))
                throw new MapException(MapIssueCode.UnknownResource, $"{location}.from");
            if (!ids.Contains(to))
                throw new MapException(MapIssueCode.UnknownResource, $"{location}.to");
            if (from == to)
                throw new MapException(MapIssueCode.SelfLink, $"{location}.to");
            var kind = ReadLinkKind(item, location);
            if (!keys.Add((from, to, kind)))
                throw new MapException(MapIssueCode.DuplicateLink, location);
            var required = Field(item, "required", location).ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new MapException(MapIssueCode.InvalidValue, $"{location}.required")
            };
            links.Add(new(from, to, kind, required, Text(item, "source", location, 200), Timestamp(item, location)));
        }
        return links;
    }

    private static LinkKind ReadLinkKind(JsonElement item, string location)
    {
        if (!item.TryGetProperty("kind", out _))
            return LinkKind.DependsOn;

        return Text(item, "kind", location, 32, trim: false) switch
        {
            "depends-on" => LinkKind.DependsOn,
            "handled-by" => LinkKind.HandledBy,
            "calls" => LinkKind.Calls,
            "configured-binding" => LinkKind.ConfiguredBinding,
            "accepts" => LinkKind.Accepts,
            "returns" => LinkKind.Returns,
            "uses" => LinkKind.Uses,
            "connects-to" => LinkKind.ConnectsTo,
            "reads-writes" => LinkKind.ReadsWrites,
            "modifies-schema" => LinkKind.ModifiesSchema,
            _ => throw new MapException(MapIssueCode.InvalidValue, $"{location}.kind")
        };
    }

    private static DateTimeOffset Timestamp(JsonElement item, string location)
    {
        string text = Text(item, "lastVerifiedAt", location, 40, trim: false);
        bool explicitOffset = text.EndsWith('Z') || (text.Length >= 22 &&
            text[^6] is '+' or '-' && text[^3] == ':');
        if (explicitOffset && text.Length > 10 && text[10] == 'T' &&
            Field(item, "lastVerifiedAt", location).TryGetDateTimeOffset(out var timestamp))
            return timestamp.ToUniversalTime();

        throw new MapException(MapIssueCode.InvalidValue, $"{location}.lastVerifiedAt");
    }

    private static JsonElement.ArrayEnumerator Items(JsonElement root, string name, int min, int max)
    {
        var array = Field(root, name, "$");
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() < min)
            throw new MapException(MapIssueCode.InvalidValue, $"$.{name}");
        if (array.GetArrayLength() > max)
            throw new MapException(MapIssueCode.LimitExceeded, $"$.{name}");
        return array.EnumerateArray();
    }

    private static void CheckFields(JsonElement item, string location, params string[] allowed)
    {
        RequireObject(item, location);
        foreach (var property in item.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                throw new MapException(MapIssueCode.UnknownField, location);
        }
    }

    private static JsonElement Field(JsonElement item, string name, string location)
    {
        RequireObject(item, location);
        return item.TryGetProperty(name, out var value)
            ? value
            : throw new MapException(MapIssueCode.MissingField, $"{location}.{name}");
    }

    private static void RequireObject(JsonElement item, string location)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new MapException(MapIssueCode.InvalidValue, location);
    }

    private static string Identifier(JsonElement item, string name, string location)
    {
        var element = Field(item, name, location);
        string? value = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        return ResourceIdRules.IsValid(value)
            ? value
            : throw new MapException(MapIssueCode.InvalidIdentifier, $"{location}.{name}");
    }

    private static string Text(JsonElement item, string name, string location, int max, bool trim = true)
    {
        var element = Field(item, name, location);
        string? value = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        if (trim)
            value = value?.Trim();
        return value is { Length: > 0 } && value.Length <= max
            ? value
            : throw new MapException(MapIssueCode.InvalidValue, $"{location}.{name}");
    }

    private sealed class MapException(MapIssueCode code, string location) : Exception
    {
        internal MapIssueCode Code { get; } = code;
        internal string Location { get; } = location;
    }
}
