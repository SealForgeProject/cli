using System.Text;
using SealForge.Client;

namespace SealForge.Cli.Tests;

public sealed class FakeConsole : ICliConsole
{
    public StringWriter OutWriter { get; } = new();
    public StringWriter ErrorWriter { get; } = new();
    public Queue<string?> LineInputs { get; } = new();
    public Queue<string?> SecretInputs { get; } = new();
    public TextWriter? OutOverride { get; set; }
    public TextWriter Out => OutOverride ?? OutWriter;
    public TextWriter Error => ErrorWriter;

    public string? ReadLine(string prompt)
    {
        OutWriter.Write(prompt);
        return LineInputs.Count > 0 ? LineInputs.Dequeue() : null;
    }

    public string? ReadSecret(string prompt)
    {
        OutWriter.Write(prompt);
        return SecretInputs.Count > 0 ? SecretInputs.Dequeue() : null;
    }
}

public sealed class FakeEnvironment : ICliEnvironment
{
    public Dictionary<string, string?> Variables { get; } = new(StringComparer.Ordinal);
    public bool IsWindows { get; set; }
    public string? LocalApplicationDataPath { get; set; }
    public string? GetEnvironmentVariable(string name) => Variables.TryGetValue(name, out var value) ? value : null;
}

public sealed class FakeCredentialStore : ICredentialStore
{
    public Dictionary<string, string> Keys { get; } = new(StringComparer.Ordinal);
    public bool IsSupported { get; set; } = true;
    public Func<Uri, string, Exception?>? WriteFailure { get; set; }
    public string? Read(Uri serverBaseUri)
    {
        Keys.TryGetValue(SealForge.Client.ServerEndpoint.Normalize(serverBaseUri).AbsoluteUri, out var value);
        return value;
    }
    public void Write(Uri serverBaseUri, string apiKey)
    {
        var normalized = SealForge.Client.ServerEndpoint.Normalize(serverBaseUri);
        var failure = WriteFailure?.Invoke(normalized, apiKey);
        if (failure is not null) throw failure;
        Keys[normalized.AbsoluteUri] = apiKey;
    }
    public void Delete(Uri serverBaseUri)
    {
        Keys.Remove(SealForge.Client.ServerEndpoint.Normalize(serverBaseUri).AbsoluteUri);
    }
}

public sealed class CountingProfileStore : IProfileStore
{
    private readonly IProfileStore _inner;
    public CountingProfileStore(IProfileStore inner) => _inner = inner;
    public int LoadCalls { get; private set; }
    public int SaveCalls { get; private set; }
    public bool ThrowOnLoad { get; set; }
    public Exception? SaveFailure { get; set; }
    public StoredProfile? Load()
    {
        LoadCalls++;
        if (ThrowOnLoad) throw new InvalidOperationException("Profile must not be read.");
        return _inner.Load();
    }
    public void Save(StoredProfile profile)
    {
        SaveCalls++;
        if (SaveFailure is not null) throw SaveFailure;
        _inner.Save(profile);
    }
}

public static class CliTestData
{
    public static readonly byte[] Original = Encoding.UTF8.GetBytes("original-artifact-bytes");
    public static readonly byte[] Signed = Encoding.UTF8.GetBytes("signed-verified-artifact-bytes");
}

public sealed class CliTestContext : IDisposable
{
    public const string ApiKey = "cli-test-secret-key-DO-NOT-LEAK";
    public static readonly Uri BaseUri = new("https://sealforge.test/");
    public static readonly Guid AssignmentId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid SecondAssignmentId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static readonly Guid JobId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    public string TempRoot { get; }
    public string LocalAppData { get; }
    public string ProfilePath { get; }
    public FakeConsole Console { get; } = new();
    public FakeEnvironment Env { get; } = new();
    public FakeCredentialStore Credentials { get; } = new();
    public ScriptedHandler Handler { get; }
    public ManualTimeProvider Time { get; } = new();
    public HttpClient Http { get; }
    public JsonProfileStore Profile { get; }
    public CountingProfileStore CountingProfile { get; }
    public CliApplication App { get; }

    public CliTestContext(
        Func<RecordedRequest, HttpResponseMessage> responder,
        SealForgeClientOptions? options = null,
        bool isWindows = true,
        string? root = null)
    {
        TempRoot = root ?? Path.Combine(Path.GetTempPath(), "sealforge-cli-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(TempRoot);
        LocalAppData = Path.Combine(TempRoot, "LocalAppData");
        Directory.CreateDirectory(LocalAppData);
        Env.IsWindows = isWindows;
        Env.LocalApplicationDataPath = LocalAppData;
        ProfilePath = Path.Combine(LocalAppData, "SealForge", "config.json");
        Profile = new JsonProfileStore(ProfilePath);
        CountingProfile = new CountingProfileStore(Profile);
        Handler = new ScriptedHandler(responder);
        Http = new HttpClient(Handler) { Timeout = Timeout.InfiniteTimeSpan };
        App = new CliApplication(new CliServices
        {
            Console = Console,
            Environment = Env,
            ProfileStore = CountingProfile,
            CredentialStore = Credentials,
            HttpClient = Http,
            TimeProvider = Time,
            ClientOptions = options ?? new SealForgeClientOptions()
        });
    }

    public string CreateFile(string relativeOrFileName, byte[] bytes)
    {
        var path = Path.IsPathRooted(relativeOrFileName) ? relativeOrFileName : Path.Combine(TempRoot, relativeOrFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public string CreateKeyFile(string content = ApiKey + "\n")
    {
        var path = Path.Combine(TempRoot, "api-key-credential");
        File.WriteAllText(path, content);
        return path;
    }

    public void ConfigureEnvironment(Uri? url = null, Guid? assignment = null, string? keyFile = null)
    {
        Env.Variables["SEALFORGE_URL"] = (url ?? BaseUri).AbsoluteUri.TrimEnd('/');
        Env.Variables["SEALFORGE_ASSIGNMENT_ID"] = (assignment ?? AssignmentId).ToString("D");
        Env.Variables["SEALFORGE_API_KEY_FILE"] = keyFile ?? CreateKeyFile();
    }

    public void ClearEnvironment()
    {
        Env.Variables.Remove("SEALFORGE_URL");
        Env.Variables.Remove("SEALFORGE_ASSIGNMENT_ID");
        Env.Variables.Remove("SEALFORGE_API_KEY_FILE");
    }

    public void SaveProfile(Uri? url = null, Guid? assignment = null, bool withCredential = true, string key = ApiKey)
    {
        var server = (url ?? BaseUri).AbsoluteUri;
        Profile.Save(new StoredProfile(server, assignment ?? AssignmentId));
        if (withCredential) Credentials.Keys[server] = key;
    }

    public static HttpResponseMessage PermissionsResponse(
        string? capability = "v1",
        string? vstoCapability = "v1",
        bool firstSupportsVsto = true)
        => TestHttp.Json(200, TestHttp.PermissionArrayWithVsto(
            (AssignmentId, "release-signing", false, "EV Code Signing Token", "ABCDEF0123456789", firstSupportsVsto),
            (SecondAssignmentId, "approval-signing", true, "Approval Token", "1122334455667788", false)),
            idempotencyCapability: capability,
            vstoCapability: vstoCapability);

    public static HttpResponseMessage CreatedResponse(Guid? jobId = null, string status = "Queued")
    {
        var id = jobId ?? JobId;
        return TestHttp.Json(201, TestHttp.StatusJson(id, status), location: $"/api/v1/jobs/{id:D}");
    }

    public static HttpResponseMessage SuccessFlow(RecordedRequest request)
    {
        if (request.Uri.AbsolutePath == "/api/v1/signing-permissions") return PermissionsResponse();
        if (request.Method == HttpMethod.Post) return CreatedResponse();
        if (request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}") return ReadyResponse(CliTestData.Signed);
        if (request.Uri.AbsolutePath == $"/api/v1/jobs/{JobId:D}/download") return TestHttp.Binary(200, CliTestData.Signed);
        throw new Xunit.Sdk.XunitException($"Unexpected {request.Method} {request.Uri}");
    }

    public static HttpResponseMessage ReadyResponse(byte[] output, Guid? jobId = null)
    {
        var id = jobId ?? JobId;
        return TestHttp.Json(200, TestHttp.StatusJson(id, "ReadyForDownload", outputSha256: TestHttp.ShaHex(output)));
    }

    public void Dispose()
    {
        Http.Dispose();
        try { Directory.Delete(TempRoot, recursive: true); } catch { }
    }
}
