using System.Text;
using System.Text.Json;
using SealForge.Client;

namespace SealForge.Client.Tests;

public class ClientLimitsAndSelectionTests
{
    private static readonly Uri BaseUri = new("https://sealforge.test/");
    private static readonly Guid AssignmentId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid JobId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private const string ApiKey = "limits-test-api-key";
    private static readonly byte[] OutputBytes = Encoding.UTF8.GetBytes("verified-output");
    private static readonly string OutputSha = TestHttp.ShaHex(OutputBytes);

    private static (ManualTimeProvider Time, ScriptedHandler Handler, SealForgeClient Client) Create(
        Func<RecordedRequest, int, HttpResponseMessage> responder,
        SealForgeClientOptions? options = null)
    {
        var clock = new ManualTimeProvider();
        var counter = 0;
        var handler = new ScriptedHandler(request => responder(request, Interlocked.Increment(ref counter)));
        var client = new SealForgeClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, clock, options);
        return (clock, handler, client);
    }

    private static (ManualTimeProvider Time, ScriptedHandler Handler, SealForgeClient Client) CreateAsync(
        Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> responder,
        SealForgeClientOptions? options = null)
    {
        var clock = new ManualTimeProvider();
        var handler = new ScriptedHandler((request, ct) => responder(request, ct));
        var client = new SealForgeClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, clock, options);
        return (clock, handler, client);
    }

    private static HttpResponseMessage Permissions() =>
        TestHttp.Json(200, TestHttp.PermissionArray((AssignmentId, "release", false, "Cert", "ABCD")), idempotencyCapability: "v1");

    private static HttpResponseMessage Created() =>
        TestHttp.Json(201, TestHttp.StatusJson(JobId, "Queued"), location: $"/api/v1/jobs/{JobId:D}");

    private static HttpResponseMessage Ready() =>
        TestHttp.Json(200, TestHttp.StatusJson(JobId, "ReadyForDownload", outputSha256: OutputSha));

    private static SignRequest Sign(SealForgeClient client, string fileName = "MyApp.exe", NupkgSelection? selection = null, TimeSpan? timeout = null)
        => new()
        {
            Connection = new SealForgeConnection(BaseUri, ApiKey),
            AssignmentId = AssignmentId,
            FileName = fileName,
            OpenArtifactStream = _ => ValueTask.FromResult<Stream>(new MemoryStream(new byte[] { 1, 2, 3 }, writable: false)),
            OpenDownloadStream = _ => ValueTask.FromResult<Stream>(new MemoryStream()),
            InnerSelection = selection ?? NupkgSelection.PackageOnly,
            Timeout = timeout ?? TimeSpan.FromMinutes(15)
        };

    [Fact]
    public async Task RateLimit429_HonorsLargeRetryAfterExactly()
    {
        var calls = 0;
        var (time, handler, client) = Create((request, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                return TestHttp.Json(429, "{\"error\":\"rate limited\",\"errorCode\":\"API_RATE_LIMITED\"}", retryAfter: "30");
            return Permissions();
        });

        var task = client.GetSigningPermissionsAsync(new SealForgeConnection(BaseUri, ApiKey), timeout: TimeSpan.FromMinutes(1));
        await AsyncWait.UntilAsync(() => calls == 1);
        time.Advance(TimeSpan.FromSeconds(29.9));
        await Task.Delay(15);
        Assert.Equal(1, calls);
        time.Advance(TimeSpan.FromSeconds(0.1));
        var result = await task;
        Assert.Single(result.Permissions);
        Assert.Equal(2, calls);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task RateLimit429_InvalidRetryAfterUsesBoundedIncreasingBackoff()
    {
        var calls = 0;
        var (time, _, client) = Create((_, _) =>
        {
            var n = Interlocked.Increment(ref calls);
            return n < 3
                ? TestHttp.Json(429, "{\"errorCode\":\"API_RATE_LIMITED\"}", retryAfter: n == 1 ? "not-a-number" : "-3")
                : Permissions();
        });

        var task = client.GetSigningPermissionsAsync(new SealForgeConnection(BaseUri, ApiKey), timeout: TimeSpan.FromMinutes(1));
        await AsyncWait.UntilAsync(() => calls == 1);
        time.Advance(TimeSpan.FromSeconds(1.9));
        await Task.Delay(15);
        Assert.Equal(1, calls);
        time.Advance(TimeSpan.FromSeconds(0.1));
        await AsyncWait.UntilAsync(() => calls == 2);
        time.Advance(TimeSpan.FromSeconds(3.9));
        await Task.Delay(15);
        Assert.Equal(2, calls);
        time.Advance(TimeSpan.FromSeconds(0.1));
        await task;
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task RateLimit429_RetryAfterExceedingRemainingBudgetFailsWithoutSecondRequest()
    {
        var (_, handler, client) = Create((_, _) =>
            TestHttp.Json(429, "{\"error\":\"slow down\",\"errorCode\":\"API_RATE_LIMITED\"}", retryAfter: "10"));
        var ex = await Assert.ThrowsAsync<SealForgeException>(() =>
            client.GetSigningPermissionsAsync(new SealForgeConnection(BaseUri, ApiKey), timeout: TimeSpan.FromSeconds(3)));
        Assert.Equal(SealForgeFailureKind.Timeout, ex.Kind);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GetAttempts_AreLimitedToThreeIncludingFirst()
    {
        var calls = 0;
        var (time, handler, client) = Create((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return TestHttp.Json(502, "{\"error\":\"bad gateway\"}", retryAfter: "bad");
        });
        var task = client.GetSigningPermissionsAsync(new SealForgeConnection(BaseUri, ApiKey), timeout: TimeSpan.FromMinutes(1));
        await AsyncWait.UntilAsync(() => calls == 1);
        time.Advance(TimeSpan.FromSeconds(2));
        await AsyncWait.UntilAsync(() => calls == 2);
        time.Advance(TimeSpan.FromSeconds(4));
        var ex = await Assert.ThrowsAsync<SealForgeException>(() => task);
        Assert.Equal(SealForgeFailureKind.Api, ex.Kind);
        Assert.Equal(502, ex.HttpStatusCode);
        Assert.Equal(3, calls);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task SignTimeoutDuringPoll_CancelsActiveJobOnceAndKeepsOriginalReason()
    {
        var statusGets = 0;
        var cancelPosts = 0;
        var (time, handler, client) = Create((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs") return Created();
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}")
            {
                Interlocked.Increment(ref statusGets);
                return TestHttp.Json(200, TestHttp.StatusJson(JobId, "Queued"));
            }
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}/cancel")
            {
                Interlocked.Increment(ref cancelPosts);
                return TestHttp.Json(200, TestHttp.StatusJson(JobId, "Cancelled"));
            }
            throw new Xunit.Sdk.XunitException($"Unexpected {request.Method} {request.Uri}");
        });

        var task = client.SignAsync(Sign(client, timeout: TimeSpan.FromSeconds(3)));
        await AsyncWait.UntilAsync(() => statusGets == 1);
        time.Advance(TimeSpan.FromSeconds(2));
        var ex = await Assert.ThrowsAsync<SealForgeException>(() => task);

        Assert.Equal(SealForgeFailureKind.Timeout, ex.Kind);
        Assert.Equal(JobId, ex.JobId);
        Assert.Equal(CancelConfirmation.Confirmed, ex.CancelConfirmation);
        Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(JobId.ToString("D"), ex.Message);
        Assert.Equal(1, cancelPosts);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
    }

    [Fact]
    public async Task UserCancellation_Cancel409ReportsUnconfirmedWithoutHidingOriginalReason()
    {
        var statusGets = 0;
        var cancelPosts = 0;
        var (_, handler, client) = Create((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs") return Created();
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}")
            {
                Interlocked.Increment(ref statusGets);
                return TestHttp.Json(200, TestHttp.StatusJson(JobId, "Processing"));
            }
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}/cancel")
            {
                Interlocked.Increment(ref cancelPosts);
                return TestHttp.Json(409, "{\"error\":\"job is processing\"}");
            }
            throw new Xunit.Sdk.XunitException($"Unexpected {request.Method} {request.Uri}");
        });

        using var cts = new CancellationTokenSource();
        var task = client.SignAsync(Sign(client), cancellationToken: cts.Token);
        await AsyncWait.UntilAsync(() => statusGets == 1);
        cts.Cancel();
        var ex = await Assert.ThrowsAsync<SealForgeException>(() => task);

        Assert.Equal(SealForgeFailureKind.UserCancelled, ex.Kind);
        Assert.Equal(JobId, ex.JobId);
        Assert.Equal(CancelConfirmation.RejectedOrTerminal, ex.CancelConfirmation);
        Assert.Contains("cancelled by the user", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HTTP 409", ex.Message);
        Assert.Contains(JobId.ToString("D"), ex.Message);
        Assert.Equal(1, cancelPosts);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
    }

    [Fact]
    public async Task CancelCleanup_UsesSeparateTimeoutAndReportsUnconfirmed()
    {
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var statusGets = 0;
        var cancelPosts = 0;
        var (time, _, client) = CreateAsync(async (request, ct) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs") return Created();
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}")
            {
                Interlocked.Increment(ref statusGets);
                return TestHttp.Json(200, TestHttp.StatusJson(JobId, "Queued"));
            }
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}/cancel")
            {
                Interlocked.Increment(ref cancelPosts);
                cleanupStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            throw new Xunit.Sdk.XunitException("Unexpected");
        }, new SealForgeClientOptions { CancelCleanupTimeout = TimeSpan.FromSeconds(5) });

        using var cts = new CancellationTokenSource();
        var task = client.SignAsync(Sign(client), cancellationToken: cts.Token);
        await AsyncWait.UntilAsync(() => statusGets == 1);
        cts.Cancel();
        await AsyncWait.UntilAsync(() => cleanupStarted.Task.IsCompletedSuccessfully);
        time.Advance(TimeSpan.FromSeconds(5));
        var ex = await Assert.ThrowsAsync<SealForgeException>(() => task);
        Assert.Equal(SealForgeFailureKind.UserCancelled, ex.Kind);
        Assert.Equal(CancelConfirmation.FailedUnconfirmed, ex.CancelConfirmation);
        Assert.Contains("could not be confirmed", ex.Message);
        Assert.Equal(1, cancelPosts);
    }

    [Fact]
    public async Task TerminalStatus_DoesNotAttemptCancelOrDownload()
    {
        var (_, handler, client) = Create((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs") return Created();
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}")
                return TestHttp.Json(200, TestHttp.StatusJson(JobId, "Failed", "VERIFY_FAILED", "bad signature"));
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var ex = await Assert.ThrowsAsync<SealForgeException>(() => client.SignAsync(Sign(client)));
        Assert.Equal(SealForgeFailureKind.JobFailed, ex.Kind);
        Assert.Equal(JobId, ex.JobId);
        Assert.Equal("VERIFY_FAILED", ex.ErrorCode);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/cancel", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TimeoutBeforeJobKnown_DoesNotCancelAndNoNewSubmission()
    {
        var (time, handler, client) = CreateAsync(async (request, ct) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var task = client.SignAsync(Sign(client, timeout: TimeSpan.FromSeconds(3)));
        await AsyncWait.UntilAsync(() => handler.Requests.Any(r => r.Method == HttpMethod.Post));
        time.Advance(TimeSpan.FromSeconds(3));
        var ex = await Assert.ThrowsAsync<SealForgeException>(() => task);
        Assert.Equal(SealForgeFailureKind.Timeout, ex.Kind);
        Assert.Null(ex.JobId);
        Assert.Equal(CancelConfirmation.NotAttempted, ex.CancelConfirmation);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/cancel", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Download429_RetriesSafeGetWithRetryAfterAndSameJob()
    {
        var downloadCalls = 0;
        var (time, handler, client) = Create((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post) return Created();
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}") return Ready();
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}/download")
            {
                var n = Interlocked.Increment(ref downloadCalls);
                return n == 1
                    ? TestHttp.Json(429, "{\"errorCode\":\"API_RATE_LIMITED\"}", retryAfter: "5")
                    : TestHttp.Binary(200, OutputBytes);
            }
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var task = client.SignAsync(Sign(client));
        await AsyncWait.UntilAsync(() => downloadCalls == 1);
        time.Advance(TimeSpan.FromSeconds(4.9));
        await Task.Delay(15);
        Assert.Equal(1, downloadCalls);
        time.Advance(TimeSpan.FromSeconds(0.1));
        var result = await task;
        Assert.Equal(2, downloadCalls);
        Assert.Equal(OutputSha, result.OutputSha256);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
    }

    [Fact]
    public async Task Status502_RetriesSafeGetWithinBudget()
    {
        var statusCalls = 0;
        var (time, _, client) = Create((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post) return Created();
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}")
            {
                return Interlocked.Increment(ref statusCalls) == 1
                    ? TestHttp.Json(503, "{\"error\":\"unavailable\"}")
                    : Ready();
            }
            if (request.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal))
                return TestHttp.Binary(200, OutputBytes);
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var task = client.SignAsync(Sign(client));
        await AsyncWait.UntilAsync(() => statusCalls == 1);
        time.Advance(TimeSpan.FromSeconds(2));
        var result = await task;
        Assert.Equal(2, statusCalls);
        Assert.Equal(OutputSha, result.OutputSha256);
    }

    [Fact]
    public void NupkgExtensions_NormalizeAndDeduplicateDeterministically()
    {
        var selection = NupkgSelection.FromExtensions(new[] { ".DLL, .exe", "dll" });
        Assert.Equal(new[] { ".dll", ".exe" }, selection.InnerExtensions);
        Assert.Empty(selection.InnerEntries);
        Assert.Equal(new[] { ("innerExtensions", ".dll"), ("innerExtensions", ".exe") }, NupkgSelection.ToFields(selection));
    }

    [Fact]
    public void NupkgExtensions_RejectUnsupportedOrEmpty()
    {
        Assert.Throws<ArgumentException>(() => NupkgSelection.FromExtensions(new[] { ".msi" }));
        Assert.Throws<ArgumentException>(() => NupkgSelection.FromExtensions(new[] { ".exe," }));
        Assert.Throws<ArgumentException>(() => NupkgSelection.FromExtensions(Array.Empty<string>()));
    }

    [Theory]
    [InlineData("/absolute.dll")]
    [InlineData("dir\\file.dll")]
    [InlineData("dir//file.dll")]
    [InlineData("dir/./file.dll")]
    [InlineData("dir/../file.dll")]
    [InlineData("dir/file\u0001.dll")]
    [InlineData("dir/*.dll")]
    [InlineData("dir/file?.dll")]
    [InlineData("dir/[a].dll")]
    [InlineData("dir/")]
    [InlineData("C:/dir/file.dll")]
    [InlineData("")]
    public void NupkgEntries_RejectUnsafePaths(string entry)
    {
        Assert.Throws<ArgumentException>(() => NupkgSelection.FromEntries(new[] { entry }));
    }

    [Fact]
    public void NupkgEntries_RespectLengthCaseAndThresholdBoundaries()
    {
        var long512 = new string('a', 508) + ".dll";
        Assert.Equal(512, long512.Length);
        Assert.Single(NupkgSelection.FromEntries(new[] { long512 }).InnerEntries);
        Assert.Throws<ArgumentException>(() => NupkgSelection.FromEntries(new[] { long512 + "x" }));

        Assert.Equal(2, NupkgSelection.FromEntries(new[] { "lib/A.dll", "lib/a.dll" }).InnerEntries.Count);
        Assert.Throws<ArgumentException>(() => NupkgSelection.FromEntries(new[] { "lib/A.dll", "lib/A.dll" }));
        Assert.Equal(new[] { "lib/A.dll" }, NupkgSelection.FromEntries(new[] { "lib/A.dll" }).InnerEntries);

        foreach (var count in new[] { 1, 64, 65, 96, 256 })
        {
            var entries = Enumerable.Range(0, count).Select(i => $"lib/net10.0/File{i}.dll").ToArray();
            Assert.Equal(count, NupkgSelection.FromEntries(entries).InnerEntries.Count);
        }
        var tooMany = Enumerable.Range(0, 257).Select(i => $"lib/net10.0/File{i}.dll").ToArray();
        Assert.Throws<ArgumentException>(() => NupkgSelection.FromEntries(tooMany));
    }

    [Fact]
    public async Task NupkgMultipart_PackageOnlyExtensionsAndExactEntries()
    {
        // Package only: no selection fields.
        {
            var (_, handler, client) = Create((request, _) =>
            {
                if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
                if (request.Method == HttpMethod.Post) return Created();
                if (request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}") return Ready();
                return TestHttp.Binary(200, OutputBytes);
            });
            await client.SignAsync(Sign(client, fileName: "Package.nupkg"));
            var multipart = MultipartInspector.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Post));
            Assert.Equal("Package.nupkg", multipart.Named("artifact").Single().FileName);
            Assert.Empty(multipart.Named("innerExtensions"));
            Assert.Empty(multipart.Named("innerEntries"));
            Assert.DoesNotContain(multipart.Parts, p => p.Name == "artifactType");
        }

        // Extension selector: repeated fields, normalized and deduplicated.
        {
            var (_, handler, client) = Create((request, _) =>
            {
                if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
                if (request.Method == HttpMethod.Post) return Created();
                if (request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}") return Ready();
                return TestHttp.Binary(200, OutputBytes);
            });
            await client.SignAsync(Sign(client, fileName: "Package.nupkg",
                selection: NupkgSelection.FromExtensions(new[] { ".EXE, .dll", ".exe" })));
            var post = handler.Requests.Single(r => r.Method == HttpMethod.Post);
            var multipart = MultipartInspector.Parse(post);
            Assert.Equal(new[] { ".dll", ".exe" }, multipart.FieldValues("innerExtensions"));
            Assert.Empty(multipart.Named("innerEntries"));
        }

        // Exact selector: preserve order and case, one field per path.
        {
            var (_, handler, client) = Create((request, _) =>
            {
                if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
                if (request.Method == HttpMethod.Post) return Created();
                if (request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}") return Ready();
                return TestHttp.Binary(200, OutputBytes);
            });
            var entries = new[] { "tools/B.exe", "lib/net10.0/A.dll", "lib/net10.0/a.dll" };
            await client.SignAsync(Sign(client, fileName: "Package.nupkg", selection: NupkgSelection.FromEntries(entries)));
            var multipart = MultipartInspector.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Post));
            Assert.Equal(entries, multipart.FieldValues("innerEntries"));
            Assert.Empty(multipart.Named("innerExtensions"));
        }
    }

    [Fact]
    public async Task OldServerRejects65EntriesWithLimitError_NoRetryAndNoFallback()
    {
        var postCount = 0;
        var (_, handler, client) = Create((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref postCount);
                return TestHttp.Json(400, "{\"error\":\"too many inner entries\",\"errorCode\":\"NUPKG_INNER_LIMIT_EXCEEDED\"}");
            }
            throw new Xunit.Sdk.XunitException("Unexpected call after limit error");
        });
        var entries = Enumerable.Range(0, 65).Select(i => $"lib/File{i}.dll").ToArray();
        var ex = await Assert.ThrowsAsync<SealForgeException>(() =>
            client.SignAsync(Sign(client, fileName: "Package.nupkg", selection: NupkgSelection.FromEntries(entries))));
        Assert.Equal(SealForgeFailureKind.Api, ex.Kind);
        Assert.Equal(400, ex.HttpStatusCode);
        Assert.Equal("NUPKG_INNER_LIMIT_EXCEEDED", ex.ErrorCode);
        Assert.Equal(1, postCount);
        var multipart = MultipartInspector.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Post));
        Assert.Equal(65, multipart.Named("innerEntries").Count());
        Assert.Empty(multipart.Named("innerExtensions"));
        Assert.Empty(multipart.Named("artifactType"));
    }

    [Fact]
    public async Task NupkgSelectionOnNonNupkg_RejectedBeforeAnyHttp()
    {
        var (_, handler, client) = Create((_, _) => throw new Xunit.Sdk.XunitException("No request expected"));
        var ex = await Assert.ThrowsAsync<SealForgeException>(() =>
            client.SignAsync(Sign(client, fileName: "MyApp.exe", selection: NupkgSelection.FromEntries(new[] { "a.dll" }))));
        Assert.Equal(SealForgeFailureKind.InvalidRequest, ex.Kind);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task PendingApproval_WaitsOnSameJobWithoutOpeningAnotherSubmission()
    {
        var statuses = new Queue<string>(new[] { "PendingApproval", "PendingApproval", "ReadyForDownload" });
        var statusCalls = 0;
        var (time, handler, client) = Create((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
                return TestHttp.Json(201, TestHttp.StatusJson(JobId, "Queued"), location: $"/api/v1/jobs/{JobId:D}");
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}")
            {
                Interlocked.Increment(ref statusCalls);
                var status = statuses.Dequeue();
                return TestHttp.Json(200, TestHttp.StatusJson(JobId, status, outputSha256: status == "ReadyForDownload" ? OutputSha : null));
            }
            return TestHttp.Binary(200, OutputBytes);
        });
        var events = new List<SignEvent>();
        var task = client.SignAsync(Sign(client), e => events.Add(e));
        await AsyncWait.UntilAsync(() => statusCalls == 1);
        time.Advance(TimeSpan.FromSeconds(2));
        await AsyncWait.UntilAsync(() => statusCalls == 2);
        time.Advance(TimeSpan.FromSeconds(4));
        await AsyncWait.UntilAsync(() => statusCalls == 3);
        var result = await task;
        Assert.Equal(JobId, result.JobId);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        Assert.Single(events.OfType<JobStatusEvent>(), e => e.Status == "PendingApproval");
        Assert.Single(events.OfType<JobStatusEvent>(), e => e.Status == "ReadyForDownload");
    }
}
