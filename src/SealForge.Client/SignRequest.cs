namespace SealForge.Client;

public sealed class SignRequest
{
    public required SealForgeConnection Connection { get; init; }
    public required Guid AssignmentId { get; init; }
    public required string FileName { get; init; }
    public required Func<CancellationToken, ValueTask<Stream>> OpenArtifactStream { get; init; }
    public required Func<CancellationToken, ValueTask<Stream>> OpenDownloadStream { get; init; }
    public string? ClientCorrelationId { get; init; }
    public NupkgSelection InnerSelection { get; init; } = NupkgSelection.PackageOnly;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>
    /// Optional caller hook invoked after the downloaded bytes have been verified against outputSha256.
    /// It runs inside the same total timeout budget so local verification and atomic replacement are covered.
    /// </summary>
    public Func<SignResult, CancellationToken, ValueTask>? OnVerifiedAsync { get; init; }
}
