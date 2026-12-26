namespace SealForge.Client;

public enum SealForgeStage
{
    ListPermissions,
    SubmitJob,
    PollJob,
    DownloadArtifact,
    CancelJob
}

public enum SealForgeFailureKind
{
    InvalidRequest,
    Authentication,
    Permission,
    Api,
    Transport,
    AmbiguousSubmission,
    JobFailed,
    JobRejected,
    JobCancelled,
    JobExpired,
    Integrity,
    MissingOutputDigest,
    IncompleteDownload,
    SourceChanged,
    Timeout,
    UserCancelled
}

public enum CancelConfirmation
{
    NotAttempted,
    Confirmed,
    RejectedOrTerminal,
    FailedUnconfirmed
}

public sealed class SealForgeException : Exception
{
    public SealForgeException(
        SealForgeFailureKind kind,
        SealForgeStage stage,
        string safeMessage,
        Guid? jobId = null,
        int? httpStatusCode = null,
        string? errorCode = null,
        CancelConfirmation cancelConfirmation = CancelConfirmation.NotAttempted,
        bool submissionOutcomeUnknown = false,
        Exception? innerException = null,
        TimeSpan? retryAfter = null)
        : base(safeMessage, innerException)
    {
        Kind = kind;
        Stage = stage;
        SafeMessage = safeMessage;
        JobId = jobId;
        HttpStatusCode = httpStatusCode;
        ErrorCode = errorCode;
        CancelConfirmation = cancelConfirmation;
        SubmissionOutcomeUnknown = submissionOutcomeUnknown;
        RetryAfter = retryAfter;
    }

    public SealForgeFailureKind Kind { get; }
    public SealForgeStage Stage { get; }
    public string SafeMessage { get; }
    public Guid? JobId { get; }
    public int? HttpStatusCode { get; }
    public string? ErrorCode { get; }
    public CancelConfirmation CancelConfirmation { get; }
    public bool SubmissionOutcomeUnknown { get; }
    public TimeSpan? RetryAfter { get; }
}

public sealed record SigningPermission(
    Guid AssignmentId,
    string Name,
    bool RequiresAdminApproval,
    string CertificateLabel,
    string CertificateThumbprint,
    bool SupportsVsto = false);

public sealed record SigningPermissionList(
    IReadOnlyList<SigningPermission> Permissions,
    bool SupportsIdempotency,
    bool SupportsVsto = false);

public abstract record SignEvent;
public sealed record JobAcceptedEvent(Guid JobId, string Status, bool Replayed) : SignEvent;
public sealed record JobStatusEvent(Guid JobId, string Status) : SignEvent;

public sealed record SignResult(
    Guid JobId,
    string FinalStatus,
    string OutputSha256,
    string InputSha256,
    long InputLength,
    long OutputLength,
    string FileName,
    bool Replayed,
    bool SupportsIdempotency);

public sealed class SealForgeClientOptions
{
    public int MaxAttempts { get; init; } = 3;
    public TimeSpan RetryInitialDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan RetryMaxDelay { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan PollInitialDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan PollMaxDelay { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan CancelCleanupTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan DefaultTimeout { get; init; } = TimeSpan.FromMinutes(15);
    public string IdempotencyCapabilityHeader { get; init; } = "SealForge-Job-Idempotency";
    public string IdempotencyCapabilityValue { get; init; } = "v1";
    public string VstoCapabilityHeader { get; init; } = "SealForge-Vsto-Signing";
    public string VstoCapabilityValue { get; init; } = "v1";
}
