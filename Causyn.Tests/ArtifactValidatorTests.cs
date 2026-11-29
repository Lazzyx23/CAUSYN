using System.Security.Cryptography;
using System.Text;
using Causyn.Review;

namespace Causyn.Tests;

public class ArtifactValidatorTests
{
    private static readonly byte[] Evidence = "é\r\nx\nz"u8.ToArray();
    private static readonly string Digest = Convert.ToHexString(SHA256.HashData(Evidence));

    [Theory]
    [InlineData("")]
    [InlineData("""
        "producer": "self-asserted",
        """)]
    public void ExactSnapshotAnchorsRepeatedCitationsWithoutAuthenticatingProducer(string producer)
    {
        var artifact = Artifact().Replace("\"complete\": true,", $"{producer} \"complete\": true,");
        var result = Validate(artifact, Snapshot(Evidence));

        Assert.Equal(ArtifactValidationStatus.Valid, result.Status);
        Assert.True(result.RecordedComplete);
        Assert.Equal(ArtifactProvenance.Unauthenticated, result.Provenance);
        Assert.Empty(result.Issues);
        Assert.Equal(new[]
        {
            new CitationValidation(0, 0, CitationStatus.SourceAnchored),
            new CitationValidation(0, 1, CitationStatus.SourceAnchored)
        }, result.Citations);
    }

    [Theory]
    [InlineData("{", ArtifactValidationStatus.MalformedArtifact, ValidationCode.MalformedArtifact)]
    [InlineData("""{"schemaVersion":2}""", ArtifactValidationStatus.UnsupportedSchemaVersion, ValidationCode.UnsupportedSchemaVersion)]
    [InlineData("""{"schemaVersion":2147483648}""", ArtifactValidationStatus.UnsupportedSchemaVersion, ValidationCode.UnsupportedSchemaVersion)]
    [InlineData("""{"schemaVersion":2,"schema\u0056ersion":1}""", ArtifactValidationStatus.MalformedArtifact, ValidationCode.MalformedArtifact)]
    [InlineData("""{"schemaVersion":2,"ignored":{"a":0,"a":1}}""", ArtifactValidationStatus.MalformedArtifact, ValidationCode.MalformedArtifact)]
    public void RejectsInvalidEnvelopes(string artifact, ArtifactValidationStatus status, ValidationCode code)
    {
        var result = Validate(artifact);
        Assert.Equal(status, result.Status);
        Assert.Equal(code, Assert.Single(result.Issues).Code);
    }

    [Fact]
    public void RejectsDuplicateEvidenceDefinitions()
    {
        var result = Validate(Artifact().Replace(ManifestEntry(), $"{ManifestEntry()}, {ManifestEntry()}"));
        Assert.Equal(ArtifactValidationStatus.Invalid, result.Status);
        Assert.Equal(new(ValidationCode.DuplicateEvidenceId, EvidenceIndex: 1), Assert.Single(result.Issues));
        Assert.Empty(result.Citations);
    }

    [Fact]
    public void RejectsInvalidUtf8EvenInIgnoredFields()
    {
        byte[] artifact = """{"schemaVersion":1,"ignored":"~"}"""u8.ToArray();
        artifact[Array.IndexOf(artifact, (byte)'~')] = 0xff;
        Assert.Equal(ArtifactValidationStatus.MalformedArtifact, ArtifactValidator.Validate(artifact).Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("""{"id":"inspect","outcome":"failed"}""")]
    [InlineData("""{"id":"inspect","outcome":"canceled"}""")]
    [InlineData("""{"id":"inspect","outcome":"skipped"}""")]
    public void CompleteRunsRequireSuccessfulRequiredPhases(string phase)
    {
        var artifact = Artifact().Replace("""{"id":"inspect","outcome":"succeeded"}""", phase);
        var invalid = Validate(artifact, Snapshot(Evidence));
        Assert.Equal(ArtifactValidationStatus.Invalid, invalid.Status);
        Assert.Equal(ValidationCode.InconsistentPhases, Assert.Single(invalid.Issues).Code);

        var incomplete = Validate(artifact.Replace("\"complete\": true", "\"complete\": false"), Snapshot(Evidence));
        Assert.Equal(ArtifactValidationStatus.Valid, incomplete.Status);
        Assert.False(incomplete.RecordedComplete);
    }

    [Fact]
    public void MissingEvidenceAndDigestMismatchAreDistinct()
    {
        var missing = Validate(Artifact());
        Assert.Equal(ArtifactValidationStatus.IncompleteReplay, missing.Status);
        Assert.All(missing.Citations, citation => Assert.Equal(CitationStatus.MissingEvidence, citation.Status));
        Assert.All(missing.Issues, issue => Assert.Equal(ValidationCode.MissingEvidence, issue.Code));

        var mismatch = Validate(Artifact(), Snapshot("é\nx\r\nz"u8.ToArray()));
        Assert.Equal(ArtifactValidationStatus.Invalid, mismatch.Status);
        Assert.All(mismatch.Citations, citation => Assert.Equal(CitationStatus.EvidenceMismatch, citation.Status));
        Assert.Contains(new(ValidationCode.EvidenceMismatch, EvidenceIndex: 0), mismatch.Issues);
    }

    [Theory]
    [InlineData("-1", "5", ValidationCode.InvalidRange)]
    [InlineData("0", "8", ValidationCode.InvalidRange)]
    [InlineData("0", "9223372036854775808", ValidationCode.InvalidRange)]
    [InlineData("4", "3", ValidationCode.InvalidRange)]
    [InlineData("0", "4", ValidationCode.ExcerptMismatch)]
    public void ChecksRangesAndExcerptLengthWithoutEvidence(string start, string end, ValidationCode code)
    {
        var result = Validate(Artifact().Replace("\"start\":0,\"end\":5", $"\"start\":{start},\"end\":{end}"));
        Assert.Equal(ArtifactValidationStatus.Invalid, result.Status);
        Assert.Contains(new(code, FindingIndex: 0, CitationIndex: 0), result.Issues);
        Assert.Equal(CitationStatus.MissingEvidence, result.Citations[1].Status);
    }

    [Fact]
    public void UnknownEvidenceIsRejectedEvenWhenSnapshotContainsIt()
    {
        var result = Validate(Artifact().Replace("\"evidenceId\":\"sample\"", "\"evidenceId\":\"other\""),
            new Dictionary<string, ReadOnlyMemory<byte>> { ["other"] = Evidence });
        Assert.Equal(ArtifactValidationStatus.Invalid, result.Status);
        Assert.All(result.Issues, issue => Assert.Equal(ValidationCode.UnknownEvidenceId, issue.Code));
    }

    [Theory]
    [InlineData("1", """\r\nx?""", CitationStatus.Invalid, ValidationCode.InvalidRange)]
    [InlineData("0", """é\n\rx""", CitationStatus.ExcerptMismatch, ValidationCode.ExcerptMismatch)]
    [InlineData("0", """e\u0301\r\nx""", CitationStatus.ExcerptMismatch, ValidationCode.ExcerptMismatch)]
    public void RejectsSplitUtf8AndDoesNotNormalizeExcerpts(
        string start, string excerpt, CitationStatus status, ValidationCode code)
    {
        var artifact = Artifact().Replace("""0,"end":5,"excerpt":"é\r\nx""", $"""{start},"end":5,"excerpt":"{excerpt}""");
        var result = Validate(artifact, Snapshot(Evidence));
        Assert.Equal(ArtifactValidationStatus.Invalid, result.Status);
        Assert.Equal(status, result.Citations[0].Status);
        Assert.Equal(code, Assert.Single(result.Issues).Code);
    }

    [Fact]
    public void BoundsArtifactDepthCollectionAndEvidenceSize()
    {
        Assert.Equal(ArtifactValidationStatus.LimitExceeded,
            ArtifactValidator.Validate(new byte[1024 * 1024 + 1]).Status);
        Assert.Equal(ArtifactValidationStatus.MalformedArtifact,
            Validate(new string('[', 17) + new string(']', 17)).Status);
        Assert.Equal(ArtifactValidationStatus.LimitExceeded,
            Validate(Artifact().Replace("\"evidence\": [", "\"evidence\": [" + string.Concat(Enumerable.Repeat("{},", 256)))).Status);
        Assert.Equal(ArtifactValidationStatus.LimitExceeded,
            Validate(Artifact(), Snapshot(new byte[4 * 1024 * 1024 + 1])).Status);
        Assert.Equal(ArtifactValidationStatus.LimitExceeded,
            Validate(Artifact().Replace("\"byteLength\":7", "\"byteLength\":4194305")).Status);

        var items = Enumerable.Range(0, 9).ToDictionary(i => i.ToString(),
            _ => (ReadOnlyMemory<byte>)new byte[4 * 1024 * 1024]);
        Assert.Equal(ArtifactValidationStatus.LimitExceeded, Validate(Artifact(), items).Status);
    }

    [Fact]
    public void CancellationThrowsInsteadOfReturningACompletedResult()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var error = Assert.Throws<OperationCanceledException>(() =>
            ArtifactValidator.Validate(Encoding.UTF8.GetBytes(Artifact()), Snapshot(Evidence), source.Token));
        Assert.Equal(source.Token, error.CancellationToken);
    }

    private static ArtifactValidationResult Validate(string artifact,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? snapshot = null) =>
        ArtifactValidator.Validate(Encoding.UTF8.GetBytes(artifact), snapshot);

    private static Dictionary<string, ReadOnlyMemory<byte>> Snapshot(byte[] bytes) => new() { ["sample"] = bytes };

    private static string ManifestEntry() =>
        $$"""{"id":"sample","byteLength":{{Evidence.Length}},"sha256":"{{Digest}}"}""";

    private static string Artifact() => $$"""
        {
          "schemaVersion": 1,
          "reviewProfile": {"id":"sample-policy","revision":4},
          "complete": true,
          "requiredPhases": ["inspect"],
          "phases": [{"id":"inspect","outcome":"succeeded"}],
          "evidence": [{{ManifestEntry()}}],
          "findings": [{"claim":"The sample uses mixed line endings.","citations":[
            {"evidenceId":"sample","start":0,"end":5,"excerpt":"é\r\nx"},
            {"evidenceId":"sample","start":5,"end":7,"excerpt":"\nz"}
          ]}]
        }
        """;
}
