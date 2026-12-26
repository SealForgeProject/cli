using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SealForge.Client;

namespace SealForge.Client.Tests;

public class ClientFlowTests
{
    private static readonly Uri BaseUri = new("https://sealforge.test/");
    private static readonly Guid AssignmentId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherAssignmentId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid JobId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly byte[] InputBytes = Encoding.UTF8.GetBytes("input-artifact-bytes");
    private static readonly byte[] OutputBytes = Encoding.UTF8.GetBytes("signed-output-bytes");
    private static readonly string OutputSha = TestHttp.ShaHex(OutputBytes);
    private const string ApiKey = "unit-test-api-key-DO-NOT-LEAK";

    private sealed class Harness
    {
        public required ManualTimeProvider Time { get; init; }
        public required ScriptedHandler Handler { get; init; }
        public required SealForgeClient Client { get; init; }
        public MemoryStream? DownloadSink { get; set; }
        public List<SignEvent> Events { get; } = new();
        public int DownloadOpenCount { get; set; }
    }

    private static Harness BuildHarness(ManualTimeProvider clock, ScriptedHandler handler, SealForgeClientOptions? options)
    {
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        return new Harness
        {
            Time = clock,
            Handler = handler,
            Client = new SealForgeClient(http, clock, options ?? new SealForgeClientOptions())
        };
    }

    private static Harness CreateSimple(
        Func<RecordedRequest, HttpResponseMessage> responder,
        SealForgeClientOptions? options = null,
        ManualTimeProvider? time = null)
    {
        var clock = time ?? new ManualTimeProvider();
        return BuildHarness(clock, new ScriptedHandler(responder), options);
    }

    private SignRequest Request(
        Harness h,
        byte[]? input = null,
        string fileName = "MyApp.exe",
        NupkgSelection? selection = null,
        TimeSpan? timeout = null,
        string? correlationId = null,
        Func<CancellationToken, ValueTask<Stream>>? openArtifact = null,
        Func<CancellationToken, ValueTask<Stream>>? openDownload = null)
    {
        var bytes = input ?? InputBytes;
        return new SignRequest
        {
            Connection = new SealForgeConnection(BaseUri, ApiKey),
            AssignmentId = AssignmentId,
            FileName = fileName,
            OpenArtifactStream = openArtifact ?? (_ => ValueTask.FromResult<Stream>(new MemoryStream(bytes, writable: false))),
            OpenDownloadStream = openDownload ?? (_ =>
            {
                h.DownloadOpenCount++;
                h.DownloadSink = new MemoryStream();
                return ValueTask.FromResult<Stream>(h.DownloadSink);
            }),
            InnerSelection = selection ?? NupkgSelection.PackageOnly,
            Timeout = timeout ?? TimeSpan.FromMinutes(15),
            ClientCorrelationId = correlationId
        };
    }

    private static HttpResponseMessage Permissions(
        string? capability = "v1",
        bool supportsVsto = false,
        string? vstoCapability = null,
        params (Guid, string, bool, string, string)[] permissions)
    {
        if (permissions.Length == 0)
            permissions = new[] { (AssignmentId, "release", true, "EV Token", "ABCDEF0123456789") };
        var json = supportsVsto
            ? TestHttp.PermissionArrayWithVsto(permissions.Select(p => (p.Item1, p.Item2, p.Item3, p.Item4, p.Item5, true)).ToArray())
            : TestHttp.PermissionArray(permissions);
        return TestHttp.Json(200, json, idempotencyCapability: capability, vstoCapability: vstoCapability);
    }

    private static string Status(Guid id, string status, string? outputSha = null, string? errorCode = null, string? failureReason = null)
        => TestHttp.StatusJson(id, status, errorCode, failureReason, outputSha);

    private static HttpResponseMessage SubmitCreated(int status = 201, string? location = null)
        => TestHttp.Json(status, Status(JobId, "Queued"), location ?? $"/api/v1/jobs/{JobId:D}");

    private static HttpResponseMessage ReadyStatus(string? outputSha, Guid? jobId = null)
        => TestHttp.Json(200, Status(jobId ?? JobId, "ReadyForDownload", outputSha: outputSha));

    private static HttpResponseMessage DownloadOk(byte[]? bytes = null, string? contentType = "application/octet-stream")
        => TestHttp.Binary(200, bytes ?? OutputBytes, contentType);

    private static async Task<SealForgeException> ExpectSignFailureAsync(Harness h, SignRequest request)
    {
        var task = h.Client.SignAsync(request, e => h.Events.Add(e));
        return await Assert.ThrowsAsync<SealForgeException>(() => task);
    }

    [Fact]
    public async Task FullSuccess_UsesExpectedEndpointsAndStreamsMultipart()
    {
        var h = CreateSimple(request =>
        {
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == "/api/v1/signing-permissions")
                return Permissions();
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs")
                return SubmitCreated();
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}")
                return ReadyStatus(OutputSha);
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}/download")
                return DownloadOk();
            throw new Xunit.Sdk.XunitException($"Unexpected {request.Method} {request.Uri}");
        });

        var request = Request(h, correlationId: "build-42");
        var result = await h.Client.SignAsync(request, e => h.Events.Add(e));

        Assert.Equal(JobId, result.JobId);
        Assert.Equal("ReadyForDownload", result.FinalStatus);
        Assert.Equal(OutputSha, result.OutputSha256);
        Assert.Equal(TestHttp.ShaHex(InputBytes), result.InputSha256);
        Assert.Equal(InputBytes.Length, result.InputLength);
        Assert.Equal(OutputBytes.Length, result.OutputLength);
        Assert.True(result.SupportsIdempotency);
        Assert.False(result.Replayed);
        Assert.Equal(OutputBytes, h.DownloadSink!.ToArray());

        Assert.Equal(4, h.Handler.Requests.Count);
        Assert.DoesNotContain(h.Handler.Requests, r => r.Uri.AbsolutePath == "/health");
        Assert.Equal(
            new[]
            {
                "GET /api/v1/signing-permissions",
                "POST /api/v1/jobs",
                $"GET /api/v1/jobs/{JobId:D}",
                $"GET /api/v1/jobs/{JobId:D}/download"
            },
            h.Handler.Requests.Select(r => $"{r.Method.Method} {r.Uri.AbsolutePath}").ToArray());

        foreach (var recorded in h.Handler.Requests)
        {
            Assert.Equal("Bearer", recorded.Headers["Authorization"].Single().Split(' ')[0]);
            Assert.Equal($"Bearer {ApiKey}", recorded.Headers["Authorization"].Single());
            Assert.False(recorded.Headers.ContainsKey("Cookie"));
        }

        var post = h.Handler.Requests[1];
        var key = post.Headers["Idempotency-Key"].Single();
        Assert.Matches(new Regex("^\"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\"$"), key);

        var multipart = MultipartInspector.Parse(post);
        Assert.Equal(new[] { "artifact", "assignmentId", "clientCorrelationId" }, multipart.Parts.Select(p => p.Name).ToArray());
        var artifact = multipart.Named("artifact").Single();
        Assert.Equal("MyApp.exe", artifact.FileName);
        Assert.Equal(InputBytes, artifact.Data);
        Assert.Equal(AssignmentId.ToString("D"), multipart.FieldValues("assignmentId").Single());
        Assert.Equal("build-42", multipart.FieldValues("clientCorrelationId").Single());
        Assert.Empty(multipart.Named("artifactType"));
        Assert.Empty(multipart.Named("innerExtensions"));
        Assert.Empty(multipart.Named("innerEntries"));
        Assert.Equal("application/octet-stream", artifact.ContentType);

        Assert.Contains(h.Events, e => e is JobAcceptedEvent a && a.JobId == JobId && !a.Replayed);
        Assert.Contains(h.Events, e => e is JobStatusEvent s && s.Status == "ReadyForDownload");
    }

    [Fact]
    public async Task Permissions_SelectedAssignmentMissing_PostsNothing()
    {
        var h = CreateSimple(_ => Permissions(permissions: new[]
        {
            (OtherAssignmentId, "other", false, "Other Cert", "1234")
        }));
        var ex = await ExpectSignFailureAsync(h, Request(h));
        Assert.Equal(SealForgeFailureKind.Permission, ex.Kind);
        Assert.Equal(SealForgeStage.ListPermissions, ex.Stage);
        Assert.Single(h.Handler.Requests);
        Assert.Equal("GET", h.Handler.Requests[0].Method.Method);
    }

    [Fact]
    public async Task Permissions_CapabilityHeaderParsing_IsStrict()
    {
        var cases = new (string[]? HeaderValues, bool Expected)[]
        {
            (null, false),
            (new[] { "v1" }, true),
            (new[] { " v1 " }, true),
            (new[] { "V1" }, false),
            (new[] { "v2" }, false),
            (new[] { "v1", "v2" }, false),
            (new[] { "" }, false)
        };
        foreach (var (headerValues, expected) in cases)
        {
            var h = CreateSimple(_ =>
            {
                var response = TestHttp.Json(200, TestHttp.PermissionArray((AssignmentId, "a", false, "b", "c")));
                if (headerValues is not null)
                    response.Headers.TryAddWithoutValidation("SealForge-Job-Idempotency", headerValues);
                return response;
            });
            var parsed = await h.Client.GetSigningPermissionsAsync(new SealForgeConnection(BaseUri, ApiKey));
            Assert.Equal(expected, parsed.SupportsIdempotency);
        }
    }

    [Fact]
    public async Task VstoCapabilityHeaderParsing_IsStrict()
    {
        var cases = new (string[]? HeaderValues, bool Expected)[]
        {
            (null, false),
            (new[] { "v1" }, true),
            (new[] { " v1 " }, true),
            (new[] { "V1" }, false),
            (new[] { "v2" }, false),
            (new[] { "v1", "v2" }, false),
            (new[] { "" }, false)
        };
        foreach (var (headerValues, expected) in cases)
        {
            var h = CreateSimple(_ =>
            {
                var response = TestHttp.Json(200,
                    TestHttp.PermissionArrayWithVsto((AssignmentId, "a", false, "b", "c", true)),
                    idempotencyCapability: "v1");
                if (headerValues is not null)
                    response.Headers.TryAddWithoutValidation("SealForge-Vsto-Signing", headerValues);
                return response;
            });
            var parsed = await h.Client.GetSigningPermissionsAsync(new SealForgeConnection(BaseUri, ApiKey));
            Assert.Equal(expected, parsed.SupportsVsto);
        }
    }

    [Fact]
    public async Task Permissions_ParseSupportsVstoPerPermission_DefaultsFalse()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        var json = $$"""
        [
          {"assignmentId":"{{first.ToString("D")}}","name":"rsa","requiresAdminApproval":false,"supportsVsto":true,"certificateLabel":"L","certificateThumbprint":"T"},
          {"assignmentId":"{{second.ToString("D")}}","name":"off","requiresAdminApproval":false,"supportsVsto":false,"certificateLabel":"L","certificateThumbprint":"T"},
          {"assignmentId":"{{third.ToString("D")}}","name":"missing","requiresAdminApproval":false,"certificateLabel":"L","certificateThumbprint":"T"}
        ]
        """;
        var h = CreateSimple(_ => TestHttp.Json(200, json, idempotencyCapability: "v1", vstoCapability: "v1"));

        var parsed = await h.Client.GetSigningPermissionsAsync(new SealForgeConnection(BaseUri, ApiKey));

        Assert.True(parsed.SupportsVsto);
        Assert.Equal(3, parsed.Permissions.Count);
        Assert.True(parsed.Permissions.Single(p => p.AssignmentId == first).SupportsVsto);
        Assert.False(parsed.Permissions.Single(p => p.AssignmentId == second).SupportsVsto);
        Assert.False(parsed.Permissions.Single(p => p.AssignmentId == third).SupportsVsto);
    }

    [Theory]
    [InlineData("MyApp.exe", true)]
    [InlineData("MyApp.dll", true)]
    [InlineData("MySetup.msi", true)]
    [InlineData("Package.nupkg", true)]
    [InlineData("AddIn.vsto.zip", true)]
    [InlineData("ADDIN.VSTO.ZIP", true)]
    [InlineData("archive.zip", false)]
    [InlineData("archive.vsto.zip.zip", false)]
    [InlineData("AddIn.vsto", false)]
    public void SupportedArtifactExtensions_AcceptVstoCompoundSuffixOnly(string fileName, bool expected)
    {
        Assert.Equal(expected, ServerEndpoint.IsSupportedArtifactExtension(fileName));
    }

    [Theory]
    [InlineData("AddIn.vsto.zip")]
    [InlineData("ADDIN.VSTO.ZIP")]
    public async Task VstoBundle_WithCapabilityAndVstoPermission_SignsAsSingleArtifact(string fileName)
    {
        var h = CreateSimple(request =>
        {
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == "/api/v1/signing-permissions")
                return Permissions(supportsVsto: true, vstoCapability: "v1");
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs")
                return SubmitCreated();
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}")
                return ReadyStatus(OutputSha);
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}/download")
                return DownloadOk();
            throw new Xunit.Sdk.XunitException($"Unexpected {request.Method} {request.Uri}");
        });

        var result = await h.Client.SignAsync(Request(h, fileName: fileName));

        Assert.Equal(JobId, result.JobId);
        Assert.Equal(OutputSha, result.OutputSha256);
        Assert.Equal(OutputBytes, h.DownloadSink!.ToArray());
        var post = h.Handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        var multipart = MultipartInspector.Parse(post);
        var artifact = multipart.Named("artifact").Single();
        Assert.Equal(fileName, artifact.FileName);
        Assert.Equal(InputBytes, artifact.Data);
        Assert.Empty(multipart.Named("artifactType"));
        Assert.Empty(multipart.Named("innerExtensions"));
        Assert.Empty(multipart.Named("innerEntries"));
    }

    [Fact]
    public async Task VstoBundle_ServerWithoutVstoCapability_FailsBeforeUpload()
    {
        var sourceOpened = false;
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions")
                return Permissions(supportsVsto: true);
            throw new Xunit.Sdk.XunitException("Unexpected request after missing VSTO capability");
        });
        var request = Request(h, fileName: "AddIn.vsto.zip", openArtifact: _ =>
        {
            sourceOpened = true;
            return ValueTask.FromResult<Stream>(new MemoryStream(InputBytes, writable: false));
        });

        var ex = await ExpectSignFailureAsync(h, request);

        Assert.Equal(SealForgeFailureKind.Api, ex.Kind);
        Assert.Equal(SealForgeStage.ListPermissions, ex.Stage);
        Assert.Contains("SealForge-Vsto-Signing", ex.Message);
        Assert.False(sourceOpened);
        Assert.Single(h.Handler.Requests);
    }

    [Fact]
    public async Task VstoBundle_PermissionWithoutVsto_FailsBeforeUpload()
    {
        var sourceOpened = false;
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions")
                return Permissions(supportsVsto: false, vstoCapability: "v1");
            throw new Xunit.Sdk.XunitException("Unexpected request after permission rejection");
        });
        var request = Request(h, fileName: "AddIn.vsto.zip", openArtifact: _ =>
        {
            sourceOpened = true;
            return ValueTask.FromResult<Stream>(new MemoryStream(InputBytes, writable: false));
        });

        var ex = await ExpectSignFailureAsync(h, request);

        Assert.Equal(SealForgeFailureKind.Permission, ex.Kind);
        Assert.Equal(SealForgeStage.ListPermissions, ex.Stage);
        Assert.Contains("VSTO", ex.Message);
        Assert.False(sourceOpened);
        Assert.Single(h.Handler.Requests);
    }

    [Fact]
    public async Task Auth401And403_StopWithoutRetry_AndNeverRetryAsRateLimit()
    {
        foreach (var status in new[] { 401, 403 })
        {
            var h = CreateSimple(_ => TestHttp.Json(status, "{\"error\":\"denied\",\"errorCode\":\"API_RATE_LIMITED\"}", retryAfter: "1"));
            var ex = await ExpectSignFailureAsync(h, Request(h));
            Assert.Equal(status == 401 ? SealForgeFailureKind.Authentication : SealForgeFailureKind.Permission, ex.Kind);
            Assert.Equal(status, ex.HttpStatusCode);
            Assert.Single(h.Handler.Requests);
            Assert.Equal(TimeSpan.Zero, h.Time.GetUtcNow() - new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        }
    }

    [Fact]
    public async Task PostIdempotencyKey_DiffersPerIntentionalSignCall()
    {
        var keys = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var h = CreateSimple(request =>
            {
                if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
                if (request.Method == HttpMethod.Post) return SubmitCreated();
                if (request.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal)) return DownloadOk();
                return ReadyStatus(OutputSha);
            });
            await h.Client.SignAsync(Request(h));
            keys.Add(h.Handler.Requests.Single(r => r.Method == HttpMethod.Post).Headers["Idempotency-Key"].Single());
        }
        Assert.NotEqual(keys[0], keys[1]);
    }

    [Fact]
    public async Task RetryWithoutIdempotencySupport_TransportFailureIsNotRetried()
    {
        var postCount = 0;
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions")
                return Permissions(capability: null);
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref postCount);
                throw new HttpRequestException("connection dropped");
            }
            throw new Xunit.Sdk.XunitException("Unexpected request");
        });

        var ex = await ExpectSignFailureAsync(h, Request(h));
        Assert.Equal(SealForgeFailureKind.AmbiguousSubmission, ex.Kind);
        Assert.True(ex.SubmissionOutcomeUnknown);
        Assert.Equal(1, postCount);
        Assert.DoesNotContain(h.Handler.Requests, r => r.Headers.ContainsKey("Idempotency-Key"));
        Assert.Equal(TimeSpan.Zero, h.Time.GetUtcNow() - new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task RetryWithIdempotencySupport_ReusesKeyAndBytes_FreshHttpMessage()
    {
        var postCount = 0;
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
            {
                var n = Interlocked.Increment(ref postCount);
                if (n == 1) throw new HttpRequestException("response lost");
                return TestHttp.Json(200, Status(JobId, "Queued", outputSha: "ignored-on-replay"),
                    location: $"/api/v1/jobs/{JobId:D}", replay: "true");
            }
            if (request.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal)) return DownloadOk();
            return ReadyStatus(OutputSha);
        });

        var task = h.Client.SignAsync(Request(h));
        await AsyncWait.UntilAsync(() => postCount == 1);
        await Task.Delay(20);
        h.Time.Advance(TimeSpan.FromSeconds(2));
        var result = await task;

        Assert.True(result.Replayed);
        Assert.Equal(2, postCount);
        var posts = h.Handler.Requests.Where(r => r.Method == HttpMethod.Post).ToArray();
        Assert.Equal(2, posts.Length);
        Assert.Equal(posts[0].Headers["Idempotency-Key"].Single(), posts[1].Headers["Idempotency-Key"].Single());
        Assert.Equal(InputBytes, MultipartInspector.Parse(posts[0]).Named("artifact").Single().Data);
        Assert.Equal(InputBytes, MultipartInspector.Parse(posts[1]).Named("artifact").Single().Data);
        Assert.Single(h.Handler.Requests, r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}");
    }

    [Fact]
    public async Task SourceChangedBeforeRetry_IsNotResent()
    {
        var source = new byte[] { 1, 2, 3, 4 };
        var postCount = 0;
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref postCount);
                source = new byte[] { 1, 2, 3, 5 };
                throw new HttpRequestException("response lost");
            }
            throw new Xunit.Sdk.XunitException("Unexpected request");
        });
        var task = h.Client.SignAsync(Request(
            h,
            input: source,
            openArtifact: _ => ValueTask.FromResult<Stream>(new MemoryStream(source.ToArray(), writable: false))));
        await AsyncWait.UntilAsync(() => postCount == 1);
        await Task.Delay(10);
        h.Time.Advance(TimeSpan.FromSeconds(2));
        var ex = await Assert.ThrowsAsync<SealForgeException>(() => task);
        Assert.Equal(SealForgeFailureKind.SourceChanged, ex.Kind);
        Assert.Equal(1, postCount);
    }

    [Fact]
    public async Task Misleading200Responses_AreRejected()
    {
        // 200 without Idempotency-Replayed: true
        var h1 = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
                return TestHttp.Json(200, Status(JobId, "Queued"), location: $"/api/v1/jobs/{JobId:D}");
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var ex1 = await ExpectSignFailureAsync(h1, Request(h1));
        Assert.Equal(SealForgeFailureKind.Api, ex1.Kind);
        Assert.Equal(1, h1.Handler.Requests.Count(r => r.Method == HttpMethod.Post));

        // 200 replay true but Location mismatches body jobId
        var otherJob = Guid.NewGuid();
        var h2 = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
                return TestHttp.Json(200, Status(JobId, "Queued"), location: $"/api/v1/jobs/{otherJob:D}", replay: "true");
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var ex2 = await ExpectSignFailureAsync(h2, Request(h2));
        Assert.Equal(SealForgeFailureKind.Api, ex2.Kind);

        // 200 replay true but missing Location
        var h3 = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
                return TestHttp.Json(200, Status(JobId, "Queued"), replay: "true");
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var ex3 = await ExpectSignFailureAsync(h3, Request(h3));
        Assert.Equal(SealForgeFailureKind.Api, ex3.Kind);

        // 200 without idempotency support and even with replay header must fail
        var h4 = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions(capability: null);
            if (request.Method == HttpMethod.Post)
                return TestHttp.Json(200, Status(JobId, "Queued"), location: $"/api/v1/jobs/{JobId:D}", replay: "true");
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var ex4 = await ExpectSignFailureAsync(h4, Request(h4));
        Assert.Equal(SealForgeFailureKind.Api, ex4.Kind);

        // 201 with mismatched Location must fail too
        var h5 = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
                return SubmitCreated(location: $"/api/v1/jobs/{otherJob:D}");
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var ex5 = await ExpectSignFailureAsync(h5, Request(h5));
        Assert.Equal(SealForgeFailureKind.Api, ex5.Kind);
    }

    [Fact]
    public async Task Idempotency409InProgress_WaitsRetryAfterAndReusesSameKey()
    {
        var postCount = 0;
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
            {
                var n = Interlocked.Increment(ref postCount);
                if (n == 1)
                    return TestHttp.Json(409, "{\"error\":\"in progress\",\"errorCode\":\"IDEMPOTENCY_IN_PROGRESS\"}", retryAfter: "5");
                return SubmitCreated();
            }
            if (request.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal)) return DownloadOk();
            return ReadyStatus(OutputSha);
        });
        var task = h.Client.SignAsync(Request(h));
        await AsyncWait.UntilAsync(() => postCount == 1);
        h.Time.Advance(TimeSpan.FromSeconds(4));
        await Task.Delay(20);
        Assert.Equal(1, postCount);
        h.Time.Advance(TimeSpan.FromSeconds(1));
        var result = await task;
        Assert.Equal(JobId, result.JobId);
        var posts = h.Handler.Requests.Where(r => r.Method == HttpMethod.Post).ToArray();
        Assert.Equal(2, posts.Length);
        Assert.Equal(posts[0].Headers["Idempotency-Key"].Single(), posts[1].Headers["Idempotency-Key"].Single());
    }

    [Fact]
    public async Task Idempotency409OtherAnd422Reused_DoNotRetry()
    {
        foreach (var (status, code) in new[] { (409, "CONFLICT"), (422, "IDEMPOTENCY_KEY_REUSED") })
        {
            var h = CreateSimple(request =>
            {
                if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
                if (request.Method == HttpMethod.Post)
                    return TestHttp.Json(status, $"{{\"error\":\"no\",\"errorCode\":\"{code}\"}}", retryAfter: "1");
                throw new Xunit.Sdk.XunitException("Unexpected");
            });
            var ex = await ExpectSignFailureAsync(h, Request(h));
            Assert.Equal(SealForgeFailureKind.Api, ex.Kind);
            Assert.Equal(status, ex.HttpStatusCode);
            Assert.Equal(code, ex.ErrorCode);
            Assert.Single(h.Handler.Requests, r => r.Method == HttpMethod.Post);
            Assert.Equal(TimeSpan.Zero, h.Time.GetUtcNow() - new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        }
    }

    [Fact]
    public async Task StatusWaitingStatesAndTokenLock_ContinueSameJobWithoutNewPost()
    {
        var statuses = new Queue<string>(new[]
        {
            "Created", "Queued", "PendingApproval", "AwaitingPin", "BlockedByTokenState", "Processing", "ReadyForDownload"
        });
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
                return TestHttp.Json(200, Status(JobId, "Queued"), location: $"/api/v1/jobs/{JobId:D}", replay: "true");
            if (request.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal)) return DownloadOk();
            var status = statuses.Dequeue();
            return TestHttp.Json(200, Status(JobId, status, status == "ReadyForDownload" ? OutputSha : null));
        });
        var task = h.Client.SignAsync(Request(h), e => h.Events.Add(e));
        await AdvanceUntilCompleteAsync(h, task);
        var result = await task;
        Assert.Equal(JobId, result.JobId);
        Assert.Single(h.Handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal(7, h.Handler.Requests.Count(r => r.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}"));
        var emitted = h.Events.OfType<JobStatusEvent>().Select(e => e.Status).ToArray();
        Assert.Contains("PendingApproval", emitted);
        Assert.Contains("AwaitingPin", emitted);
        Assert.Contains("BlockedByTokenState", emitted);
        Assert.Contains("ReadyForDownload", emitted);
        Assert.Equal(emitted.Length, emitted.Distinct().Count());
    }

    [Fact]
    public async Task TerminalJobStatuses_StopWithoutDownload()
    {
        foreach (var (status, kind) in new[]
        {
            ("Failed", SealForgeFailureKind.JobFailed),
            ("Rejected", SealForgeFailureKind.JobRejected),
            ("Cancelled", SealForgeFailureKind.JobCancelled),
            ("Expired", SealForgeFailureKind.JobExpired)
        })
        {
            var h = CreateSimple(request =>
            {
                if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
                if (request.Method == HttpMethod.Post) return SubmitCreated();
                if (request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}")
                    return TestHttp.Json(200, TestHttp.StatusJson(JobId, status, "E_CODE", "DETAIL_42"));
                throw new Xunit.Sdk.XunitException("Unexpected download");
            });
            var ex = await ExpectSignFailureAsync(h, Request(h));
            Assert.Equal(kind, ex.Kind);
            Assert.Equal(JobId, ex.JobId);
            Assert.Equal("E_CODE", ex.ErrorCode);
            Assert.Contains("DETAIL_42", ex.Message);
            Assert.DoesNotContain(h.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task UnknownOrMismatchedStatusResponse_FailsClosed()
    {
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post) return SubmitCreated();
            return TestHttp.Json(200, Status(JobId, "Teleported"));
        });
        var ex = await ExpectSignFailureAsync(h, Request(h));
        Assert.Equal(SealForgeFailureKind.Api, ex.Kind);
        Assert.Equal(JobId, ex.JobId);

        var other = Guid.NewGuid();
        var h2 = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post) return SubmitCreated();
            return ReadyStatus(OutputSha, jobId: other);
        });
        var ex2 = await ExpectSignFailureAsync(h2, Request(h2));
        Assert.Equal(SealForgeFailureKind.Api, ex2.Kind);
        Assert.Equal(JobId, ex2.JobId);
    }

    [Fact]
    public async Task MissingInvalidOutputSha256_NeverDownloadsOrStartsNewJob()
    {
        foreach (var value in new string?[] { null, "", "ABC", new string('a', 63), new string('A', 64), new string('g', 64) })
        {
            var h = CreateSimple(request =>
            {
                if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
                if (request.Method == HttpMethod.Post) return SubmitCreated();
                return TestHttp.Json(200, Status(JobId, "ReadyForDownload", outputSha: value));
            });
            var ex = await ExpectSignFailureAsync(h, Request(h));
            Assert.Equal(SealForgeFailureKind.MissingOutputDigest, ex.Kind);
            Assert.Equal(JobId, ex.JobId);
            Assert.DoesNotContain(h.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal));
            Assert.Single(h.Handler.Requests, r => r.Method == HttpMethod.Post);
            Assert.Equal(0, h.DownloadOpenCount);
        }
    }

    [Fact]
    public async Task OutputSha256OnlyComesFromReadyStatus_NotFromSubmitOrCancel()
    {
        // Submit response includes outputSha256, but live status is Ready without it => must fail.
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
                return TestHttp.Json(201, Status(JobId, "Queued", outputSha: OutputSha), location: $"/api/v1/jobs/{JobId:D}");
            return TestHttp.Json(200, Status(JobId, "ReadyForDownload"));
        });
        var ex = await ExpectSignFailureAsync(h, Request(h));
        Assert.Equal(SealForgeFailureKind.MissingOutputDigest, ex.Kind);
        Assert.Equal(JobId, ex.JobId);
    }

    [Fact]
    public async Task DownloadRejectsWrongContentTypeIncompleteAndDigestMismatch_PreservingSinkStateForCallerCleanup()
    {
        var cases = new (Func<HttpResponseMessage> response, SealForgeFailureKind kind)[]
        {
            (() => TestHttp.Binary(200, OutputBytes, "application/json"), SealForgeFailureKind.Integrity),
            (() => TestHttp.Binary(206, OutputBytes, "application/octet-stream"), SealForgeFailureKind.IncompleteDownload),
            (() => TestHttp.Binary(200, OutputBytes, "text/html"), SealForgeFailureKind.Integrity),
            (() => TestHttp.Binary(200, Array.Empty<byte>(), "application/octet-stream"), SealForgeFailureKind.IncompleteDownload),
            (() => TestHttp.Binary(200, OutputBytes, "application/octet-stream", contentLength: OutputBytes.Length + 5), SealForgeFailureKind.IncompleteDownload),
            (() => TestHttp.Binary(200, OutputBytes[..^1].Concat(new byte[] { 0 }).ToArray(), "application/octet-stream"), SealForgeFailureKind.Integrity),
            (() => TestHttp.Binary(403, Encoding.UTF8.GetBytes("{\"error\":\"download denied\"}"), "application/json"), SealForgeFailureKind.Permission),
            (() => TestHttp.Binary(404, Encoding.UTF8.GetBytes("{\"error\":\"missing\"}"), "application/json"), SealForgeFailureKind.Api)
        };

        foreach (var (responseFactory, expectedKind) in cases)
        {
            var h = CreateSimple(request =>
            {
                if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
                if (request.Method == HttpMethod.Post) return SubmitCreated();
                if (request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}") return ReadyStatus(OutputSha);
                return responseFactory();
            });
            var ex = await ExpectSignFailureAsync(h, Request(h));
            Assert.Equal(expectedKind, ex.Kind);
            Assert.Equal(JobId, ex.JobId);
            Assert.Single(h.Handler.Requests, r => r.Method == HttpMethod.Post);
            Assert.Single(h.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task DownloadTruncatedStream_FailsAsIncomplete()
    {
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post) return SubmitCreated();
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}") return ReadyStatus(OutputSha);
            if (request.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal))
            {
                var truncated = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new ThrowingReadStream(OutputBytes))
                };
                truncated.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                return truncated;
            }
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var ex = await ExpectSignFailureAsync(h, Request(h));
        Assert.Equal(SealForgeFailureKind.IncompleteDownload, ex.Kind);
        Assert.Equal(JobId, ex.JobId);
    }

    private static HttpResponseMessage UnreadableJsonResponse(int status, string? retryAfter = null, string? location = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StreamContent(new ThrowingResponseStream())
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (retryAfter is not null) response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        if (location is not null) response.Headers.TryAddWithoutValidation("Location", location);
        return response;
    }

    [Fact]
    public async Task Post429WithoutIdempotencySupport_IsSingleRateLimitErrorWithRetryAfter()
    {
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions(capability: null);
            if (request.Method == HttpMethod.Post)
                return TestHttp.Json(429, "{\"error\":\"quota exceeded\",\"errorCode\":\"API_RATE_LIMITED\"}", retryAfter: "30");
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var ex = await ExpectSignFailureAsync(h, Request(h));
        Assert.Equal(SealForgeFailureKind.Api, ex.Kind);
        Assert.Equal(429, ex.HttpStatusCode);
        Assert.Equal("API_RATE_LIMITED", ex.ErrorCode);
        Assert.Equal(TimeSpan.FromSeconds(30), ex.RetryAfter);
        var post = Assert.Single(h.Handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.False(post.Headers.ContainsKey("Idempotency-Key"));
        Assert.Equal(TimeSpan.Zero, h.Time.GetUtcNow() - new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task Post429WithIdempotencySupportAndUnreadableBody_WaitsRetryAfterAndReusesKeyAndContent()
    {
        var postCount = 0;
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
            {
                var n = Interlocked.Increment(ref postCount);
                return n == 1
                    ? UnreadableJsonResponse(429, retryAfter: "30")
                    : SubmitCreated();
            }
            if (request.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal)) return DownloadOk();
            return ReadyStatus(OutputSha);
        });
        var task = h.Client.SignAsync(Request(h));
        await AsyncWait.UntilAsync(() => postCount == 1);
        await Task.Delay(20);
        h.Time.Advance(TimeSpan.FromSeconds(29.9));
        await Task.Delay(15);
        Assert.Equal(1, postCount);
        h.Time.Advance(TimeSpan.FromSeconds(0.1));
        var result = await task;
        Assert.Equal(JobId, result.JobId);
        var posts = h.Handler.Requests.Where(r => r.Method == HttpMethod.Post).ToArray();
        Assert.Equal(2, posts.Length);
        Assert.Equal(posts[0].Headers["Idempotency-Key"].Single(), posts[1].Headers["Idempotency-Key"].Single());
        Assert.Equal(InputBytes, MultipartInspector.Parse(posts[0]).Named("artifact").Single().Data);
        Assert.Equal(InputBytes, MultipartInspector.Parse(posts[1]).Named("artifact").Single().Data);
    }

    [Fact]
    public async Task UnreadableErrorBody_Preserves401And403WithoutRetryForGetAndPost()
    {
        foreach (var status in new[] { 401, 403 })
        {
            var get = CreateSimple(_ => UnreadableJsonResponse(status, retryAfter: "1"));
            var getEx = await ExpectSignFailureAsync(get, Request(get));
            Assert.Equal(status == 401 ? SealForgeFailureKind.Authentication : SealForgeFailureKind.Permission, getEx.Kind);
            Assert.Equal(status, getEx.HttpStatusCode);
            Assert.Single(get.Handler.Requests);
            Assert.Equal(TimeSpan.Zero, get.Time.GetUtcNow() - new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

            var post = CreateSimple(request =>
            {
                if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
                if (request.Method == HttpMethod.Post) return UnreadableJsonResponse(status, retryAfter: "1");
                throw new Xunit.Sdk.XunitException("Unexpected");
            });
            var postEx = await ExpectSignFailureAsync(post, Request(post));
            Assert.Equal(status == 401 ? SealForgeFailureKind.Authentication : SealForgeFailureKind.Permission, postEx.Kind);
            Assert.Equal(status, postEx.HttpStatusCode);
            Assert.Single(post.Handler.Requests, r => r.Method == HttpMethod.Post);
            Assert.Equal(TimeSpan.Zero, post.Time.GetUtcNow() - new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        }
    }

    [Fact]
    public async Task Permissions429WithUnreadableBody_WaitsRetryAfterWithoutShortening()
    {
        var calls = 0;
        var h = CreateSimple(_ =>
            Interlocked.Increment(ref calls) == 1
                ? UnreadableJsonResponse(429, retryAfter: "30")
                : Permissions());
        var task = h.Client.GetSigningPermissionsAsync(new SealForgeConnection(BaseUri, ApiKey), timeout: TimeSpan.FromMinutes(1));
        await AsyncWait.UntilAsync(() => calls == 1);
        await Task.Delay(20);
        h.Time.Advance(TimeSpan.FromSeconds(29.9));
        await Task.Delay(15);
        Assert.Equal(1, calls);
        h.Time.Advance(TimeSpan.FromSeconds(0.1));
        var result = await task;
        Assert.Single(result.Permissions);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task UnsupportedPost429WithUnreadableBody_ReportsRateLimitAndRetryAfterOnce()
    {
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions(capability: null);
            if (request.Method == HttpMethod.Post) return UnreadableJsonResponse(429, retryAfter: "30");
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var ex = await ExpectSignFailureAsync(h, Request(h));
        Assert.Equal(SealForgeFailureKind.Api, ex.Kind);
        Assert.Equal(429, ex.HttpStatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), ex.RetryAfter);
        var post = Assert.Single(h.Handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.False(post.Headers.ContainsKey("Idempotency-Key"));
        Assert.Equal(TimeSpan.Zero, h.Time.GetUtcNow() - new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task UnsupportedPost201WithUnreadableBody_ReportsAmbiguousSubmissionOnce()
    {
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions(capability: null);
            if (request.Method == HttpMethod.Post) return UnreadableJsonResponse(201);
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var ex = await ExpectSignFailureAsync(h, Request(h));
        Assert.Equal(SealForgeFailureKind.AmbiguousSubmission, ex.Kind);
        Assert.Equal(201, ex.HttpStatusCode);
        Assert.True(ex.SubmissionOutcomeUnknown);
        Assert.Single(h.Handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal(TimeSpan.Zero, h.Time.GetUtcNow() - new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task SupportedPost201WithUnreadableBody_RetriesSameKeyThenAcceptsReplay()
    {
        var postCount = 0;
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
            {
                var n = Interlocked.Increment(ref postCount);
                return n == 1
                    ? UnreadableJsonResponse(201, location: $"/api/v1/jobs/{JobId:D}")
                    : TestHttp.Json(200, Status(JobId, "Queued"), location: $"/api/v1/jobs/{JobId:D}", replay: "true");
            }
            if (request.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal)) return DownloadOk();
            return ReadyStatus(OutputSha);
        });
        var task = h.Client.SignAsync(Request(h));
        await AsyncWait.UntilAsync(() => postCount == 1);
        await Task.Delay(20);
        h.Time.Advance(TimeSpan.FromSeconds(2));
        var result = await task;
        Assert.True(result.Replayed);
        var posts = h.Handler.Requests.Where(r => r.Method == HttpMethod.Post).ToArray();
        Assert.Equal(2, posts.Length);
        Assert.Equal(posts[0].Headers["Idempotency-Key"].Single(), posts[1].Headers["Idempotency-Key"].Single());
        Assert.Equal(InputBytes, MultipartInspector.Parse(posts[1]).Named("artifact").Single().Data);
    }

    [Fact]
    public async Task TimeoutAfterRetriedSubmit_DoesNotClaimNoAutomaticRetryWasPerformed()
    {
        var postCount = 0;
        var h = CreateSimple(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return Permissions();
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref postCount);
                return UnreadableJsonResponse(201, location: $"/api/v1/jobs/{JobId:D}");
            }
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        var task = h.Client.SignAsync(Request(h, timeout: TimeSpan.FromSeconds(3)));
        await AsyncWait.UntilAsync(() => postCount == 1);
        await Task.Delay(20);
        h.Time.Advance(TimeSpan.FromSeconds(2));
        await AsyncWait.UntilAsync(() => postCount >= 2);
        var ex = await Assert.ThrowsAsync<SealForgeException>(() => task);
        Assert.Equal(SealForgeFailureKind.Timeout, ex.Kind);
        Assert.Equal(2, postCount);
        Assert.True(ex.SubmissionOutcomeUnknown);
        Assert.DoesNotContain("no automatic retry was performed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ThrowingResponseStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("response body interrupted");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException("response body interrupted"));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromException<int>(new IOException("response body interrupted"));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task AdvanceUntilCompleteAsync(Harness h, Task task)
    {
        var guard = 0;
        while (!task.IsCompleted)
        {
            if (++guard > 50) throw new TimeoutException("Sign task did not complete while advancing controlled time.");
            await Task.Delay(5);
            h.Time.Advance(TimeSpan.FromSeconds(10));
        }
        await task;
    }

    private sealed class ThrowingReadStream : Stream
    {
        private readonly byte[] _data;
        private int _position;
        public ThrowingReadStream(byte[] data) => _data = data;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= _data.Length / 2) throw new IOException("connection reset mid-stream");
            var n = Math.Min(count, Math.Min(_data.Length / 2 - _position, buffer.Length - offset));
            Array.Copy(_data, _position, buffer, offset, n);
            _position += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try { return ValueTask.FromResult(Read(buffer.ToArray(), 0, buffer.Length)); } catch (Exception ex) { return ValueTask.FromException<int>(ex); }
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
