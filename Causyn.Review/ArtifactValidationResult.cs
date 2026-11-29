namespace Causyn.Review;

public enum ArtifactValidationStatus
{
    Valid,
    IncompleteReplay,
    Invalid,
    MalformedArtifact,
    UnsupportedSchemaVersion,
    LimitExceeded
}

public enum ArtifactProvenance
{
    Unauthenticated
}

public enum ValidationCode
{
    MalformedArtifact,
    UnsupportedSchemaVersion,
    LimitExceeded,
    DuplicateEvidenceId,
    InconsistentPhases,
    UnknownEvidenceId,
    InvalidRange,
    EvidenceMismatch,
    MissingEvidence,
    ExcerptMismatch
}

public enum CitationStatus
{
    SourceAnchored,
    Invalid,
    EvidenceMismatch,
    MissingEvidence,
    ExcerptMismatch
}

public sealed record ValidationIssue(
    ValidationCode Code, int? EvidenceIndex = null, int? FindingIndex = null, int? CitationIndex = null);

public sealed record CitationValidation(int FindingIndex, int CitationIndex, CitationStatus Status);

public sealed class ArtifactValidationResult
{
    internal ArtifactValidationResult(
        ArtifactValidationStatus status, bool? recordedComplete,
        List<ValidationIssue> issues, List<CitationValidation> citations)
    {
        Status = status;
        RecordedComplete = recordedComplete;
        Issues = issues.AsReadOnly();
        Citations = citations.AsReadOnly();
    }

    public ArtifactValidationStatus Status { get; }
    public ArtifactProvenance Provenance => ArtifactProvenance.Unauthenticated;
    public bool? RecordedComplete { get; }
    public IReadOnlyList<ValidationIssue> Issues { get; }
    public IReadOnlyList<CitationValidation> Citations { get; }
}
