using System.Text;
using SealForge.Client;

namespace SealForge.Client.Tests;

public class CompatibilityScenarioTests
{
    private static readonly Uri BaseUri = new("https://sealforge.test/");
    private static readonly Guid AssignmentId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid JobId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private const string ApiKey = "scenario-test-key";
    private static readonly byte[] Input = Encoding.UTF8.GetBytes("package-bytes");
    private static readonly byte[] Output = Encoding.UTF8.GetBytes("signed-package-bytes");
    private static readonly string OutputSha = TestHttp.ShaHex(Output);

    private sealed class Scenario
    {
        public required ManualTimeProvider Time { get; init; }
        public required ScriptedHandler Handler { get; init; }
        public required SealForgeClient Client { get; init; }
        public MemoryStream? Sink { get; set; }
    }

    private static Scenario Create(Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        var time = new ManualTimeProvider();
        var handler = new ScriptedHandler(responder);
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        return new Scenario { Time = time, Handler = handler, Client = new SealForgeClient(http, time) };
    }

    private static SignRequest Request(Scenario scenario, NupkgSelection? selection = null) => new()
    {
        Connection = new SealForgeConnection(BaseUri, ApiKey),
        AssignmentId = AssignmentId,
        FileName = "Package.nupkg",
        OpenArtifactStream = _ => ValueTask.FromResult<Stream>(new MemoryStream(Input, writable: false)),
        OpenDownloadStream = _ =>
        {
            scenario.Sink = new MemoryStream();
            return ValueTask.FromResult<Stream>(scenario.Sink);
        },
        InnerSelection = selection ?? NupkgSelection.PackageOnly
    };

    private static HttpResponseMessage Ready(string? outputSha) =>
        TestHttp.Json(200, TestHttp.StatusJson(JobId, "ReadyForDownload", outputSha256: outputSha));

    [Fact]
    public async Task FullServer_AllFourApiStages_Nupkg96_429Retry_IdempotentReplay_DigestVerified()
    {
        var permissionsCalls = 0;
        var submitCalls = 0;
        var scenario = Create(async (request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions")
            {
                if (Interlocked.Increment(ref permissionsCalls) == 1)
                    return TestHttp.Json(429, "{\"error\":\"quota\",\"errorCode\":\"API_RATE_LIMITED\"}", retryAfter: "5");
                return TestHttp.Json(200, TestHttp.PermissionArray((AssignmentId, "release", true, "EV", "TT")),
                    idempotencyCapability: "v1");
            }
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs")
            {
                var n = Interlocked.Increment(ref submitCalls);
                if (n == 1) throw new HttpRequestException("response lost after create");
                return TestHttp.Json(200, TestHttp.StatusJson(JobId, "PendingApproval"),
                    location: $"/api/v1/jobs/{JobId:D}", replay: "true");
            }
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}")
                return Ready(OutputSha);
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}/download")
                return TestHttp.Binary(200, Output);
            throw new Xunit.Sdk.XunitException($"Unexpected {request.Method} {request.Uri}");
        });

        var selection = NupkgSelection.FromEntries(Enumerable.Range(0, 96).Select(i => $"lib/net10.0/File{i}.dll"));
        var task = scenario.Client.SignAsync(Request(scenario, selection));
        await AsyncWait.UntilAsync(() => permissionsCalls == 1);
        await Task.Delay(20);
        scenario.Time.Advance(TimeSpan.FromSeconds(5));
        await AsyncWait.UntilAsync(() => submitCalls == 1);
        await Task.Delay(20);
        scenario.Time.Advance(TimeSpan.FromSeconds(2));
        var result = await task;

        Assert.Equal(JobId, result.JobId);
        Assert.True(result.Replayed);
        Assert.True(result.SupportsIdempotency);
        Assert.Equal(OutputSha, result.OutputSha256);
        Assert.Equal(Output, scenario.Sink!.ToArray());
        Assert.Equal(2, permissionsCalls);
        var posts = scenario.Handler.Requests.Where(r => r.Method == HttpMethod.Post).ToArray();
        Assert.Equal(2, posts.Length);
        Assert.Equal(posts[0].Headers["Idempotency-Key"].Single(), posts[1].Headers["Idempotency-Key"].Single());
        Assert.Equal(96, MultipartInspector.Parse(posts[0]).Named("innerEntries").Count());
        Assert.Equal(Input, MultipartInspector.Parse(posts[1]).Named("artifact").Single().Data);
        Assert.Single(scenario.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IntermediateServer_OnlyIdempotencySupport_ReplaysButRefusesOutputWithoutDigest()
    {
        var submitCalls = 0;
        var scenario = Create((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions")
                return Task.FromResult(TestHttp.Json(200, TestHttp.PermissionArray((AssignmentId, "release", false, "Cert", "TT")),
                    idempotencyCapability: "v1"));
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs")
            {
                var n = Interlocked.Increment(ref submitCalls);
                if (n == 1) throw new HttpRequestException("response lost");
                return Task.FromResult(TestHttp.Json(200, TestHttp.StatusJson(JobId, "Queued"),
                    location: $"/api/v1/jobs/{JobId:D}", replay: "true"));
            }
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}")
                return Task.FromResult(Ready(null));
            throw new Xunit.Sdk.XunitException("Download must not happen without digest.");
        });

        var task = scenario.Client.SignAsync(Request(scenario));
        await AsyncWait.UntilAsync(() => submitCalls == 1);
        await Task.Delay(20);
        scenario.Time.Advance(TimeSpan.FromSeconds(2));
        var ex = await Assert.ThrowsAsync<SealForgeException>(() => task);
        Assert.Equal(SealForgeFailureKind.MissingOutputDigest, ex.Kind);
        Assert.Equal(JobId, ex.JobId);
        Assert.Equal(2, submitCalls);
        Assert.Equal(2, scenario.Handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs"));
        var posts = scenario.Handler.Requests.Where(r => r.Method == HttpMethod.Post).ToArray();
        Assert.Equal(posts[0].Headers["Idempotency-Key"].Single(), posts[1].Headers["Idempotency-Key"].Single());
        Assert.DoesNotContain(scenario.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IntermediateServer_OnlyOutputDigest_VerifiesWithoutIdempotencySupport()
    {
        var scenario = Create((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions")
                return Task.FromResult(TestHttp.Json(200, TestHttp.PermissionArray((AssignmentId, "release", false, "Cert", "TT"))));
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs")
                return Task.FromResult(TestHttp.Json(201, TestHttp.StatusJson(JobId, "Queued"), location: $"/api/v1/jobs/{JobId:D}"));
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}")
                return Task.FromResult(Ready(OutputSha));
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}/download")
                return Task.FromResult(TestHttp.Binary(200, Output));
            throw new Xunit.Sdk.XunitException("Unexpected");
        });

        var result = await scenario.Client.SignAsync(Request(scenario));
        Assert.Equal(JobId, result.JobId);
        Assert.False(result.SupportsIdempotency);
        Assert.Equal(OutputSha, result.OutputSha256);
        Assert.Equal(Output, scenario.Sink!.ToArray());
        var post = scenario.Handler.Requests.Single(r => r.Method == HttpMethod.Post);
        Assert.False(post.Headers.ContainsKey("Idempotency-Key"));
    }

    [Fact]
    public async Task OriginalExaminedServer_NoIdempotencyAndNoDigest_WorksUntilOutputVerificationThenFailsSafely()
    {
        var scenario = Create((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions")
                return Task.FromResult(TestHttp.Json(200, TestHttp.PermissionArray((AssignmentId, "release", false, "Cert", "TT"))));
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs")
                return Task.FromResult(TestHttp.Json(201, TestHttp.StatusJson(JobId, "Queued"), location: $"/api/v1/jobs/{JobId:D}"));
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}")
                return Task.FromResult(Ready(null));
            throw new Xunit.Sdk.XunitException("Unexpected");
        });

        var ex = await Assert.ThrowsAsync<SealForgeException>(() => scenario.Client.SignAsync(Request(scenario)));
        Assert.Equal(SealForgeFailureKind.MissingOutputDigest, ex.Kind);
        Assert.Equal(JobId, ex.JobId);
        Assert.Single(scenario.Handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.False(scenario.Handler.Requests.Single(r => r.Method == HttpMethod.Post).Headers.ContainsKey("Idempotency-Key"));
        Assert.DoesNotContain(scenario.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal));
    }
}
