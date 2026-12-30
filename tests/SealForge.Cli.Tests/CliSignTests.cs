using System.Text;
using System.Text.Json;
using SealForge.Client;

namespace SealForge.Cli.Tests;

public class CliSignTests
{
    private static void AssertNoTempFiles(string filePath)
    {
        var directory = Path.GetDirectoryName(filePath)!;
        Assert.DoesNotContain(Directory.GetFiles(directory), f => Path.GetFileName(f).Contains("sealforge-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(".exe")]
    [InlineData(".dll")]
    [InlineData(".msi")]
    [InlineData(".nupkg")]
    [InlineData(".vsto.zip")]
    public async Task Sign_InPlace_ReplacesFileForEachSupportedExtension(string extension)
    {
        using var ctx = new CliTestContext(CliTestContext.SuccessFlow);
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile($"Artifact{extension}", CliTestData.Original);

        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });

        Assert.Equal(0, exit);
        Assert.Equal(CliTestData.Signed, File.ReadAllBytes(path));
        AssertNoTempFiles(path);
        Assert.Contains(CliTestContext.JobId.ToString("D"), ctx.Console.OutWriter.ToString());
        Assert.DoesNotContain(CliTestContext.ApiKey, ctx.Console.OutWriter.ToString());
        Assert.DoesNotContain(CliTestContext.ApiKey, ctx.Console.ErrorWriter.ToString());
    }

    [Fact]
    public async Task Sign_TurkishAndSpacePath_ReplacesOnlyTheInputPathAndIgnoresServerFileName()
    {
        using var ctx = new CliTestContext(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("My Setup ığüş.exe", MultipartInspector.Parse(request).Named("artifact").Single().FileName);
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
                    ["outputSha256"] = TestHttp.ShaHex(CliTestData.Signed)
                });
                return TestHttp.Json(200, body);
            }
            return TestHttp.Binary(200, CliTestData.Signed);
        });
        ctx.ConfigureEnvironment();
        var dir = Path.Combine(ctx.TempRoot, "Klasör Test");
        var path = ctx.CreateFile(Path.Combine("Klasör Test", "My Setup ığüş.exe"), CliTestData.Original);

        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });

        Assert.Equal(0, exit);
        Assert.Equal(CliTestData.Signed, File.ReadAllBytes(path));
        Assert.False(File.Exists(Path.Combine(ctx.TempRoot, "server-chosen.exe")));
        Assert.False(File.Exists(Path.Combine(dir, "server-chosen.exe")));
        AssertNoTempFiles(path);
    }

    [Fact]
    public async Task Sign_CorrelationIdTimeoutAndInnerSelectors_AreSentAndVerified()
    {
        var correlation = new string('c', 255);
        var entries = Enumerable.Range(0, 256).Select(i => $"lib/net10.0/File{i}.dll").ToArray();

        using (var ctx = new CliTestContext(CliTestContext.SuccessFlow))
        {
            ctx.ConfigureEnvironment();
            var path = ctx.CreateFile("Package.nupkg", CliTestData.Original);
            var args = new List<string> { "sign", path, "--in-place", "--timeout", "00:15:00", "--correlation-id", correlation }
                .Concat(new[] { "--inner-extensions", ".DLL, dll,.EXE" });
            Assert.Equal(0, await ctx.App.RunAsync(args.ToArray()));
            var multipart = MultipartInspector.Parse(ctx.Handler.Requests.Single(r => r.Method == HttpMethod.Post));
            Assert.Equal(new[] { ".dll", ".exe" }, multipart.FieldValues("innerExtensions"));
            Assert.Empty(multipart.Named("innerEntries"));
            Assert.Equal(correlation, multipart.FieldValues("clientCorrelationId").Single());
            Assert.Equal(CliTestData.Signed, File.ReadAllBytes(path));
        }

        using (var ctx = new CliTestContext(CliTestContext.SuccessFlow))
        {
            ctx.ConfigureEnvironment();
            var path = ctx.CreateFile("Package.nupkg", CliTestData.Original);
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
            Assert.Equal(CliTestData.Signed, File.ReadAllBytes(path));
        }
    }

    [Fact]
    public async Task Sign_VstoBundle_ServerRejectsNonRsaPermission_Exits4WithoutReplacement()
    {
        using var ctx = new CliTestContext(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions")
                return CliTestContext.PermissionsResponse();
            if (request.Uri.AbsolutePath == "/api/v1/jobs" && request.Method == HttpMethod.Post)
                return TestHttp.Json(400, "{\"error\":\"VSTO/ClickOnce signing requires an RSA certificate; the selected permission's certificate is not RSA.\"}");
            throw new Xunit.Sdk.XunitException("Unexpected request after VSTO rejection");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("AddIn.vsto.zip", CliTestData.Original);

        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });

        Assert.Equal(4, exit);
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(path));
        AssertNoTempFiles(path);
        Assert.Equal(2, ctx.Handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, ctx.Handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Post, ctx.Handler.Requests[1].Method);
        var err = ctx.Console.ErrorWriter.ToString();
        Assert.Contains("RSA", err);
        Assert.DoesNotContain(CliTestContext.ApiKey, err);
    }

    [Fact]
    public async Task Sign_ServerWithoutOutputDigest_RejectsWithoutReplacementOrNewJob()
    {
        using var ctx = new CliTestContext(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions")
                return CliTestContext.PermissionsResponse(capability: null);
            if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
                return TestHttp.Json(200, TestHttp.StatusJson(CliTestContext.JobId, "ReadyForDownload"));
            throw new Xunit.Sdk.XunitException("Download must not be called");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);

        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });

        Assert.Equal(6, exit);
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(path));
        AssertNoTempFiles(path);
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        Assert.DoesNotContain(ctx.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal));
        Assert.False(ctx.Handler.Requests.Single(r => r.Method == HttpMethod.Post).Headers.ContainsKey("Idempotency-Key"));
        var err = ctx.Console.ErrorWriter.ToString();
        Assert.Contains(CliTestContext.JobId.ToString("D"), err);
        Assert.Contains("outputSha256", err);
    }

    [Theory]
    [InlineData(401, 3)]
    [InlineData(403, 3)]
    public async Task Sign_AuthFailures_StopImmediatelyWithoutRetry(int status, int expectedExit)
    {
        using var ctx = new CliTestContext(_ => TestHttp.Json(status, "{\"error\":\"denied\"}", retryAfter: "1"));
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);
        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });

        Assert.Equal(expectedExit, exit);
        Assert.Single(ctx.Handler.Requests);
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(path));
        AssertNoTempFiles(path);
        Assert.DoesNotContain(CliTestContext.ApiKey, ctx.Console.ErrorWriter.ToString());
        Assert.Equal(TimeSpan.Zero, ctx.Time.GetUtcNow() - new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task Sign_AuthFailure_ErrorOutputIncludesSanitizedCorrelationId()
    {
        using var ctx = new CliTestContext(_ => TestHttp.Json(403, "{\"error\":\"denied\"}"));
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);

        var exit = await ctx.App.RunAsync(
            new[] { "sign", path, "--in-place", "--correlation-id", "build\n42" });

        Assert.Equal(3, exit);
        var err = ctx.Console.ErrorWriter.ToString();
        Assert.Contains("(correlation: build 42)", err);
        Assert.DoesNotContain("build\n42", err);
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(path));
        Assert.Single(ctx.Handler.Requests);
    }

    [Theory]
    [InlineData("Failed", 5, "VERIFY_FAILED")]
    [InlineData("Rejected", 5, "ADMIN_REJECTED")]
    [InlineData("Cancelled", 5, "CANCELLED")]
    [InlineData("Expired", 5, "OUTPUT_EXPIRED")]
    public async Task Sign_TerminalStatuses_FailExit5WithoutDownloadOrNewJob(string status, int expectedExit, string code)
    {
        using var ctx = new CliTestContext(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
                return TestHttp.Json(200, TestHttp.StatusJson(CliTestContext.JobId, status, code, "DETAIL_42"));
            throw new Xunit.Sdk.XunitException("Unexpected request");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);

        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });

        Assert.Equal(expectedExit, exit);
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(path));
        AssertNoTempFiles(path);
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        Assert.DoesNotContain(ctx.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal));
        Assert.DoesNotContain(ctx.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/cancel", StringComparison.Ordinal));
        var err = ctx.Console.ErrorWriter.ToString();
        Assert.Contains(CliTestContext.JobId.ToString("D"), err);
        Assert.Contains(code, err);
        Assert.Contains("DETAIL_42", err);
    }

    [Fact]
    public async Task Sign_ApiErrorsAndMalformedStatus_FailExit4AndPreserveOriginal()
    {
        using (var rejection = new CliTestContext(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            return TestHttp.Json(400, "{\"error\":\"selection rejected\",\"errorCode\":\"INNER_SELECTION_REJECTED\"}");
        }))
        {
            rejection.ConfigureEnvironment();
            var path = rejection.CreateFile("Package.nupkg", CliTestData.Original);
            var exit = await rejection.App.RunAsync(new[] { "sign", path, "--in-place", "--inner-entry", "lib/A.dll" });
            Assert.Equal(4, exit);
            Assert.Equal(CliTestData.Original, File.ReadAllBytes(path));
            Assert.Contains("INNER_SELECTION_REJECTED", rejection.Console.ErrorWriter.ToString());
            Assert.Single(rejection.Handler.Requests, r => r.Method == HttpMethod.Post);
        }

        foreach (var statusPayload in new[]
        {
            TestHttp.StatusJson(CliTestContext.JobId, "SomethingNew"),
            "{broken"
        })
        {
            using var ctx = new CliTestContext(request =>
            {
                if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
                if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
                return TestHttp.Json(200, statusPayload);
            });
            ctx.ConfigureEnvironment();
            var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);
            Assert.Equal(4, await ctx.App.RunAsync(new[] { "sign", path, "--in-place" }));
            Assert.Equal(CliTestData.Original, File.ReadAllBytes(path));
            Assert.Contains(CliTestContext.JobId.ToString("D"), ctx.Console.OutWriter.ToString());
        }
    }

    [Fact]
    public async Task Sign_WaitsThroughApprovalPinAndTokenBlockOnSameJob_NoRepeatedWaitLines()
    {
        var statuses = new Queue<string>(new[] { "PendingApproval", "AwaitingPin", "BlockedByTokenState", "ReadyForDownload" });
        var statusGets = 0;
        using var ctx = new CliTestContext(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
            {
                Interlocked.Increment(ref statusGets);
                var status = statuses.Dequeue();
                return TestHttp.Json(200, TestHttp.StatusJson(CliTestContext.JobId, status,
                    outputSha256: status == "ReadyForDownload" ? TestHttp.ShaHex(CliTestData.Signed) : null));
            }
            return TestHttp.Binary(200, CliTestData.Signed);
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);

        var task = ctx.App.RunAsync(new[] { "sign", path, "--in-place" });
        for (var expected = 1; expected <= 4; expected++)
        {
            await AsyncWait.UntilAsync(() => statusGets >= expected);
            if (expected < 4) ctx.Time.Advance(TimeSpan.FromSeconds(2));
        }
        Assert.Equal(0, await task);

        Assert.Equal(CliTestData.Signed, File.ReadAllBytes(path));
        Assert.Equal(4, statusGets);
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        var output = ctx.Console.OutWriter.ToString();
        Assert.Equal(1, CountOccurrences(output, "PendingApproval"));
        Assert.Equal(1, CountOccurrences(output, "AwaitingPin"));
        Assert.Equal(1, CountOccurrences(output, "BlockedByTokenState"));
        Assert.Equal(1, CountOccurrences(output, "ReadyForDownload"));
    }

    [Fact]
    public async Task Sign_TimeoutDuringPoll_CancelsOnceExits7AndKeepsOriginal()
    {
        var statusGets = 0;
        var cancelPosts = 0;
        using var ctx = new CliTestContext(request =>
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
        var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);

        var task = ctx.App.RunAsync(new[] { "sign", path, "--in-place", "--timeout", "00:00:03" });
        await AsyncWait.UntilAsync(() => statusGets >= 1);
        ctx.Time.Advance(TimeSpan.FromSeconds(2));
        var exit = await task;

        Assert.Equal(7, exit);
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(path));
        AssertNoTempFiles(path);
        Assert.Equal(1, cancelPosts);
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        Assert.Equal(2, statusGets);
        Assert.Contains(CliTestContext.JobId.ToString("D"), ctx.Console.ErrorWriter.ToString());
    }

    [Fact]
    public async Task Sign_UserCancellation_CancelsOnceExits130AndKeepsOriginal()
    {
        var statusGets = 0;
        var cancelPosts = 0;
        using var ctx = new CliTestContext(request =>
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
        var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);
        using var cts = new CancellationTokenSource();

        var task = ctx.App.RunAsync(new[] { "sign", path, "--in-place" }, cts.Token);
        await AsyncWait.UntilAsync(() => statusGets >= 1);
        cts.Cancel();
        var exit = await task;

        Assert.Equal(130, exit);
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(path));
        AssertNoTempFiles(path);
        Assert.Equal(1, cancelPosts);
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
        Assert.Contains(CliTestContext.JobId.ToString("D"), ctx.Console.ErrorWriter.ToString());
    }

    [Fact]
    public async Task Sign_TimeoutCancelConflict_Exits7CancelsOnceAndKeepsOriginal()
    {
        var statusGets = 0;
        var cancelPosts = 0;
        using var ctx = new CliTestContext(request =>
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
                return TestHttp.Json(409, "{\"error\":\"processing\"}");
            }
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);

        var task = ctx.App.RunAsync(new[] { "sign", path, "--in-place", "--timeout", "00:00:03" });
        await AsyncWait.UntilAsync(() => statusGets >= 1);
        ctx.Time.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(7, await task);
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(path));
        AssertNoTempFiles(path);
        Assert.Equal(1, cancelPosts);
        Assert.Contains(CliTestContext.JobId.ToString("D"), ctx.Console.ErrorWriter.ToString());
    }

    [Fact]
    public async Task Sign_DownloadFailures_PreserveOriginalAndDoNotOpenNewJob()
    {
        var cases = new (Func<HttpResponseMessage> Download, int Exit)[]
        {
            (() => TestHttp.Binary(200, CliTestData.Signed[..^1].Concat(new byte[] { 0 }).ToArray()), 6),
            (() => TestHttp.Binary(206, CliTestData.Signed, "application/octet-stream"), 6),
            (() => TestHttp.Binary(200, CliTestData.Signed, contentLength: CliTestData.Signed.Length + 10), 6),
            (() => TestHttp.Binary(200, Encoding.UTF8.GetBytes("{\"error\":\"json\"}"), "application/json"), 6),
            (() => TestHttp.Binary(200, Array.Empty<byte>()), 6),
            (() => TestHttp.Json(403, "{\"error\":\"download denied\"}"), 3),
            (() => TestHttp.Json(404, "{\"error\":\"not found\"}"), 4)
        };

        foreach (var scenario in cases)
        {
            using var ctx = new CliTestContext(request =>
            {
                if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
                if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
                if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
                    return CliTestContext.ReadyResponse(CliTestData.Signed);
                if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/download")
                    return scenario.Download();
                throw new Xunit.Sdk.XunitException("Unexpected");
            });
            ctx.ConfigureEnvironment();
            var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);

            var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });

            Assert.Equal(scenario.Exit, exit);
            Assert.Equal(CliTestData.Original, File.ReadAllBytes(path));
            AssertNoTempFiles(path);
            Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
            Assert.Single(ctx.Handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal));
            Assert.Contains(CliTestContext.JobId.ToString("D"), ctx.Console.ErrorWriter.ToString());
        }
    }

    [PosixOnlyFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task Sign_SourceChangedDuringDownload_PreservesExternalChangeAndCleansTemp()
    {
        var external = Encoding.UTF8.GetBytes("externally-replaced-while-downloading");
        string? targetPath = null;
        using var ctx = new CliTestContext(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
                return CliTestContext.ReadyResponse(CliTestData.Signed);
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/download")
            {
                File.WriteAllBytes(targetPath!, external);
                return TestHttp.Binary(200, CliTestData.Signed);
            }
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);
        targetPath = path;

        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });

        Assert.Equal(6, exit);
        Assert.Equal(external, File.ReadAllBytes(path));
        AssertNoTempFiles(path);
        Assert.Single(ctx.Handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v1/jobs");
    }

    [Fact]
    public async Task Sign_LockedTarget_FailsWithoutHttpOrReplacement()
    {
        using var ctx = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP when target is locked"));
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);
        var lockStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });

        Assert.Equal(6, exit);
        Assert.Empty(ctx.Handler.Requests);
        lockStream.Dispose();
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(path));
        AssertNoTempFiles(path);
    }

    [PosixOnlyFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task Sign_UnwritableTargetDirectory_TempFailureExit6PreservesOriginal()
    {
        using var ctx = new CliTestContext(CliTestContext.SuccessFlow);
        ctx.ConfigureEnvironment();
        var dir = Path.Combine(ctx.TempRoot, "readonly");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "MyApp.exe");
        File.WriteAllBytes(path, CliTestData.Original);
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });
            Assert.Equal(6, exit);
            Assert.Equal(CliTestData.Original, File.ReadAllBytes(path));
        }
        finally
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task Sign_ParallelCallsOnSameTarget_OneFailsWithConflictAndFileRemainsValid()
    {
        using var ctx = new CliTestContext(CliTestContext.SuccessFlow);
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);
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
            return CliTestContext.SuccessFlow(request);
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
            gate.Set();
            Assert.Equal(0, await task1);
            Assert.Equal(CliTestData.Signed, File.ReadAllBytes(path));
            AssertNoTempFiles(path);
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
    public async Task Sign_FullCapabilitiesServerScenario_RetriesAndReplacesNupkg()
    {
        var permissionsCalls = 0;
        var submitCalls = 0;
        var statusGets = 0;
        using var ctx = new CliTestContext(request =>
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
                return CliTestContext.ReadyResponse(CliTestData.Signed);
            }
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/download")
                return TestHttp.Binary(200, CliTestData.Signed);
            throw new Xunit.Sdk.XunitException($"Unexpected {request.Method} {request.Uri}");
        });
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("Package.nupkg", CliTestData.Original);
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
        Assert.Equal(CliTestData.Signed, File.ReadAllBytes(path));
        AssertNoTempFiles(path);
        Assert.Equal(2, permissionsCalls);
        Assert.Equal(2, submitCalls);
        Assert.Equal(1, statusGets);
        Assert.Equal(1, ctx.Handler.Requests.Count(r => r.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/download"));
    }

    [Fact]
    public async Task Sign_OutputFailureAfterReplacement_DoesNotClaimFileWasUnchanged()
    {
        using var ctx = new CliTestContext(CliTestContext.SuccessFlow);
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("MyApp.exe", CliTestData.Original);
        ctx.Console.OutOverride = new ThrowOnSuccessWriter();

        var exit = await ctx.App.RunAsync(new[] { "sign", path, "--in-place" });

        Assert.Equal(6, exit);
        Assert.Equal(CliTestData.Signed, File.ReadAllBytes(path));
        Assert.DoesNotContain("was not changed", ctx.Console.ErrorWriter.ToString(), StringComparison.OrdinalIgnoreCase);
        AssertNoTempFiles(path);
    }

    [Fact]
    public async Task Sign_Output_WritesVerifiedFileAndLeavesInputUnchanged()
    {
        using var ctx = new CliTestContext(CliTestContext.SuccessFlow);
        ctx.ConfigureEnvironment();
        var input = ctx.CreateFile("MyApp.exe", CliTestData.Original);
        var output = Path.Combine(ctx.TempRoot, "signed", "MyApp.signed.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);

        var exit = await ctx.App.RunAsync(new[] { "sign", input, "--output", output });

        Assert.Equal(0, exit);
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(input));
        Assert.Equal(CliTestData.Signed, File.ReadAllBytes(output));
        AssertNoTempFiles(output);
        Assert.Contains(output, ctx.Console.OutWriter.ToString());
        Assert.Contains(CliTestContext.JobId.ToString("D"), ctx.Console.OutWriter.ToString());
        Assert.DoesNotContain("correlation:", ctx.Console.OutWriter.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Sign_Output_ReplacesExistingOutputAndPrintsCorrelationIdTwice()
    {
        using var ctx = new CliTestContext(CliTestContext.SuccessFlow);
        ctx.ConfigureEnvironment();
        var input = ctx.CreateFile("MyApp.exe", CliTestData.Original);
        var output = ctx.CreateFile("signed/MyApp.exe", Encoding.UTF8.GetBytes("old-output"));

        var exit = await ctx.App.RunAsync(
            new[] { "sign", input, "--output", output, "--correlation-id", "build-42" });

        Assert.Equal(0, exit);
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(input));
        Assert.Equal(CliTestData.Signed, File.ReadAllBytes(output));
        AssertNoTempFiles(output);
        var text = ctx.Console.OutWriter.ToString();
        Assert.Equal(2, CountOccurrences(text, "correlation: build-42"));
        Assert.Contains("(correlation: build-42): Queued", text);
        Assert.Contains($"Signed \"{Path.GetFullPath(output)}\" (job {CliTestContext.JobId:D}, correlation: build-42).", text);
    }

    [Fact]
    public async Task Sign_Output_VerificationFailurePreservesInputAndExistingOutput()
    {
        using var ctx = new CliTestContext(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return CliTestContext.PermissionsResponse();
            if (request.Method == HttpMethod.Post) return CliTestContext.CreatedResponse();
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
                return CliTestContext.ReadyResponse(CliTestData.Signed);
            if (request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/download")
                return TestHttp.Binary(200, CliTestData.Original);
            throw new Xunit.Sdk.XunitException("Unexpected");
        });
        ctx.ConfigureEnvironment();
        var input = ctx.CreateFile("MyApp.exe", CliTestData.Original);
        var existing = Encoding.UTF8.GetBytes("existing-output");
        var output = ctx.CreateFile("signed/MyApp.exe", existing);

        var exit = await ctx.App.RunAsync(new[] { "sign", input, "--output", output });

        Assert.Equal(6, exit);
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(input));
        Assert.Equal(existing, File.ReadAllBytes(output));
        AssertNoTempFiles(output);
        Assert.Contains(CliTestContext.JobId.ToString("D"), ctx.Console.ErrorWriter.ToString());
    }

    [Fact]
    public async Task Sign_ParallelOutputCallsOnSameTarget_OneFailsBeforeHttpAndLeavesExistingOutput()
    {
        using var ctx = new CliTestContext(CliTestContext.SuccessFlow);
        var input = ctx.CreateFile("MyApp.exe", CliTestData.Original);
        var existing = Encoding.UTF8.GetBytes("existing-output");
        var output = ctx.CreateFile("signed/MyApp.exe", existing);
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
            return CliTestContext.SuccessFlow(request);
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
        ctx.ConfigureEnvironment();

        try
        {
            var task1 = Task.Run(() => app1.RunAsync(new[] { "sign", input, "--output", output }));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var exit2 = await app2.RunAsync(new[] { "sign", input, "--output", output });
            Assert.Equal(6, exit2);
            Assert.Equal(existing, File.ReadAllBytes(output));
            gate.Set();
            Assert.Equal(0, await task1);
            Assert.Equal(CliTestData.Original, File.ReadAllBytes(input));
            Assert.Equal(CliTestData.Signed, File.ReadAllBytes(output));
            AssertNoTempFiles(output);
        }
        finally
        {
            gate.Set();
            blockingHttp.Dispose();
            app2Http.Dispose();
        }
    }

    private sealed class PosixOnlyFactAttribute : FactAttribute
    {
        public PosixOnlyFactAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "POSIX directory permission bits are required.";
        }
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
