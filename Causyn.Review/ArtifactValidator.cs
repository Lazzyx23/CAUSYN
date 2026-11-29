using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Causyn.Review;

public static class ArtifactValidator
{
    private const int MaxArtifactBytes = 1024 * 1024;
    private const int MaxEvidenceItems = 256;
    private const int MaxEvidenceBytes = 4 * 1024 * 1024;
    private const int MaxSnapshotBytes = 32 * 1024 * 1024;
    private const int MaxExcerptBytes = 16 * 1024;
    private const int MaxCitations = 2048;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static ArtifactValidationResult Validate(
        ReadOnlyMemory<byte> artifact,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? evidenceSnapshot = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var issues = new List<ValidationIssue>();
        var citations = new List<CitationValidation>();
        bool? recordedComplete = null;

        ArtifactValidationResult Finish(ArtifactValidationStatus status)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(status, recordedComplete, issues, citations);
        }

        ArtifactValidationResult Reject(ArtifactValidationStatus status, ValidationCode code)
        {
            issues.Add(new(code));
            return Finish(status);
        }

        if (artifact.Length > MaxArtifactBytes)
            return Reject(ArtifactValidationStatus.LimitExceeded, ValidationCode.LimitExceeded);

        try
        {
            // JsonDocument can defer decoding strings, including fields we do not read.
            Utf8.GetCharCount(artifact.Span);
            using var document = JsonDocument.Parse(artifact, new JsonDocumentOptions
            {
                MaxDepth = 16,
                AllowDuplicateProperties = false
            });
            var root = document.RootElement;
            var schema = Field(root, "schemaVersion");
            if (schema.ValueKind != JsonValueKind.Number)
                throw new JsonException();
            string version = schema.GetRawText();
            if (version.AsSpan().IndexOfAny('.', 'e', 'E') >= 0)
                throw new JsonException();
            if (version != "1")
                return Reject(ArtifactValidationStatus.UnsupportedSchemaVersion, ValidationCode.UnsupportedSchemaVersion);

            var profile = Field(root, "reviewProfile");
            Text(profile, "id", 128);
            if (Field(profile, "revision").GetInt32() < 1)
                throw new JsonException();
            if (root.TryGetProperty("producer", out _))
                Text(root, "producer", 128);

            bool complete = Field(root, "complete").GetBoolean();
            if (!PhasesAreConsistent(root, complete, cancellationToken))
                issues.Add(new(ValidationCode.InconsistentPhases));

            var manifest = new Dictionary<string, Evidence>(StringComparer.Ordinal);
            var evidenceIndex = 0;
            foreach (var item in Array(root, "evidence", MaxEvidenceItems))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string id = Text(item, "id", 128);
                int length = Field(item, "byteLength").GetInt32();
                if (length < 0)
                    throw new JsonException();
                if (length > MaxEvidenceBytes)
                    throw new InputLimitException();
                string digest = Text(item, "sha256", 64);
                if (digest.Length != 64)
                    throw new JsonException();
                var evidence = new Evidence(evidenceIndex, length, Convert.FromHexString(digest));
                if (!manifest.TryAdd(id, evidence))
                    issues.Add(new(ValidationCode.DuplicateEvidenceId, EvidenceIndex: evidenceIndex));
                evidenceIndex++;
            }

            var references = ReadCitations(root, cancellationToken);
            recordedComplete = complete;
            if (issues.Exists(issue => issue.Code == ValidationCode.DuplicateEvidenceId))
                return Finish(ArtifactValidationStatus.Invalid);

            var snapshot = ReadSnapshot(evidenceSnapshot, cancellationToken);
            var mismatches = new HashSet<int>();
            foreach (var (id, evidence) in manifest)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (snapshot.TryGetValue(id, out var bytes) &&
                    (bytes.Length != evidence.Length ||
                     !SHA256.HashData(bytes.Span).AsSpan().SequenceEqual(evidence.Digest)))
                {
                    mismatches.Add(evidence.Index);
                    issues.Add(new(ValidationCode.EvidenceMismatch, EvidenceIndex: evidence.Index));
                }
            }

            foreach (var reference in references)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (status, code) = Replay(reference, manifest, snapshot, mismatches);
                citations.Add(new(reference.FindingIndex, reference.CitationIndex, status));
                if (code is { } issue)
                    issues.Add(new(issue, FindingIndex: reference.FindingIndex, CitationIndex: reference.CitationIndex));
            }
        }
        catch (InputLimitException)
        {
            return Reject(ArtifactValidationStatus.LimitExceeded, ValidationCode.LimitExceeded);
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException
                                          or EncoderFallbackException or DecoderFallbackException)
        {
            return Reject(ArtifactValidationStatus.MalformedArtifact, ValidationCode.MalformedArtifact);
        }

        if (issues.Exists(issue => issue.Code != ValidationCode.MissingEvidence))
            return Finish(ArtifactValidationStatus.Invalid);
        return Finish(issues.Count == 0 ? ArtifactValidationStatus.Valid : ArtifactValidationStatus.IncompleteReplay);
    }

    private static bool PhasesAreConsistent(JsonElement root, bool complete, CancellationToken token)
    {
        var required = new HashSet<string>(StringComparer.Ordinal);
        var consistent = true;
        foreach (var phase in Array(root, "requiredPhases", 64))
        {
            token.ThrowIfCancellationRequested();
            consistent &= required.Add(Text(phase, 128));
        }
        if (required.Count == 0)
            throw new JsonException();

        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var phase in Array(root, "phases", 64))
        {
            token.ThrowIfCancellationRequested();
            string outcome = Text(phase, "outcome", 16);
            if (outcome is not ("succeeded" or "failed" or "canceled" or "skipped"))
                throw new JsonException();
            consistent &= outcomes.TryAdd(Text(phase, "id", 128), outcome);
        }

        return consistent && (!complete || required.All(id =>
            outcomes.TryGetValue(id, out var outcome) && outcome == "succeeded"));
    }

    private static List<Citation> ReadCitations(JsonElement root, CancellationToken token)
    {
        var citations = new List<Citation>();
        var findingIndex = 0;
        foreach (var finding in Array(root, "findings", 256))
        {
            token.ThrowIfCancellationRequested();
            Text(finding, "claim", 4096);
            var citationIndex = 0;
            foreach (var citation in Array(finding, "citations", MaxCitations - citations.Count))
            {
                token.ThrowIfCancellationRequested();
                string id = Text(citation, "evidenceId", 128);
                var start = Field(citation, "start");
                var end = Field(citation, "end");
                byte[] excerpt = Utf8.GetBytes(Text(citation, "excerpt", MaxExcerptBytes));
                if (excerpt.Length > MaxExcerptBytes)
                    throw new InputLimitException();
                citations.Add(new(findingIndex, citationIndex++, id,
                    start.TryGetInt32(out int first) ? first : -1,
                    end.TryGetInt32(out int last) ? last : -1, excerpt));
            }
            findingIndex++;
        }
        return citations;
    }

    private static Dictionary<string, ReadOnlyMemory<byte>> ReadSnapshot(
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? supplied, CancellationToken token)
    {
        var snapshot = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        if (supplied is null)
            return snapshot;

        if (supplied.Count > MaxEvidenceItems)
            throw new InputLimitException();
        var remaining = MaxSnapshotBytes;
        foreach (var (id, bytes) in supplied)
        {
            token.ThrowIfCancellationRequested();
            if (snapshot.Count == MaxEvidenceItems || bytes.Length > MaxEvidenceBytes ||
                bytes.Length > remaining || id.Length > 128)
                throw new InputLimitException();
            if (!snapshot.TryAdd(id, bytes))
                throw new JsonException();
            remaining -= bytes.Length;
        }
        return snapshot;
    }

    private static (CitationStatus Status, ValidationCode? Code) Replay(
        Citation reference, Dictionary<string, Evidence> manifest,
        Dictionary<string, ReadOnlyMemory<byte>> snapshot, HashSet<int> mismatches)
    {
        if (!manifest.TryGetValue(reference.Id, out var evidence))
            return (CitationStatus.Invalid, ValidationCode.UnknownEvidenceId);
        if (reference.Start < 0 || reference.End <= reference.Start || reference.End > evidence.Length ||
            reference.End - reference.Start > MaxExcerptBytes)
            return (CitationStatus.Invalid, ValidationCode.InvalidRange);

        int length = reference.End - reference.Start;
        bool supplied = snapshot.TryGetValue(reference.Id, out var bytes);
        if (mismatches.Contains(evidence.Index))
            return (CitationStatus.EvidenceMismatch, ValidationCode.EvidenceMismatch);
        if (supplied)
        {
            var slice = bytes.Span.Slice(reference.Start, length);
            if (slice.SequenceEqual(reference.Excerpt))
                return (CitationStatus.SourceAnchored, null);
            try
            {
                Utf8.GetCharCount(slice);
            }
            catch (DecoderFallbackException)
            {
                return (CitationStatus.Invalid, ValidationCode.InvalidRange);
            }
            return (CitationStatus.ExcerptMismatch, ValidationCode.ExcerptMismatch);
        }
        return length == reference.Excerpt.Length
            ? (CitationStatus.MissingEvidence, ValidationCode.MissingEvidence)
            : (CitationStatus.ExcerptMismatch, ValidationCode.ExcerptMismatch);
    }

    private static JsonElement Field(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value : throw new JsonException();

    private static string Text(JsonElement element, string name, int maxLength) =>
        Text(Field(element, name), maxLength);

    private static string Text(JsonElement element, int maxLength)
    {
        string value = element.GetString() ?? throw new JsonException();
        if (value.Length == 0)
            throw new JsonException();
        if (value.Length > maxLength)
            throw new InputLimitException();
        return value;
    }

    private static JsonElement.ArrayEnumerator Array(JsonElement element, string name, int maxCount)
    {
        var array = Field(element, name);
        if (array.GetArrayLength() > maxCount)
            throw new InputLimitException();
        return array.EnumerateArray();
    }

    private sealed record Evidence(int Index, int Length, byte[] Digest);
    private sealed record Citation(int FindingIndex, int CitationIndex, string Id, int Start, int End, byte[] Excerpt);
    private sealed class InputLimitException : Exception;
}
