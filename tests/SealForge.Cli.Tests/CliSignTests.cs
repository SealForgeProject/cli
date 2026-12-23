using System.Text;
using System.Text.Json;
using SealForge.Client;

namespace SealForge.Cli.Tests;

public class CliSignTests
{
    private static readonly byte[] Original = Encoding.UTF8.GetBytes("original-artifact-bytes");
    private static readonly byte[] Signed = Encoding.UTF8.GetBytes("signed-verified-artifact-bytes");

    private static HttpResponseMessage SuccessFlow(RecordedRequest request, byte[]? signed = null)
    {
        var output = signed ?? Signed;
        if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == "/api/v1/signing-permissions")
            return CliTestContext.PermissionsResponse();
        if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs")
            return CliTestContext.CreatedResponse();
        if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
            return CliTestContext.ReadyResponse(output);
        if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/download")
            return TestHttp.Binary(200, output);
        throw new Xunit.Sdk.XunitException($"Unexpected {request.Method} {request.Uri}");
    }

    private static void AssertNoTempFiles(CliTestContext ctx, string filePath)
    {
        var directory = Path.GetDirectoryName(filePath)!;
        var temp = CliTestContext.TempArtifactEntries(directory, Path.GetFileName(filePath));
        Assert.Empty(temp);
        Assert.DoesNotContain(Directory.GetFiles(directory), f => Path.GetFileName(f).Contains("sealforge-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(".exe")]
    [InlineData(".dll")]
    [InlineData(".msi")]
    [InlineData(".nupkg")]
    public async Task Sign_InPlace_ReplacesFileForEachSupportedExtension(string extension)
    {
        using var ctx = new CliTestContext((request, _) => SuccessFlow(request));
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile($"Artifact{extension}", Original);
        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });
        Assert.Equal(0, exit);
        Assert.Equal(Signed, File.ReadAllBytes(path));
        AssertNoTempFiles(ctx, path);
        Assert.Equal(4, ctx.Handler.Requests.Count);
        Assert.DoesNotContain(ctx.Handler.Requests, r => r.Uri.AbsolutePath == "/health");
        var post = ctx.Handler.Requests.Single(r => r.Method == HttpMethod.Post);
        var multipart = MultipartInspector.Parse(post);
        Assert.Equal($"Artifact{extension}", multipart.Named("artifact").Single().FileName);
        Assert.Equal(Original, multipart.Named("artifact").Single().Data);
        Assert.Equal(CliTestContext.AssignmentId.ToString("D"), multipart.FieldValues("assignmentId").Single());
        Assert.DoesNotContain(multipart.Parts, p => p.Name == "artifactType");
        Assert.Contains($"Job {CliTestContext.JobId:D}", ctx.Console.OutWriter.ToString());
        Assert.Contains(path, ctx.Console.OutWriter.ToString());
        Assert.DoesNotContain(CliTestContext.ApiKey, ctx.Console.OutWriter.ToString());
        Assert.DoesNotContain(CliTestContext.ApiKey, ctx.Console.ErrorWriter.ToString());
    }

    [Fact]
    public async Task Sign_TurkishAndSpacePath_ReplacesOnlyTheInputPathAndIgnoresServerFileName()
    {
        using var ctx = new CliTestContext((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post)
            {
                var multipart = MultipartInspector.Parse(request);
                Assert.Equal("My Setup ığüş.exe", multipart.Named("artifact").Single().FileName);
                var body = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["jobId"] = CliTestContext.JobId.ToString("D"),
                    ["status"] = "Queued",
                    ["fileName"] = "server-chosen.exe"
                });
                return TestHttp.Json(201, body, location: $"/api/v1/jobs/{CliTestContext.JobId:D}");
            }
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
            {
                var body = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["jobId"] = CliTestContext.JobId.ToString("D"),
                    ["status"] = "ReadyForDownload",
                    ["fileName"] = "server-chosen.exe",
                    ["outputSha256"] = TestHttp.ShaHex(Signed)
                });
                return TestHttp.Json(200, body);
            }
            return TestHttp.Binary(200, Signed);
        });
        ctx.ConfigureEnvironment();
        var dir = Path.Combine(ctx.TempRoot, "Klasör Test");
        var path = ctx.CreateFile(Path.Combine("Klasör Test", "My Setup ığüş.exe"), Original);
        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });
        Assert.True(exit == 0, ctx.Console.ErrorWriter.ToString());
        Assert.Equal(Signed, File.ReadAllBytes(path));
        Assert.False(File.Exists(Path.Combine(ctx.TempRoot, "server-chosen.exe")));
        Assert.False(File.Exists(Path.Combine(dir, "server-chosen.exe")));
        AssertNoTempFiles(ctx, path);
    }

    [Fact]
    public async Task Sign_CorrelationId255AndTimeoutAndInnerSelectors_AreSentAndVerified()
    {
        var correlation = new string('c', 255);
        var entries = Enumerable.Range(0, 256).Select(i => $"lib/net10.0/File{i}.dll").ToArray();

        using (var ctx = new CliTestContext((request, _) => SuccessFlow(request)))
        {
            ctx.ConfigureEnvironment();
            var path = ctx.CreateFile("Package.nupkg", Original);
            var args = new List<string> { "sign", path, "--in-place", "--timeout", "00:15:00", "--correlation-id", correlation };
            args.AddRange(new[] { "--inner-extensions", ".DLL, dll,.EXE" });
            Assert.Equal(0, await ctx.App.RunAsync(args.ToArray()));
            var multipart = MultipartInspector.Parse(ctx.Handler.Requests.Single(r => r.Method == HttpMethod.Post));
            Assert.Equal(new[] { ".dll", ".exe" }, multipart.FieldValues("innerExtensions"));
            Assert.Empty(multipart.Named("innerEntries"));
            Assert.Equal(correlation, multipart.FieldValues("clientCorrelationId").Single());
            Assert.Equal(Signed, File.ReadAllBytes(path));
        }

        using (var ctx = new CliTestContext((request, _) => SuccessFlow(request)))
        {
            ctx.ConfigureEnvironment();
            var path = ctx.CreateFile("Package.nupkg", Original);
            var args = new List<string> { "sign", path, "--in-place" };
            foreach (var entry in entries)
            {
                args.Add("--inner-entry");
                args.Add(entry);
            }
            Assert.Equal(0, await ctx.App.RunAsync(args.ToArray()));
            var multipart = MultipartInspector.Parse(ctx.Handler.Requests.Single(r => r.Method == HttpMethod.Post));
            Assert.Equal(entries, multipart.FieldValues("innerEntries"));
            Assert.Empty(multipart.Named("innerExtensions"));
            Assert.Equal(Signed, File.ReadAllBytes(path));
        }
    }

    [Fact]
    public async Task Sign_OldServerWithoutOutputDigest_FailsWithJobIdAndNeverReplacesOrReopens()
    {
        using var ctx = new CliTestContext((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions")
                return TestHttp.Json(200, CliTestContext.PermissionsJson()); // no capability header
            if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
                return TestHttp.Json(200, TestHttp.StatusJson(CliTestContext.JobId, "ReadyForDownload")); // no outputSha256
            throw new Xunit.Sdk.XunitException("Download must not be called");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", Original);

        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });
        Assert.Equal(6, exit);
        Assert.Equal(Original, File.ReadAllBytes(path));
        AssertNoTempFiles(ctx, path);
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        Assert.DoesNotContain(ctx.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal));
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.DoesNotContain(ctx.Handler.Requests.Single(r => r.Method == HttpMethod.Post).Headers, h => string.Equals(h.Key, "Idempotency-Key", StringComparison.OrdinalIgnoreCase));
        var err = ctx.Console.ErrorWriter.ToString();
        Assert.Contains(CliTestContext.JobId.ToString("D"), err);
        Assert.Contains("outputSha256", err);
        Assert.Contains("original file was not changed", err);
        Assert.Single(err.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Theory]
    [InlineData(401, 3)]
    [InlineData(403, 3)]
    public async Task Sign_AuthFailures_StopImmediatelyWithoutRetry(int status, int expectedExit)
    {
        using var ctx = new CliTestContext((_, _) => TestHttp.Json(status, "{\"error\":\"denied\"}", retryAfter: "1"));
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", Original);
        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });
        Assert.Equal(expectedExit, exit);
        Assert.Single(ctx.Handler.Requests);
        Assert.Equal(Original, File.ReadAllBytes(path));
        AssertNoTempFiles(ctx, path);
        Assert.DoesNotContain(CliTestContext.ApiKey, ctx.Console.ErrorWriter.ToString());
        Assert.Equal(TimeSpan.Zero, ctx.Time.GetUtcNow() - new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Theory]
    [InlineData("Failed", 5, "VERIFY_FAILED")]
    [InlineData("Rejected", 5, "ADMIN_REJECTED")]
    [InlineData("Cancelled", 5, "CANCELLED")]
    [InlineData("Expired", 5, "OUTPUT_EXPIRED")]
    public async Task Sign_TerminalStatuses_FailExit5WithoutDownloadOrNewJob(string status, int expectedExit, string code)
    {
        using var ctx = new CliTestContext((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
                return TestHttp.Json(200, TestHttp.StatusJson(CliTestContext.JobId, status, code, "short reason"));
            throw new Xunit.Sdk.XunitException("Unexpected request");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", Original);
        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });
        Assert.Equal(expectedExit, exit);
        Assert.Equal(Original, File.ReadAllBytes(path));
        AssertNoTempFiles(ctx, path);
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        var err = ctx.Console.ErrorWriter.ToString();
        Assert.Contains(CliTestContext.JobId.ToString("D"), err);
        Assert.Contains(code, err);
        Assert.Contains("short reason", err);
        Assert.DoesNotContain(ctx.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal));
        Assert.DoesNotContain(ctx.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/cancel", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sign_ApiProtocolErrors_FailExit4AndPreserveOriginal()
    {
        // Submit-side limit error with errorCode.
        using (var limit = new CliTestContext((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            return TestHttp.Json(400, "{\"error\":\"too many inner targets\",\"errorCode\":\"NUPKG_INNER_LIMIT_EXCEEDED\"}");
        }))
        {
            limit.ConfigureEnvironment();
            var path = limit.CreateFile("Package.nupkg", Original);
            var args = new List<string> { "sign", path, "--in-place" };
            for (var i = 0; i < 65; i++) { args.Add("--inner-entry"); args.Add($"lib/File{i}.dll"); }
            var exit = await limit.App.RunAsync(args.ToArray());
            Assert.Equal(4, exit);
            Assert.Equal(Original, File.ReadAllBytes(path));
            Assert.Contains("NUPKG_INNER_LIMIT_EXCEEDED", limit.Console.ErrorWriter.ToString());
            Assert.Single(limit.Handler.Requests, r => r.Method == HttpMethod.Post);
        }

        // Status response with unknown status.
        using (var unknown = new CliTestContext((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
            return TestHttp.Json(200, TestHttp.StatusJson(CliTestContext.JobId, "SomethingNew"));
        }))
        {
            unknown.ConfigureEnvironment();
            var path = unknown.CreateFile("MyApp.exe", Original);
            Assert.Equal(4, await unknown.App.RunAsync(new[] { "sign", path, "--in-place" }));
            Assert.Equal(Original, File.ReadAllBytes(path));
            Assert.Contains(CliTestContext.JobId.ToString("D"), unknown.Console.ErrorWriter.ToString());
        }

        // Malformed status JSON.
        using (var malformed = new CliTestContext((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
            return TestHttp.Json(200, "{broken");
        }))
        {
            malformed.ConfigureEnvironment();
            var path = malformed.CreateFile("MyApp.exe", Original);
            Assert.Equal(4, await malformed.App.RunAsync(new[] { "sign", path, "--in-place" }));
            Assert.Equal(Original, File.ReadAllBytes(path));
        }
    }

    [Fact]
    public async Task Sign_WaitsThroughApprovalPinAndTokenBlockOnSameJob_NoRepeatedWaitLines()
    {
        var statuses = new Queue<string>(new[] { "PendingApproval", "AwaitingPin", "BlockedByTokenState", "ReadyForDownload" });
        var statusGets = 0;
        using var ctx = new CliTestContext((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
            {
                Interlocked.Increment(ref statusGets);
                var status = statuses.Dequeue();
                return TestHttp.Json(200, TestHttp.StatusJson(CliTestContext.JobId, status,
                    outputSha256: status == "ReadyForDownload" ? TestHttp.ShaHex(Signed) : null));
            }
            return TestHttp.Binary(200, Signed);
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", Original);

        var task = ctx.App.RunAsync(new[] { "sign", path, "--in-place" });
        for (var expected = 1; expected <= 4; expected++)
        {
            await AsyncWait.UntilAsync(() => statusGets >= expected);
            if (expected < 4)
            {
                ctx.Time.Advance(TimeSpan.FromSeconds(2));
            }
        }
        Assert.Equal(0, await task);
        Assert.Equal(Signed, File.ReadAllBytes(path));
        Assert.Equal(4, statusGets);
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        var output = ctx.Console.OutWriter.ToString();
        Assert.Equal(1, CountOccurrences(output, "Job " + CliTestContext.JobId.ToString("D") + ": PendingApproval"));
        Assert.Equal(1, CountOccurrences(output, "Job " + CliTestContext.JobId.ToString("D") + ": AwaitingPin"));
        Assert.Equal(1, CountOccurrences(output, "Job " + CliTestContext.JobId.ToString("D") + ": BlockedByTokenState"));
        Assert.Equal(1, CountOccurrences(output, "Job " + CliTestContext.JobId.ToString("D") + ": ReadyForDownload"));
        Assert.Contains("administrator approval", output);
        Assert.Contains("PIN", output);
        Assert.Contains("same job", output);
    }

    [Fact]
    public async Task Sign_TimeoutDuringPoll_CancelsOnceExits7AndKeepsOriginal()
    {
        var statusGets = 0;
        var cancelPosts = 0;
        using var ctx = new CliTestContext((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs") return CliTestContext.CreatedResponse();
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
            {
                Interlocked.Increment(ref statusGets);
                return TestHttp.Json(200, TestHttp.StatusJson(CliTestContext.JobId, "Queued"));
            }
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/cancel")
            {
                Interlocked.Increment(ref cancelPosts);
                return TestHttp.Json(200, TestHttp.StatusJson(CliTestContext.JobId, "Cancelled"));
            }
            throw new Xunit.Sdk.XunitException($"Unexpected {request.Method} {request.Uri}");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", Original);

        var task = ctx.App.RunAsync(new[] { "sign", path, "--in-place", "--timeout", "00:00:03" });
        await AsyncWait.UntilAsync(() => statusGets >= 1);
        ctx.Time.Advance(TimeSpan.FromSeconds(2));
        var exit = await task;
        Assert.Equal(7, exit);
        Assert.Equal(Original, File.ReadAllBytes(path));
        AssertNoTempFiles(ctx, path);
        Assert.Equal(1, cancelPosts);
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        Assert.Equal(2, statusGets);
        var err = ctx.Console.ErrorWriter.ToString();
        Assert.Contains("timed out", err, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(CliTestContext.JobId.ToString("D"), err);
        Assert.Contains("confirmed", err);
        Assert.Contains("original file was not changed", err);
        Assert.Single(err.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task Sign_UserCancellation_CancelsOnceExits130AndKeepsOriginal()
    {
        var statusGets = 0;
        var cancelPosts = 0;
        using var ctx = new CliTestContext((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs") return CliTestContext.CreatedResponse();
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
            {
                Interlocked.Increment(ref statusGets);
                return TestHttp.Json(200, TestHttp.StatusJson(CliTestContext.JobId, "Processing"));
            }
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/cancel")
            {
                Interlocked.Increment(ref cancelPosts);
                return TestHttp.Json(200, TestHttp.StatusJson(CliTestContext.JobId, "Cancelled"));
            }
            throw new Xunit.Sdk.XunitException($"Unexpected {request.Method} {request.Uri}");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", Original);
        using var cts = new CancellationTokenSource();

        var task = ctx.App.RunAsync(new[] { "sign", path, "--in-place" }, cts.Token);
        await AsyncWait.UntilAsync(() => statusGets >= 1);
        cts.Cancel();
        var exit = await task;
        Assert.Equal(130, exit);
        Assert.Equal(Original, File.ReadAllBytes(path));
        AssertNoTempFiles(ctx, path);
        Assert.Equal(1, cancelPosts);
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        var err = ctx.Console.ErrorWriter.ToString();
        Assert.Contains("cancelled by the user", err, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(CliTestContext.JobId.ToString("D"), err);
        Assert.Contains("confirmed", err);
    }

    [Fact]
    public async Task Sign_TimeoutCancel409_Exit7ShowsUnconfirmedAndPreservesOriginal()
    {
        var statusGets = 0;
        using var ctx = new CliTestContext((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs") return CliTestContext.CreatedResponse();
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
            {
                Interlocked.Increment(ref statusGets);
                return TestHttp.Json(200, TestHttp.StatusJson(CliTestContext.JobId, "Queued"));
            }
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/cancel")
                return TestHttp.Json(409, "{\"error\":\"processing\"}");
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", Original);
        var task = ctx.App.RunAsync(new[] { "sign", path, "--in-place", "--timeout", "00:00:03" });
        await AsyncWait.UntilAsync(() => statusGets >= 1);
        ctx.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(7, await task);
        Assert.Equal(Original, File.ReadAllBytes(path));
        AssertNoTempFiles(ctx, path);
        var err = ctx.Console.ErrorWriter.ToString();
        Assert.Contains("timed out", err, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not confirmed", err);
        Assert.Contains("HTTP 409", err);
        Assert.Contains(CliTestContext.JobId.ToString("D"), err);
    }

    [Fact]
    public async Task Sign_DownloadIntegrityFailures_PreserveOriginalAndDoNotOpenNewJob()
    {
        var cases = new (string Name, Func<HttpResponseMessage> Download, int Exit)[]
        {
            ("digest-mismatch", () => TestHttp.Binary(200, Signed[..^1].Concat(new byte[] { 0 }).ToArray()), 6),
            ("truncated-content-length", () => TestHttp.Binary(200, Signed, contentLength: Signed.Length + 10), 6),
            ("wrong-content-type", () => TestHttp.Binary(200, Encoding.UTF8.GetBytes("{\"error\":\"json\"}"), "application/json"), 6),
            ("html-200", () => TestHttp.Binary(200, Encoding.UTF8.GetBytes("<html>error</html>"), "text/html"), 6),
            ("empty-body", () => TestHttp.Binary(200, Array.Empty<byte>()), 6),
            ("download-403", () => TestHttp.Json(403, "{\"error\":\"download denied\"}"), 3),
            ("download-404", () => TestHttp.Json(404, "{\"error\":\"not found\"}"), 4)
        };

        foreach (var scenario in cases)
        {
            using var ctx = new CliTestContext((request, _) =>
            {
                if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
                if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
                if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
                    return CliTestContext.ReadyResponse(Signed);
                if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/download")
                    return scenario.Download();
                throw new Xunit.Sdk.XunitException("Unexpected");
            });
            ctx.ConfigureEnvironment();
            var path = ctx.CreateFile("MyApp.exe", Original);

            var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });
            Assert.True(exit == scenario.Exit, $"{scenario.Name}: expected {scenario.Exit}, got {exit}");
            Assert.Equal(Original, File.ReadAllBytes(path));
            AssertNoTempFiles(ctx, path);
            Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
            Assert.Single(ctx.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal));
            Assert.Contains(CliTestContext.JobId.ToString("D"), ctx.Console.ErrorWriter.ToString());
        }
    }

    [Fact]
    public async Task Sign_SourceChangedDuringDownload_PreservesExternalChangeAndCleansTemp()
    {
        var external = Encoding.UTF8.GetBytes("externally-replaced-while-downloading");
        string? targetPath = null;
        using var ctx = new CliTestContext((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
                return CliTestContext.ReadyResponse(Signed);
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/download")
            {
                File.WriteAllBytes(targetPath!, external);
                return TestHttp.Binary(200, Signed);
            }
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", Original);
        targetPath = path;
        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });
        Assert.Equal(6, exit);
        Assert.Equal(external, File.ReadAllBytes(path));
        AssertNoTempFiles(ctx, path);
        var err = ctx.Console.ErrorWriter.ToString();
        Assert.Contains("input file changed", err, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not changed", err, StringComparison.OrdinalIgnoreCase);
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
    }

    [Fact]
    public async Task Sign_LockedTarget_FailsAsLocalFileErrorWithoutHttpOrReplacement()
    {
        using var ctx = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP when target is locked"));
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", Original);
        var lockStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });
        Assert.Equal(6, exit);
        Assert.Empty(ctx.Handler.Requests);
        Assert.Contains("original file was not changed", ctx.Console.ErrorWriter.ToString());
        lockStream.Dispose();
        Assert.Equal(Original, File.ReadAllBytes(path));
        AssertNoTempFiles(ctx, path);
    }

    [Fact]
    public async Task Sign_UnwritableTargetDirectory_TempFailureExit6PreservesOriginal()
    {
        if (OperatingSystem.IsWindows()) return; // POSIX permission bits only
        using var ctx = new CliTestContext((request, _) => SuccessFlow(request));
        ctx.ConfigureEnvironment();
        var dir = Path.Combine(ctx.TempRoot, "readonly");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "MyApp.exe");
        File.WriteAllBytes(path, Original);
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });
            Assert.Equal(6, exit);
            Assert.Equal(Original, File.ReadAllBytes(path));
            Assert.Contains("original file was not changed", ctx.Console.ErrorWriter.ToString());
        }
        finally
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task Sign_ParallelCallsOnSameTarget_OneFailsWithConflictAndFileRemainsValid()
    {
        using var ctx = new CliTestContext((request, _) => SuccessFlow(request));
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", Original);
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var blockingHandler = new ScriptedHandler(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions")
            {
                entered.Set();
                gate.Wait(TimeSpan.FromSeconds(10));
                return CliTestContext.PermissionsResponse();
            }
            return SuccessFlow(request);
        });
        var blockingHttp = new HttpClient(blockingHandler) { Timeout = Timeout.InfiniteTimeSpan };
        var console1 = new FakeConsole();
        var console2 = new FakeConsole();
        var app1 = new CliApplication(new CliServices
        {
            Console = console1, Environment = ctx.Env, ProfileStore = new CountingProfileStore(new JsonProfileStore(ctx.ProfilePath)),
            CredentialStore = ctx.Credentials, HttpClient = blockingHttp, TimeProvider = ctx.Time, ClientOptions = new SealForgeClientOptions()
        });
        var app2Http = new HttpClient(new ScriptedHandler(_ => throw new Xunit.Sdk.XunitException("Second call must not reach HTTP")));
        var app2 = new CliApplication(new CliServices
        {
            Console = console2, Environment = ctx.Env, ProfileStore = new CountingProfileStore(new JsonProfileStore(ctx.ProfilePath)),
            CredentialStore = ctx.Credentials, HttpClient = app2Http, TimeProvider = ctx.Time, ClientOptions = new SealForgeClientOptions()
        });

        try
        {
            var task1 = Task.Run(() => app1.RunAsync(new[] { "sign", path, "--in-place" }));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var exit2 = await app2.RunAsync(new[] { "sign", path, "--in-place" });
            Assert.Equal(6, exit2);
            Assert.Contains("Another signing operation", console2.ErrorWriter.ToString());
            gate.Set();
            Assert.Equal(0, await task1);
            Assert.Equal(Signed, File.ReadAllBytes(path));
            AssertNoTempFiles(ctx, path);
            Assert.Single(blockingHandler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        }
        finally
        {
            gate.Set();
            blockingHttp.Dispose();
            app2Http.Dispose();
        }
    }

    [Fact]
    public async Task Sign_FullFourStageServerScenario_429ThenIdempotentReplayThenDigestVerifiedNupkg()
    {
        var permissionsCalls = 0;
        var submitCalls = 0;
        var statusGets = 0;
        using var ctx = new CliTestContext((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions")
            {
                return Interlocked.Increment(ref permissionsCalls) == 1
                    ? TestHttp.Json(429, "{\"error\":\"quota\",\"errorCode\":\"API_RATE_LIMITED\"}", retryAfter: "5")
                    : CliTestContext.PermissionsResponse();
            }
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs")
            {
                if (Interlocked.Increment(ref submitCalls) == 1)
                    throw new HttpRequestException("response lost after job creation");
                return TestHttp.Json(200, TestHttp.StatusJson(CliTestContext.JobId, "Queued"),
                    location: $"/api/v1/jobs/{CliTestContext.JobId:D}", replay: "true");
            }
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
            {
                Interlocked.Increment(ref statusGets);
                return CliTestContext.ReadyResponse(Signed);
            }
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/download")
                return TestHttp.Binary(200, Signed);
            throw new Xunit.Sdk.XunitException($"Unexpected {request.Method} {request.Uri}");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("Package.nupkg", Original);
        var args = new List<string> { "sign", path, "--in-place" };
        for (var i = 0; i < 96; i++)
        {
            args.Add("--inner-entry");
            args.Add($"lib/net10.0/File{i}.dll");
        }

        var task = ctx.App.RunAsync(args.ToArray());
        await AsyncWait.UntilAsync(() => permissionsCalls == 1);
        await Task.Delay(20);
        ctx.Time.Advance(TimeSpan.FromSeconds(5));
        await AsyncWait.UntilAsync(() => submitCalls == 1);
        await Task.Delay(20);
        ctx.Time.Advance(TimeSpan.FromSeconds(2));
        var exit = await task;

        Assert.Equal(0, exit);
        Assert.Equal(Signed, File.ReadAllBytes(path));
        AssertNoTempFiles(ctx, path);
        Assert.Equal(2, permissionsCalls);
        Assert.Equal(2, submitCalls);
        Assert.Equal(1, statusGets);
        var posts = ctx.Handler.Requests.Where(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs").ToArray();
        Assert.Equal(2, posts.Length);
        Assert.Equal(posts[0].Headers["Idempotency-Key"].Single(), posts[1].Headers["Idempotency-Key"].Single());
        Assert.Equal(96, MultipartInspector.Parse(posts[0]).Named("innerEntries").Count());
        Assert.Equal(Original, MultipartInspector.Parse(posts[1]).Named("artifact").Single().Data);
        Assert.Contains("idempotent replay", ctx.Console.OutWriter.ToString());
        Assert.Single(ctx.Handler.Requests, r => r.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/download");
    }

    [Fact]
    public async Task Sign_InitialPendingApproval_ShowsApprovalHintAndPollsSameJob()
    {
        var statusCalls = 0;
        using var ctx = new CliTestContext((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post)
                return TestHttp.Json(201, TestHttp.StatusJson(CliTestContext.JobId, "PendingApproval"),
                    location: $"/api/v1/jobs/{CliTestContext.JobId:D}");
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
            {
                Interlocked.Increment(ref statusCalls);
                return CliTestContext.ReadyResponse(Signed);
            }
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/download")
                return TestHttp.Binary(200, Signed);
            throw new Xunit.Sdk.XunitException($"Unexpected {request.Method} {request.Uri}");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", Original);
        Assert.Equal(0, await ctx.App.RunAsync(new[] { "sign", path, "--in-place" }));
        Assert.Equal(1, statusCalls);
        Assert.Equal(Signed, File.ReadAllBytes(path));
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        Assert.Contains("PendingApproval - waiting for administrator approval", ctx.Console.OutWriter.ToString());
    }

    [Fact]
    public async Task Sign_OutputFailureAfterReplacement_DoesNotClaimFileWasUnchanged()
    {
        using var ctx = new CliTestContext((request, _) => SuccessFlow(request));
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", Original);
        ctx.Console.OutOverride = new ThrowOnSuccessWriter();

        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });
        Assert.Equal(6, exit);
        Assert.Equal(Signed, File.ReadAllBytes(path));
        var err = ctx.Console.ErrorWriter.ToString();
        Assert.DoesNotContain("was not changed", err, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("replaced the original file", err, StringComparison.OrdinalIgnoreCase);
        AssertNoTempFiles(ctx, path);
    }

    private sealed class ThrowOnSuccessWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) { }
        public override void Write(string? value) { }
        public override void WriteLine(string? value)
        {
            if (value is not null && value.StartsWith("Signed \"", StringComparison.Ordinal))
                throw new IOException("console output unavailable");
        }
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }
}
