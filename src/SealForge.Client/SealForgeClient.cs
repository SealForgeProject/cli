using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SealForge.Client;

public sealed class SealForgeClient
{
    private static readonly HashSet<string> KnownStatuses = new(StringComparer.Ordinal)
    {
        "Created", "Queued", "Processing", "PendingApproval", "AwaitingPin",
        "BlockedByTokenState", "ReadyForDownload", "Failed", "Rejected",
        "Cancelled", "Expired"
    };

    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly SealForgeClientOptions _options;

    public SealForgeClient(HttpClient httpClient, TimeProvider? timeProvider = null, SealForgeClientOptions? options = null)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _time = timeProvider ?? TimeProvider.System;
        _options = options ?? new SealForgeClientOptions();
        if (_options.MaxAttempts < 1) throw new ArgumentException("MaxAttempts must be positive.", nameof(options));
        if (_options.RetryInitialDelay < TimeSpan.Zero || _options.RetryMaxDelay < TimeSpan.Zero
            || _options.PollInitialDelay < TimeSpan.Zero || _options.PollMaxDelay < TimeSpan.Zero)
            throw new ArgumentException("Delay options must not be negative.", nameof(options));
        if (_options.CancelCleanupTimeout <= TimeSpan.Zero)
            throw new ArgumentException("CancelCleanupTimeout must be positive.", nameof(options));
    }

    public static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            Expect100ContinueTimeout = TimeSpan.Zero
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<SigningPermissionList> GetSigningPermissionsAsync(
        SealForgeConnection connection,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var effectiveTimeout = timeout ?? _options.DefaultTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
            throw new SealForgeException(SealForgeFailureKind.InvalidRequest, SealForgeStage.ListPermissions, "Timeout must be positive.");

        var deadline = _time.GetUtcNow() + effectiveTimeout;
        using var timeoutCts = new CancellationTokenSource(effectiveTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            return await ListPermissionsCoreAsync(
                connection, deadline, linked.Token, timeoutCts.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new SealForgeException(SealForgeFailureKind.UserCancelled, SealForgeStage.ListPermissions,
                "Listing signing permissions was cancelled by the user.");
        }
        catch (OperationCanceledException)
        {
            throw new SealForgeException(SealForgeFailureKind.Timeout, SealForgeStage.ListPermissions,
                $"Listing signing permissions timed out after {FormatDuration(effectiveTimeout)}.");
        }
        catch (BudgetExceededException ex)
        {
            throw new SealForgeException(SealForgeFailureKind.Timeout, SealForgeStage.ListPermissions,
                $"Listing signing permissions timed out: {ex.SafeReason}");
        }
    }

    public async Task<SignResult> SignAsync(
        SignRequest request,
        Action<SignEvent>? onEvent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateSignRequest(request);

        var deadline = _time.GetUtcNow() + request.Timeout;
        using var timeoutCts = new CancellationTokenSource(request.Timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var mainToken = linked.Token;
        var timeoutToken = timeoutCts.Token;

        Guid? trackedJobId = null;
        string? lastStatus = null;
        var submissionMayBeUnknown = false;
        var stage = SealForgeStage.ListPermissions;
        try
        {
            var permissions = await ListPermissionsCoreAsync(
                request.Connection, deadline, mainToken, timeoutToken, cancellationToken).ConfigureAwait(false);
            var selectedPermission = permissions.Permissions.FirstOrDefault(p => p.AssignmentId == request.AssignmentId);
            if (selectedPermission is null)
            {
                throw new SealForgeException(
                    SealForgeFailureKind.Permission,
                    SealForgeStage.ListPermissions,
                    "The selected signing permission is not available to this API client.",
                    httpStatusCode: 200);
            }
            if (ServerEndpoint.IsVstoBundle(request.FileName))
            {
                if (!permissions.SupportsVsto)
                {
                    throw new SealForgeException(
                        SealForgeFailureKind.Api,
                        SealForgeStage.ListPermissions,
                        $"The server does not advertise VSTO signing support ({_options.VstoCapabilityHeader}: {_options.VstoCapabilityValue}); update the server before signing a .vsto.zip bundle.",
                        httpStatusCode: 200);
                }
                if (!selectedPermission.SupportsVsto)
                {
                    throw new SealForgeException(
                        SealForgeFailureKind.Permission,
                        SealForgeStage.ListPermissions,
                        "The selected signing permission does not support VSTO signing. Enable 'Support VSTO signing' for an RSA certificate in Signing Permissions, or select another permission with 'sealforge configure'.",
                        httpStatusCode: 200);
                }
            }

            stage = SealForgeStage.SubmitJob;
            var snapshot = await SnapshotSourceAsync(request.OpenArtifactStream, mainToken, cancellationToken).ConfigureAwait(false);
            if (snapshot.Length == 0)
                throw new SealForgeException(SealForgeFailureKind.Integrity, SealForgeStage.SubmitJob, "Artifact source is empty.");

            var supportsIdempotency = permissions.SupportsIdempotency;
            var idempotencyKey = supportsIdempotency ? Guid.NewGuid().ToString("D") : null;
            submissionMayBeUnknown = true;
            var submission = await SubmitAsync(
                request, snapshot, idempotencyKey, deadline, mainToken, timeoutToken, cancellationToken).ConfigureAwait(false);
            trackedJobId = submission.JobId;
            submissionMayBeUnknown = false;
            lastStatus = submission.InitialStatus;
            onEvent?.Invoke(new JobAcceptedEvent(submission.JobId, submission.InitialStatus, submission.Replayed));

            stage = SealForgeStage.PollJob;
            var pollDelay = _options.PollInitialDelay;
            while (true)
            {
                var statusResponse = await GetStatusAsync(
                    request.Connection, trackedJobId.Value, deadline, mainToken, timeoutToken, cancellationToken).ConfigureAwait(false);

                if (statusResponse.JobId != trackedJobId.Value)
                {
                    throw new SealForgeException(
                        SealForgeFailureKind.Api,
                        SealForgeStage.PollJob,
                        $"Status response jobId did not match the submitted job {trackedJobId.Value:D}.",
                        jobId: trackedJobId,
                        httpStatusCode: 200);
                }
                if (!KnownStatuses.Contains(statusResponse.Status))
                {
                    throw new SealForgeException(
                        SealForgeFailureKind.Api,
                        SealForgeStage.PollJob,
                        $"Server returned an unknown job status for job {trackedJobId.Value:D}.",
                        jobId: trackedJobId,
                        httpStatusCode: 200);
                }

                var changed = !string.Equals(statusResponse.Status, lastStatus, StringComparison.Ordinal);
                if (changed)
                {
                    lastStatus = statusResponse.Status;
                    onEvent?.Invoke(new JobStatusEvent(trackedJobId.Value, statusResponse.Status));
                }

                switch (statusResponse.Status)
                {
                    case "ReadyForDownload":
                        if (!IsValidSha256(statusResponse.OutputSha256))
                        {
                            throw new SealForgeException(
                                SealForgeFailureKind.MissingOutputDigest,
                                SealForgeStage.PollJob,
                                $"Server did not provide a valid outputSha256 for job {trackedJobId.Value:D}; the signed output was not verified or installed.",
                                jobId: trackedJobId,
                                httpStatusCode: 200);
                        }

                        stage = SealForgeStage.DownloadArtifact;
                        var download = await DownloadAsync(
                            request, trackedJobId.Value, statusResponse.OutputSha256!, deadline,
                            mainToken, timeoutToken, cancellationToken).ConfigureAwait(false);

                        var result = new SignResult(
                            trackedJobId.Value,
                            statusResponse.Status,
                            download.Sha256,
                            snapshot.Sha256,
                            snapshot.Length,
                            download.Length,
                            request.FileName,
                            submission.Replayed,
                            supportsIdempotency);
                        if (request.OnVerifiedAsync is not null)
                            await request.OnVerifiedAsync(result, mainToken).ConfigureAwait(false);
                        return result;

                    case "Failed":
                        throw JobTerminalFailure(SealForgeFailureKind.JobFailed, "failed", trackedJobId.Value, statusResponse);
                    case "Rejected":
                        throw JobTerminalFailure(SealForgeFailureKind.JobRejected, "was rejected", trackedJobId.Value, statusResponse);
                    case "Cancelled":
                        throw JobTerminalFailure(SealForgeFailureKind.JobCancelled, "was cancelled", trackedJobId.Value, statusResponse);
                    case "Expired":
                        throw JobTerminalFailure(SealForgeFailureKind.JobExpired, "expired", trackedJobId.Value, statusResponse);
                    default:
                        break;
                }

                if (changed) pollDelay = _options.PollInitialDelay;
                var waitDelay = pollDelay;
                if (TryParseRetryAfter(statusResponse.RetryAfterValues, out var retryAfter) && retryAfter > waitDelay)
                    waitDelay = retryAfter;

                await WaitAsync(waitDelay, deadline, mainToken, timeoutToken, cancellationToken).ConfigureAwait(false);
                pollDelay = IncreaseDelay(pollDelay, _options.PollMaxDelay);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var cancel = await AttemptCancelAsync(request.Connection, trackedJobId, lastStatus).ConfigureAwait(false);
            throw CancelledByUser(stage, trackedJobId, cancel, submissionMayBeUnknown && trackedJobId is null);
        }
        catch (OperationCanceledException) when (timeoutToken.IsCancellationRequested)
        {
            var cancel = await AttemptCancelAsync(request.Connection, trackedJobId, lastStatus).ConfigureAwait(false);
            throw TimedOut(stage, trackedJobId, request.Timeout, cancel, null, submissionMayBeUnknown && trackedJobId is null);
        }
        catch (BudgetExceededException ex)
        {
            var cancel = await AttemptCancelAsync(request.Connection, trackedJobId, lastStatus).ConfigureAwait(false);
            throw TimedOut(stage, trackedJobId, request.Timeout, cancel, ex.SafeReason, submissionMayBeUnknown && trackedJobId is null);
        }
    }

    private static void ValidateSignRequest(SignRequest request)
    {
        ArgumentNullException.ThrowIfNull(request.Connection);
        if (request.AssignmentId == Guid.Empty)
            throw new SealForgeException(SealForgeFailureKind.InvalidRequest, SealForgeStage.SubmitJob, "A non-zero assignmentId is required.");
        if (string.IsNullOrWhiteSpace(request.FileName) || request.FileName is "." or "..")
            throw new SealForgeException(SealForgeFailureKind.InvalidRequest, SealForgeStage.SubmitJob, "A file name is required.");
        if (request.FileName.Contains('/') || request.FileName.Contains('\\') || request.FileName.Any(char.IsControl))
            throw new SealForgeException(SealForgeFailureKind.InvalidRequest, SealForgeStage.SubmitJob, "File name must be a name without a path.");
        if (!ServerEndpoint.IsSupportedArtifactExtension(request.FileName))
            throw new SealForgeException(SealForgeFailureKind.InvalidRequest, SealForgeStage.SubmitJob, "Unsupported artifact extension.");
        if (request.ClientCorrelationId is { Length: > 255 })
            throw new SealForgeException(SealForgeFailureKind.InvalidRequest, SealForgeStage.SubmitJob, "clientCorrelationId must not exceed 255 characters.");
        if (request.Timeout <= TimeSpan.Zero)
            throw new SealForgeException(SealForgeFailureKind.InvalidRequest, SealForgeStage.SubmitJob, "Timeout must be positive.");
        if (request.OpenArtifactStream is null || request.OpenDownloadStream is null)
            throw new SealForgeException(SealForgeFailureKind.InvalidRequest, SealForgeStage.SubmitJob, "Artifact and download stream factories are required.");
        ArgumentNullException.ThrowIfNull(request.InnerSelection);
        if (request.InnerSelection.HasExtensions && request.InnerSelection.HasEntries)
            throw new SealForgeException(SealForgeFailureKind.InvalidRequest, SealForgeStage.SubmitJob, "Use either inner extensions or inner entries, not both.");
        if (!request.InnerSelection.IsPackageOnly && !Path.GetExtension(request.FileName).Equals(".nupkg", StringComparison.OrdinalIgnoreCase))
            throw new SealForgeException(SealForgeFailureKind.InvalidRequest, SealForgeStage.SubmitJob, "Inner-signing selection is only valid for .nupkg artifacts.");
        if (request.InnerSelection.HasEntries && request.InnerSelection.InnerEntries.Count > NupkgSelection.MaxInnerEntries)
            throw new SealForgeException(SealForgeFailureKind.InvalidRequest, SealForgeStage.SubmitJob, $"At most {NupkgSelection.MaxInnerEntries} inner entries may be selected.");
    }

    private async Task<SigningPermissionList> ListPermissionsCoreAsync(
        SealForgeConnection connection,
        DateTimeOffset deadline,
        CancellationToken mainToken,
        CancellationToken timeoutToken,
        CancellationToken callerToken)
    {
        var uri = ServerEndpoint.BuildApiUri(connection.BaseUri, "signing-permissions");
        var response = await GetWithRetryAsync(
            () => NewRequest(HttpMethod.Get, uri, connection),
            SealForgeStage.ListPermissions,
            connection,
            null,
            deadline,
            mainToken,
            timeoutToken,
            callerToken).ConfigureAwait(false);

        if (!response.IsSuccess)
            throw MapHttpException(response, SealForgeStage.ListPermissions, null, connection);

        var supportsIdempotency = IsCapabilitySupported(
            response, _options.IdempotencyCapabilityHeader, _options.IdempotencyCapabilityValue);
        var supportsVsto = IsCapabilitySupported(
            response, _options.VstoCapabilityHeader, _options.VstoCapabilityValue);
        var permissions = ParsePermissions(response.Body, response.StatusCode, connection.ApiKey);
        return new SigningPermissionList(permissions, supportsIdempotency, supportsVsto);
    }

    private static bool IsCapabilitySupported(JsonHttpResponse response, string header, string value)
    {
        if (!response.Headers.TryGetValue(header, out var values) || values.Count != 1)
            return false;
        return string.Equals(values[0].Trim(), value, StringComparison.Ordinal);
    }

    private static IReadOnlyList<SigningPermission> ParsePermissions(string body, int statusCode, string? apiKey)
    {
        using var doc = ParseJson(body, SealForgeStage.ListPermissions, statusCode, null);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new SealForgeException(SealForgeFailureKind.Api, SealForgeStage.ListPermissions,
                "Server returned a malformed signing-permissions response.", httpStatusCode: statusCode);

        var result = new List<SigningPermission>();
        foreach (var element in doc.RootElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new SealForgeException(SealForgeFailureKind.Api, SealForgeStage.ListPermissions,
                    "Server returned a malformed signing-permissions response.", httpStatusCode: statusCode);
            if (!TryGetNonEmptyString(element, "assignmentId", out var assignmentText)
                || !Guid.TryParse(assignmentText, out var assignmentId)
                || assignmentId == Guid.Empty)
            {
                throw new SealForgeException(SealForgeFailureKind.Api, SealForgeStage.ListPermissions,
                    "Server returned a signing permission without a valid assignmentId.", httpStatusCode: statusCode);
            }

            var name = GetOptionalString(element, "name") ?? string.Empty;
            var label = GetOptionalString(element, "certificateLabel") ?? string.Empty;
            var thumbprint = GetOptionalString(element, "certificateThumbprint") ?? string.Empty;
            var requiresApproval = false;
            if (element.TryGetProperty("requiresAdminApproval", out var approval)
                && approval.ValueKind is JsonValueKind.True or JsonValueKind.False)
                requiresApproval = approval.GetBoolean();
            var supportsVsto = false;
            if (element.TryGetProperty("supportsVsto", out var vsto)
                && vsto.ValueKind is JsonValueKind.True or JsonValueKind.False)
                supportsVsto = vsto.GetBoolean();

            result.Add(new SigningPermission(
                assignmentId,
                SanitizeText(name, apiKey),
                requiresApproval,
                SanitizeText(label, apiKey),
                SanitizeText(thumbprint, apiKey),
                supportsVsto));
        }
        return result.AsReadOnly();
    }

    private async Task<SubmissionInfo> SubmitAsync(
        SignRequest request,
        SourceSnapshot snapshot,
        string? idempotencyKey,
        DateTimeOffset deadline,
        CancellationToken mainToken,
        CancellationToken timeoutToken,
        CancellationToken callerToken)
    {
        var backoff = _options.RetryInitialDelay;
        for (var attempt = 1; ; attempt++)
        {
            if (attempt > 1)
                await VerifySnapshotAsync(request.OpenArtifactStream, snapshot, mainToken).ConfigureAwait(false);

            HttpRequestMessage message;
            try
            {
                (message, _) = await BuildSubmitRequestAsync(request, snapshot, idempotencyKey, mainToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new SealForgeException(SealForgeFailureKind.Integrity, SealForgeStage.SubmitJob,
                    "Artifact source could not be read.", innerException: ex);
            }

            int responseStatus;
            Dictionary<string, IReadOnlyList<string>> responseHeaders;
            string body;
            Exception? bodyFailure;
            try
            {
                using (message)
                using (var rawResponse = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, mainToken).ConfigureAwait(false))
                {
                    responseStatus = (int)rawResponse.StatusCode;
                    responseHeaders = CaptureHeaders(rawResponse);
                    (body, bodyFailure) = await ReadResponseBodyOrErrorAsync(rawResponse.Content, 1024 * 1024, mainToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ContainsSourceChanged(ex))
            {
                throw new SealForgeException(SealForgeFailureKind.SourceChanged, SealForgeStage.SubmitJob,
                    "Artifact source changed while uploading; the submission was aborted.", innerException: ex);
            }
            catch (OperationCanceledException) when (mainToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException or OperationCanceledException)
            {
                if (idempotencyKey is null)
                {
                    throw new SealForgeException(
                        SealForgeFailureKind.AmbiguousSubmission,
                        SealForgeStage.SubmitJob,
                        "Submission outcome is unknown after a transport failure; no automatic retry was performed because the server did not advertise idempotency support.",
                        submissionOutcomeUnknown: true,
                        innerException: ex);
                }
                if (attempt >= _options.MaxAttempts)
                {
                    throw new SealForgeException(
                        SealForgeFailureKind.AmbiguousSubmission,
                        SealForgeStage.SubmitJob,
                        $"Submission outcome is unknown after {attempt} attempts with the same Idempotency-Key.",
                        submissionOutcomeUnknown: true,
                        innerException: ex);
                }
                await WaitAsync(backoff, deadline, mainToken, timeoutToken, callerToken).ConfigureAwait(false);
                backoff = IncreaseDelay(backoff, _options.RetryMaxDelay);
                continue;
            }

            var response = new JsonHttpResponse(responseStatus, body, responseHeaders);
            var status = response.StatusCode;
            if (status == 201)
            {
                if (bodyFailure is not null)
                {
                    if (idempotencyKey is null)
                    {
                        throw new SealForgeException(
                            SealForgeFailureKind.AmbiguousSubmission,
                            SealForgeStage.SubmitJob,
                            "Submission outcome is unknown after HTTP 201 but the response body could not be read; no automatic retry was performed because the server did not advertise idempotency support.",
                            httpStatusCode: status,
                            submissionOutcomeUnknown: true,
                            innerException: bodyFailure);
                    }
                    if (attempt >= _options.MaxAttempts)
                    {
                        throw new SealForgeException(
                            SealForgeFailureKind.AmbiguousSubmission,
                            SealForgeStage.SubmitJob,
                            $"Submission outcome is unknown after {attempt} attempts with the same Idempotency-Key; the last HTTP 201 response body could not be read.",
                            httpStatusCode: status,
                            submissionOutcomeUnknown: true,
                            innerException: bodyFailure);
                    }
                    await WaitAsync(backoff, deadline, mainToken, timeoutToken, callerToken).ConfigureAwait(false);
                    backoff = IncreaseDelay(backoff, _options.RetryMaxDelay);
                    continue;
                }

                var parsed = ParseStatusResponse(response.Body, status, null, request.Connection.ApiKey);
                if (response.Headers.TryGetValue("Location", out var locationValues)
                    && !IsLocationConsistent(locationValues, request.Connection.BaseUri, parsed.JobId))
                {
                    throw new SealForgeException(SealForgeFailureKind.Api, SealForgeStage.SubmitJob,
                        "Submission response Location did not match the returned jobId.", jobId: parsed.JobId, httpStatusCode: status);
                }
                return new SubmissionInfo(parsed.JobId, parsed.Status, false);
            }

            if (status == 200)
            {
                if (bodyFailure is not null)
                {
                    if (idempotencyKey is not null)
                    {
                        if (attempt >= _options.MaxAttempts)
                        {
                            throw new SealForgeException(
                                SealForgeFailureKind.Api,
                                SealForgeStage.SubmitJob,
                                $"HTTP {status} response body could not be read after {attempt} attempts with the same Idempotency-Key.",
                                httpStatusCode: status,
                                innerException: bodyFailure);
                        }
                        await WaitAsync(backoff, deadline, mainToken, timeoutToken, callerToken).ConfigureAwait(false);
                        backoff = IncreaseDelay(backoff, _options.RetryMaxDelay);
                        continue;
                    }
                    throw MapHttpException(response, SealForgeStage.SubmitJob, null, request.Connection);
                }

                var replayHeaderOk = response.Headers.TryGetValue("Idempotency-Replayed", out var replayValues)
                    && replayValues.Count == 1
                    && string.Equals(replayValues[0].Trim(), "true", StringComparison.OrdinalIgnoreCase);
                if (idempotencyKey is null || !replayHeaderOk)
                {
                    throw new SealForgeException(SealForgeFailureKind.Api, SealForgeStage.SubmitJob,
                        "Server returned HTTP 200 without a valid Idempotency-Replayed replay contract.", httpStatusCode: status);
                }
                var parsed = ParseStatusResponse(response.Body, status, null, request.Connection.ApiKey);
                if (!response.Headers.TryGetValue("Location", out var locationValues)
                    || !IsLocationConsistent(locationValues, request.Connection.BaseUri, parsed.JobId))
                {
                    throw new SealForgeException(SealForgeFailureKind.Api, SealForgeStage.SubmitJob,
                        "Replay response Location was missing or did not match the returned jobId.", jobId: parsed.JobId, httpStatusCode: status);
                }
                return new SubmissionInfo(parsed.JobId, parsed.Status, true);
            }

            if (status == 409 && idempotencyKey is not null && string.Equals(response.ErrorCode, "IDEMPOTENCY_IN_PROGRESS", StringComparison.Ordinal))
            {
                if (attempt >= _options.MaxAttempts)
                {
                    var code = SanitizeText(response.ErrorCode, request.Connection.ApiKey, idempotencyKey);
                    throw new SealForgeException(SealForgeFailureKind.Api, SealForgeStage.SubmitJob,
                        $"HTTP {status} [{code}]: submission is still in progress on the server after the allowed retries.",
                        httpStatusCode: status, errorCode: response.ErrorCode);
                }
                var wait = ComputeRetryDelay(response.RetryAfterValues, backoff);
                await WaitAsync(wait, deadline, mainToken, timeoutToken, callerToken).ConfigureAwait(false);
                backoff = IncreaseDelay(backoff, _options.RetryMaxDelay);
                continue;
            }

            if (status == 429)
            {
                if (idempotencyKey is null)
                    throw MapHttpException(response, SealForgeStage.SubmitJob, null, request.Connection);
                if (attempt >= _options.MaxAttempts)
                    throw MapHttpException(response, SealForgeStage.SubmitJob, null, request.Connection, idempotencyKey);

                var wait = ComputeRetryDelay(response.RetryAfterValues, backoff);
                await WaitAsync(wait, deadline, mainToken, timeoutToken, callerToken).ConfigureAwait(false);
                backoff = IncreaseDelay(backoff, _options.RetryMaxDelay);
                continue;
            }

            if (status is 502 or 503 or 504)
            {
                if (idempotencyKey is null)
                {
                    throw new SealForgeException(
                        SealForgeFailureKind.AmbiguousSubmission,
                        SealForgeStage.SubmitJob,
                        $"Submission outcome may be unknown after HTTP {status}; no automatic retry was performed because the server did not advertise idempotency support.",
                        httpStatusCode: status,
                        errorCode: response.ErrorCode,
                        submissionOutcomeUnknown: true,
                        innerException: bodyFailure);
                }
                if (attempt >= _options.MaxAttempts)
                    throw MapHttpException(response, SealForgeStage.SubmitJob, null, request.Connection, idempotencyKey);

                var wait = ComputeRetryDelay(response.RetryAfterValues, backoff);
                await WaitAsync(wait, deadline, mainToken, timeoutToken, callerToken).ConfigureAwait(false);
                backoff = IncreaseDelay(backoff, _options.RetryMaxDelay);
                continue;
            }

            throw MapHttpException(response, SealForgeStage.SubmitJob, null, request.Connection, idempotencyKey);
        }
    }

    private async Task<(HttpRequestMessage Message, MultipartFormDataContent Content)> BuildSubmitRequestAsync(
        SignRequest request,
        SourceSnapshot snapshot,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var inner = await request.OpenArtifactStream(cancellationToken).ConfigureAwait(false);
        SnapshotVerifyingStream? wrapper = null;
        try
        {
            wrapper = new SnapshotVerifyingStream(inner, snapshot);
            inner = null!;
            var content = new MultipartFormDataContent();
            try
            {
                var fileContent = new StreamContent(wrapper);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                content.Add(fileContent, "artifact", request.FileName);
                content.Add(new StringContent(request.AssignmentId.ToString("D"), Encoding.UTF8, "text/plain"), "assignmentId");
                if (request.ClientCorrelationId is not null)
                    content.Add(new StringContent(request.ClientCorrelationId, Encoding.UTF8, "text/plain"), "clientCorrelationId");
                foreach (var (field, value) in NupkgSelection.ToFields(request.InnerSelection))
                    content.Add(new StringContent(value, Encoding.UTF8, "text/plain"), field);

                var message = NewRequest(HttpMethod.Post, ServerEndpoint.BuildApiUri(request.Connection.BaseUri, "jobs"), request.Connection);
                message.Content = content;
                if (idempotencyKey is not null)
                    message.Headers.TryAddWithoutValidation("Idempotency-Key", $"\"{idempotencyKey}\"");
                wrapper = null; // owned by content
                return (message, content);
            }
            catch
            {
                content.Dispose();
                throw;
            }
        }
        finally
        {
            if (wrapper is not null)
                await wrapper.DisposeAsync().ConfigureAwait(false);
            else if (inner is not null)
                await inner.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<SourceSnapshot> SnapshotSourceAsync(
        Func<CancellationToken, ValueTask<Stream>> open,
        CancellationToken token,
        CancellationToken callerToken)
    {
        _ = callerToken;
        try
        {
            await using var stream = await open(token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long length = 0;
            while (true)
            {
                var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read == 0) break;
                hash.AppendData(buffer, 0, read);
                length += read;
            }
            return new SourceSnapshot(Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), length);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new SealForgeException(SealForgeFailureKind.Integrity, SealForgeStage.SubmitJob,
                "Artifact source could not be read.", innerException: ex);
        }
    }

    private async Task VerifySnapshotAsync(
        Func<CancellationToken, ValueTask<Stream>> open,
        SourceSnapshot snapshot,
        CancellationToken token)
    {
        SourceSnapshot current;
        try
        {
            current = await SnapshotSourceAsync(open, token, token).ConfigureAwait(false);
        }
        catch (SealForgeException ex)
        {
            throw new SealForgeException(SealForgeFailureKind.SourceChanged, SealForgeStage.SubmitJob,
                "Artifact source could no longer be read before retry; the submission was not retried.", innerException: ex);
        }
        if (current.Length != snapshot.Length
            || !string.Equals(current.Sha256, snapshot.Sha256, StringComparison.Ordinal))
        {
            throw new SealForgeException(SealForgeFailureKind.SourceChanged, SealForgeStage.SubmitJob,
                "Artifact source changed before retry; the submission was not retried with different bytes.");
        }
    }

    private async Task<StatusInfo> GetStatusAsync(
        SealForgeConnection connection,
        Guid jobId,
        DateTimeOffset deadline,
        CancellationToken mainToken,
        CancellationToken timeoutToken,
        CancellationToken callerToken)
    {
        var uri = ServerEndpoint.BuildApiUri(connection.BaseUri, $"jobs/{jobId:D}");
        var response = await GetWithRetryAsync(
            () => NewRequest(HttpMethod.Get, uri, connection),
            SealForgeStage.PollJob,
            connection,
            jobId,
            deadline,
            mainToken,
            timeoutToken,
            callerToken).ConfigureAwait(false);
        if (!response.IsSuccess)
            throw MapHttpException(response, SealForgeStage.PollJob, jobId, connection);
        var parsed = ParseStatusResponse(response.Body, response.StatusCode, jobId, connection.ApiKey);
        return parsed with { RetryAfterValues = response.RetryAfterValues };
    }

    private async Task<DownloadInfo> DownloadAsync(
        SignRequest request,
        Guid jobId,
        string expectedSha256,
        DateTimeOffset deadline,
        CancellationToken mainToken,
        CancellationToken timeoutToken,
        CancellationToken callerToken)
    {
        var uri = ServerEndpoint.BuildApiUri(request.Connection.BaseUri, $"jobs/{jobId:D}/download");
        var backoff = _options.RetryInitialDelay;
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                using var message = NewRequest(HttpMethod.Get, uri, request.Connection);
                response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, mainToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!mainToken.IsCancellationRequested
                && (ex is OperationCanceledException or HttpRequestException or IOException or System.Net.Sockets.SocketException))
            {
                if (attempt >= _options.MaxAttempts)
                {
                    throw new SealForgeException(SealForgeFailureKind.Transport, SealForgeStage.DownloadArtifact,
                        $"Download request for job {jobId:D} failed after repeated transport errors.", jobId: jobId, innerException: ex);
                }
                await WaitAsync(backoff, deadline, mainToken, timeoutToken, callerToken).ConfigureAwait(false);
                backoff = IncreaseDelay(backoff, _options.RetryMaxDelay);
                continue;
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                if (status == 206)
                {
                    throw new SealForgeException(SealForgeFailureKind.IncompleteDownload, SealForgeStage.DownloadArtifact,
                        $"Download response for job {jobId:D} was a partial response.", jobId: jobId, httpStatusCode: status);
                }
                if (status == 429 || status is 502 or 503 or 504)
                {
                    var headers = CaptureHeaders(response);
                    var body = await SafeReadErrorBodyAsync(response, mainToken).ConfigureAwait(false);
                    if (attempt >= _options.MaxAttempts)
                        throw MapHttpException(new JsonHttpResponse(status, body, headers), SealForgeStage.DownloadArtifact, jobId, request.Connection);

                    var wait = ComputeRetryDelay(headers.GetValueOrDefault("Retry-After"), backoff);
                    await WaitAsync(wait, deadline, mainToken, timeoutToken, callerToken).ConfigureAwait(false);
                    backoff = IncreaseDelay(backoff, _options.RetryMaxDelay);
                    continue;
                }
                if (status != 200)
                {
                    var headers = CaptureHeaders(response);
                    var body = await SafeReadErrorBodyAsync(response, mainToken).ConfigureAwait(false);
                    throw MapHttpException(new JsonHttpResponse(status, body, headers), SealForgeStage.DownloadArtifact, jobId, request.Connection);
                }

                return await SaveVerifiedDownloadAsync(
                    request, response, jobId, expectedSha256, mainToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<DownloadInfo> SaveVerifiedDownloadAsync(
        SignRequest request,
        HttpResponseMessage response,
        Guid jobId,
        string expectedSha256,
        CancellationToken mainToken)
    {
        var status = (int)response.StatusCode;
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            throw new SealForgeException(SealForgeFailureKind.Integrity, SealForgeStage.DownloadArtifact,
                $"Download response for job {jobId:D} was not application/octet-stream.", jobId: jobId, httpStatusCode: status);
        }

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is <= 0)
        {
            throw new SealForgeException(SealForgeFailureKind.IncompleteDownload, SealForgeStage.DownloadArtifact,
                $"Download response for job {jobId:D} was empty or had an invalid Content-Length.", jobId: jobId, httpStatusCode: status);
        }

        await using var destination = await request.OpenDownloadStream(mainToken).ConfigureAwait(false);
        await using var source = await response.Content.ReadAsStreamAsync(mainToken).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            int read;
            try
            {
                read = await source.ReadAsync(buffer, mainToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!mainToken.IsCancellationRequested && ex is IOException or HttpRequestException)
            {
                throw new SealForgeException(SealForgeFailureKind.IncompleteDownload, SealForgeStage.DownloadArtifact,
                    $"Download for job {jobId:D} was interrupted before completion.", jobId: jobId, httpStatusCode: status, innerException: ex);
            }
            if (read == 0) break;
            hash.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), mainToken).ConfigureAwait(false);
            total += read;
        }

        if (total == 0)
        {
            throw new SealForgeException(SealForgeFailureKind.IncompleteDownload, SealForgeStage.DownloadArtifact,
                $"Download for job {jobId:D} was empty.", jobId: jobId, httpStatusCode: status);
        }
        if (contentLength is { } expectedLength && total != expectedLength)
        {
            throw new SealForgeException(SealForgeFailureKind.IncompleteDownload, SealForgeStage.DownloadArtifact,
                $"Download for job {jobId:D} was incomplete ({total} of {expectedLength} bytes).", jobId: jobId, httpStatusCode: status);
        }

        var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        if (!string.Equals(actual, expectedSha256, StringComparison.Ordinal))
        {
            throw new SealForgeException(SealForgeFailureKind.Integrity, SealForgeStage.DownloadArtifact,
                $"Downloaded bytes for job {jobId:D} did not match outputSha256.", jobId: jobId, httpStatusCode: status);
        }
        await destination.FlushAsync(mainToken).ConfigureAwait(false);
        return new DownloadInfo(actual, total);
    }

    private async Task<JsonHttpResponse> GetWithRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        SealForgeStage stage,
        SealForgeConnection connection,
        Guid? jobId,
        DateTimeOffset deadline,
        CancellationToken mainToken,
        CancellationToken timeoutToken,
        CancellationToken callerToken)
    {
        var backoff = _options.RetryInitialDelay;
        for (var attempt = 1; ; attempt++)
        {
            int responseStatus;
            Dictionary<string, IReadOnlyList<string>> responseHeaders;
            string body;
            Exception? bodyFailure;
            try
            {
                using var request = requestFactory();
                using var raw = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, mainToken).ConfigureAwait(false);
                responseStatus = (int)raw.StatusCode;
                responseHeaders = CaptureHeaders(raw);
                (body, bodyFailure) = await ReadResponseBodyOrErrorAsync(raw.Content, 4 * 1024 * 1024, mainToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (mainToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsTransportException(ex))
            {
                if (attempt >= _options.MaxAttempts)
                {
                    throw new SealForgeException(SealForgeFailureKind.Transport, stage,
                        $"Request failed after {attempt} attempts due to a transport error.", jobId: jobId, innerException: ex);
                }
                await WaitAsync(backoff, deadline, mainToken, timeoutToken, callerToken).ConfigureAwait(false);
                backoff = IncreaseDelay(backoff, _options.RetryMaxDelay);
                continue;
            }

            var response = new JsonHttpResponse(responseStatus, body, responseHeaders);
            var status = response.StatusCode;
            if (status == 429 || status is 502 or 503 or 504)
            {
                if (attempt >= _options.MaxAttempts)
                    throw MapHttpException(response, stage, jobId, connection);
                var wait = ComputeRetryDelay(response.RetryAfterValues, backoff);
                await WaitAsync(wait, deadline, mainToken, timeoutToken, callerToken).ConfigureAwait(false);
                backoff = IncreaseDelay(backoff, _options.RetryMaxDelay);
                continue;
            }
            if (bodyFailure is not null && status is >= 200 and < 300)
            {
                if (attempt >= _options.MaxAttempts)
                {
                    throw new SealForgeException(SealForgeFailureKind.Transport, stage,
                        $"HTTP {status} response body could not be read after {attempt} attempts.",
                        jobId: jobId, httpStatusCode: status, innerException: bodyFailure);
                }
                await WaitAsync(backoff, deadline, mainToken, timeoutToken, callerToken).ConfigureAwait(false);
                backoff = IncreaseDelay(backoff, _options.RetryMaxDelay);
                continue;
            }
            return response;
        }
    }

    private void WaitCore(TimeSpan delay, DateTimeOffset deadline, CancellationToken mainToken)
    {
        if (delay <= TimeSpan.Zero) return;
        var remaining = deadline - _time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
            throw new BudgetExceededException("the total timeout budget was exhausted.");
        if (delay >= remaining)
            throw new BudgetExceededException($"the required wait of {FormatDuration(delay)} exceeds the remaining timeout budget.");
    }

    private async Task WaitAsync(
        TimeSpan delay,
        DateTimeOffset deadline,
        CancellationToken mainToken,
        CancellationToken timeoutToken,
        CancellationToken callerToken)
    {
        if (delay <= TimeSpan.Zero) return;
        WaitCore(delay, deadline, mainToken);
        try
        {
            await Task.Delay(delay, _time, mainToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (callerToken.IsCancellationRequested || timeoutToken.IsCancellationRequested)
                throw;
            throw new BudgetExceededException("the total timeout budget was exhausted while waiting.");
        }
    }

    private SealForgeException MapHttpException(
        JsonHttpResponse response,
        SealForgeStage stage,
        Guid? jobId,
        SealForgeConnection connection,
        string? idempotencyKey = null)
    {
        var status = response.StatusCode;
        var kind = status switch
        {
            401 => SealForgeFailureKind.Authentication,
            403 => SealForgeFailureKind.Permission,
            _ => SealForgeFailureKind.Api
        };
        var error = SanitizeText(response.Error, connection.ApiKey, idempotencyKey);
        var code = SanitizeText(response.ErrorCode, connection.ApiKey, idempotencyKey);
        var retryAfterText = status == 429 ? GetRetryAfterHeaderText(response.RetryAfterValues, connection.ApiKey, idempotencyKey) : null;
        TimeSpan? retryAfter = null;
        if (status == 429 && TryParseRetryAfter(response.RetryAfterValues, out var parsedRetryAfter))
            retryAfter = parsedRetryAfter;

        var builder = new StringBuilder();
        builder.Append("HTTP ").Append(status.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(code)) builder.Append(" [").Append(code).Append(']');
        if (!string.IsNullOrEmpty(error)) builder.Append(": ").Append(error);
        else if (status == 401) builder.Append(": authentication failed.");
        else if (status == 403) builder.Append(": permission was denied.");
        else if (status == 429) builder.Append(": rate limited.");
        if (retryAfterText is not null)
        {
            if (builder.Length > 0 && builder[^1] != '.') builder.Append('.');
            builder.Append(" Retry-After: ").Append(retryAfterText).Append('.');
        }
        else if (builder.Length == 0 || builder[^1] != '.')
        {
            builder.Append('.');
        }
        if (jobId is not null) builder.Append(" (job ").Append(jobId.Value.ToString("D")).Append(").");
        return new SealForgeException(kind, stage, builder.ToString(), jobId, status, code, retryAfter: retryAfter);
    }

    private async Task<CancelReport> AttemptCancelAsync(SealForgeConnection connection, Guid? jobId, string? lastStatus)
    {
        if (jobId is null || lastStatus is null || !IsActiveStatus(lastStatus))
            return new CancelReport(CancelConfirmation.NotAttempted, null);

        using var cleanupCts = new CancellationTokenSource(_options.CancelCleanupTimeout, _time);
        try
        {
            var uri = ServerEndpoint.BuildApiUri(connection.BaseUri, $"jobs/{jobId.Value:D}/cancel");
            using var message = NewRequest(HttpMethod.Post, uri, connection);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cleanupCts.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status == 200)
            {
                var body = await ReadBodyAsync(response.Content, 1024 * 1024, cleanupCts.Token).ConfigureAwait(false);
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object
                        && TryGetNonEmptyString(doc.RootElement, "jobId", out var idText)
                        && Guid.TryParse(idText, out var parsedId)
                        && parsedId == jobId.Value
                        && TryGetNonEmptyString(doc.RootElement, "status", out var cancelStatus)
                        && string.Equals(cancelStatus, "Cancelled", StringComparison.Ordinal))
                    {
                        return new CancelReport(CancelConfirmation.Confirmed, status);
                    }
                }
                catch (JsonException)
                {
                }
                return new CancelReport(CancelConfirmation.FailedUnconfirmed, status);
            }
            if (status == 409)
                return new CancelReport(CancelConfirmation.RejectedOrTerminal, status);
            return new CancelReport(CancelConfirmation.FailedUnconfirmed, status);
        }
        catch (OperationCanceledException)
        {
            return new CancelReport(CancelConfirmation.FailedUnconfirmed, null);
        }
        catch (Exception ex) when (IsTransportException(ex))
        {
            return new CancelReport(CancelConfirmation.FailedUnconfirmed, null);
        }
    }

    private static SealForgeException TimedOut(
        SealForgeStage stage,
        Guid? jobId,
        TimeSpan timeout,
        CancelReport cancel,
        string? budgetReason = null,
        bool submissionMayBeUnknown = false)
    {
        var message = $"Signing timed out after {FormatDuration(timeout)}";
        if (!string.IsNullOrEmpty(budgetReason)) message += $": {budgetReason}";
        message += ".";
        return WithCancelInfo(message, SealForgeFailureKind.Timeout, stage, jobId, cancel, submissionMayBeUnknown);
    }

    private static SealForgeException CancelledByUser(
        SealForgeStage stage,
        Guid? jobId,
        CancelReport cancel,
        bool submissionMayBeUnknown = false)
    {
        return WithCancelInfo("Signing was cancelled by the user.", SealForgeFailureKind.UserCancelled, stage, jobId, cancel, submissionMayBeUnknown);
    }

    private static SealForgeException WithCancelInfo(
        string original,
        SealForgeFailureKind kind,
        SealForgeStage stage,
        Guid? jobId,
        CancelReport cancel,
        bool submissionMayBeUnknown = false)
    {
        var message = original;
        if (jobId is not null)
        {
            switch (cancel.Confirmation)
            {
                case CancelConfirmation.Confirmed:
                    message += $" Cancellation of job {jobId.Value:D} was confirmed.";
                    break;
                case CancelConfirmation.RejectedOrTerminal:
                    message += $" Cancellation of job {jobId.Value:D} was not confirmed (HTTP {cancel.HttpStatusCode?.ToString(CultureInfo.InvariantCulture)}); the job may be processing or already terminal, or may still continue on the server.";
                    break;
                case CancelConfirmation.FailedUnconfirmed:
                    message += $" Cancellation of job {jobId.Value:D} could not be confirmed; the job may still continue on the server.";
                    break;
                default:
                    message += $" Job {jobId.Value:D} was known; no cancellation request was sent because it was not in an active state.";
                    break;
            }
        }
        else if (submissionMayBeUnknown && stage == SealForgeStage.SubmitJob)
        {
            message += " The submission result is unknown; the server may have received the request.";
        }
        return new SealForgeException(kind, stage, message, jobId,
            cancelConfirmation: cancel.Confirmation, submissionOutcomeUnknown: submissionMayBeUnknown && jobId is null);
    }

    private static bool IsActiveStatus(string status) => status is
        "Created" or "Queued" or "Processing" or "PendingApproval" or "AwaitingPin" or "BlockedByTokenState";

    private TimeSpan ComputeRetryDelay(IReadOnlyList<string>? retryAfterValues, TimeSpan backoff)
    {
        if (TryParseRetryAfter(retryAfterValues, out var retryAfter) && retryAfter > backoff)
            return retryAfter;
        return backoff;
    }

    private bool TryParseRetryAfter(IReadOnlyList<string>? values, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        if (values is null || values.Count != 1) return false;
        var raw = values[0].Trim();
        if (raw.Length == 0) return false;
        if (long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            if (seconds < 0) return false;
            delay = seconds > 3_153_600_000L ? TimeSpan.FromDays(36500) : TimeSpan.FromSeconds(seconds);
            return true;
        }
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
        {
            var wait = date - _time.GetUtcNow();
            delay = wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
            return true;
        }
        return false;
    }

    private static TimeSpan IncreaseDelay(TimeSpan current, TimeSpan max)
    {
        var doubled = current.Ticks > max.Ticks / 2 ? max : TimeSpan.FromTicks(current.Ticks * 2);
        return doubled > max ? max : doubled;
    }

    private static HttpRequestMessage NewRequest(HttpMethod method, Uri uri, SealForgeConnection connection)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey);
        return request;
    }

    private static Dictionary<string, IReadOnlyList<string>> CaptureHeaders(HttpResponseMessage response)
    {
        var headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers)
            headers[header.Key] = header.Value.ToArray();
        foreach (var header in response.Content.Headers)
        {
            if (!headers.ContainsKey(header.Key))
                headers[header.Key] = header.Value.ToArray();
        }
        return headers;
    }

    private static async Task<string> ReadBodyAsync(HttpContent content, int maxBytes, CancellationToken token)
    {
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) break;
            if (ms.Length + read > maxBytes)
                throw new HttpRequestException("Response body exceeded size limit.");
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task<string> SafeReadErrorBodyAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            return await ReadBodyAsync(response.Content, 64 * 1024, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
        {
            if (token.IsCancellationRequested) throw;
            return string.Empty;
        }
    }

    private static async Task<(string Body, Exception? Error)> ReadResponseBodyOrErrorAsync(
        HttpContent content, int maxBytes, CancellationToken token)
    {
        try
        {
            return (await ReadBodyAsync(content, maxBytes, token).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            return (string.Empty, ex);
        }
    }

    private static string? GetRetryAfterHeaderText(IReadOnlyList<string>? values, string apiKey, string? idempotencyKey)
    {
        if (values is null || values.Count != 1) return null;
        var text = SanitizeText(values[0], apiKey, idempotencyKey);
        return text.Length == 0 ? null : text;
    }

    private static JsonDocument ParseJson(string body, SealForgeStage stage, int status, Guid? jobId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(body))
                throw new JsonException("empty body");
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new SealForgeException(SealForgeFailureKind.Api, stage, "Server returned a malformed JSON response.",
                jobId: jobId, httpStatusCode: status, innerException: ex);
        }
    }

    private static StatusInfo ParseStatusResponse(string body, int status, Guid? expectedJobId, string? apiKey)
    {
        var stage = expectedJobId is null ? SealForgeStage.SubmitJob : SealForgeStage.PollJob;
        using var doc = ParseJson(body, stage, status, expectedJobId);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new SealForgeException(SealForgeFailureKind.Api, stage,
                "Server returned a malformed job status response.", jobId: expectedJobId, httpStatusCode: status);
        var root = doc.RootElement;
        if (!TryGetNonEmptyString(root, "jobId", out var jobIdText) || !Guid.TryParse(jobIdText, out var jobId) || jobId == Guid.Empty)
            throw new SealForgeException(SealForgeFailureKind.Api, stage,
                "Server returned a job status response without a valid jobId.", jobId: expectedJobId, httpStatusCode: status);
        if (expectedJobId is not null && jobId != expectedJobId.Value)
            throw new SealForgeException(SealForgeFailureKind.Api, SealForgeStage.PollJob,
                $"Status response jobId did not match the submitted job {expectedJobId.Value:D}.", jobId: expectedJobId, httpStatusCode: status);
        if (!TryGetNonEmptyString(root, "status", out var jobStatus))
            throw new SealForgeException(SealForgeFailureKind.Api, stage,
                "Server returned a job status response without a status.", jobId: jobId, httpStatusCode: status);
        if (!KnownStatuses.Contains(jobStatus))
            throw new SealForgeException(SealForgeFailureKind.Api, stage,
                $"Server returned an unknown job status for job {jobId:D}.", jobId: jobId, httpStatusCode: status);

        var errorCode = GetOptionalString(root, "errorCode");
        var failureReason = GetOptionalString(root, "failureReason");
        var outputSha256 = GetOptionalString(root, "outputSha256");
        return new StatusInfo(
            jobId,
            jobStatus,
            errorCode is null ? null : SanitizeText(errorCode, apiKey),
            failureReason is null ? null : SanitizeText(failureReason, apiKey),
            outputSha256);
    }

    private static bool TryGetNonEmptyString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            return false;
        value = prop.GetString() ?? string.Empty;
        return value.Length != 0;
    }

    private static string? GetOptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;
        return prop.GetString();
    }

    private static bool IsValidSha256(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (var ch in value)
        {
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return false;
        }
        return true;
    }

    private static SealForgeException JobTerminalFailure(
        SealForgeFailureKind kind,
        string description,
        Guid jobId,
        StatusInfo response)
    {
        var message = new StringBuilder($"Job {jobId:D} {description}");
        if (!string.IsNullOrEmpty(response.ErrorCode)) message.Append(" [").Append(response.ErrorCode).Append(']');
        if (!string.IsNullOrEmpty(response.FailureReason)) message.Append(": ").Append(response.FailureReason);
        message.Append('.');
        return new SealForgeException(kind, SealForgeStage.PollJob, message.ToString(), jobId, 200, response.ErrorCode);
    }

    private static string SanitizeText(string? text, string? apiKey, string? idempotencyKey = null)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        if (!string.IsNullOrEmpty(apiKey))
            text = text.Replace(apiKey, "***", StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(idempotencyKey))
            text = text.Replace(idempotencyKey, "***", StringComparison.Ordinal);
        var builder = new StringBuilder(Math.Min(text.Length, 500));
        foreach (var ch in text)
        {
            if (builder.Length >= 500) break;
            builder.Append(char.IsControl(ch) ? ' ' : ch);
        }
        return builder.ToString().Trim();
    }

    private static bool IsLocationConsistent(IReadOnlyList<string>? locationValues, Uri baseUri, Guid jobId)
    {
        if (locationValues is null || locationValues.Count != 1) return false;
        var raw = locationValues[0];
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!Uri.TryCreate(raw, UriKind.RelativeOrAbsolute, out var location)) return false;
        Uri resolved;
        if (location.IsAbsoluteUri)
        {
            if (!string.Equals(location.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(location.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)
                || location.Port != baseUri.Port)
                return false;
            resolved = location;
        }
        else
        {
            if (raw.StartsWith("//", StringComparison.Ordinal)) return false;
            resolved = new Uri(baseUri, location);
        }
        if (!string.IsNullOrEmpty(resolved.Query) || !string.IsNullOrEmpty(resolved.Fragment)) return false;
        var expected = ServerEndpoint.BuildApiUri(baseUri, $"jobs/{jobId:D}");
        return string.Equals(resolved.AbsolutePath, expected.AbsolutePath, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTransportException(Exception ex)
    {
        if (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException or OperationCanceledException)
            return true;
        return ex.InnerException is not null && IsTransportException(ex.InnerException);
    }

    private static bool ContainsSourceChanged(Exception ex)
    {
        if (ex is SourceChangedDuringUploadException) return true;
        return ex.InnerException is not null && ContainsSourceChanged(ex.InnerException);
    }

    private static string FormatDuration(TimeSpan value)
    {
        var totalHours = (int)value.TotalHours;
        return $"{totalHours:00}:{value.Minutes:00}:{value.Seconds:00}";
    }

    private sealed record JsonHttpResponse(
        int StatusCode,
        string Body,
        Dictionary<string, IReadOnlyList<string>> Headers)
    {
        public bool IsSuccess => StatusCode is >= 200 and < 300;
        public string? Error => TryParseErrorProperty("error");
        public string? ErrorCode => TryParseErrorProperty("errorCode");
        public IReadOnlyList<string>? RetryAfterValues => Headers.GetValueOrDefault("Retry-After");

        private string? TryParseErrorProperty(string name)
        {
            if (string.IsNullOrWhiteSpace(Body)) return null;
            try
            {
                using var doc = JsonDocument.Parse(Body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty(name, out var prop)
                    && prop.ValueKind == JsonValueKind.String)
                    return prop.GetString();
            }
            catch (JsonException)
            {
            }
            return null;
        }
    }

    private sealed record StatusInfo(
        Guid JobId,
        string Status,
        string? ErrorCode,
        string? FailureReason,
        string? OutputSha256)
    {
        public IReadOnlyList<string>? RetryAfterValues { get; init; }
    }

    private sealed record SubmissionInfo(Guid JobId, string InitialStatus, bool Replayed);
    private sealed record SourceSnapshot(string Sha256, long Length);
    private sealed record DownloadInfo(string Sha256, long Length);
    private sealed record CancelReport(CancelConfirmation Confirmation, int? HttpStatusCode);

    private sealed class BudgetExceededException : Exception
    {
        public BudgetExceededException(string safeReason) : base(safeReason)
        {
            SafeReason = safeReason;
        }
        public string SafeReason { get; }
    }


    private sealed class SourceChangedDuringUploadException : IOException
    {
        public SourceChangedDuringUploadException(string message) : base(message) { }
    }

    private sealed class SnapshotVerifyingStream : Stream
    {
        private readonly Stream _inner;
        private readonly SourceSnapshot _expected;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _length;
        private bool _verified;

        public SnapshotVerifyingStream(Stream inner, SourceSnapshot expected)
        {
            _inner = inner;
            _expected = expected;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0) return 0;
            var read = _inner.Read(buffer);
            Update(buffer[..read]);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0) return 0;
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Update(buffer.Span[..read]);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private void Update(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > 0)
            {
                _hash.AppendData(bytes);
                _length += bytes.Length;
                return;
            }
            if (_verified) return;
            _verified = true;
            var actual = Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();
            if (_length != _expected.Length || !string.Equals(actual, _expected.Sha256, StringComparison.Ordinal))
                throw new SourceChangedDuringUploadException("Artifact source changed during upload.");
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
                _inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            _hash.Dispose();
            await _inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
