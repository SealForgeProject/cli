using SealForge.Client;

namespace SealForge.Cli;

public sealed class CliServices
{
    public required ICliConsole Console { get; init; }
    public required ICliEnvironment Environment { get; init; }
    public required IProfileStore ProfileStore { get; init; }
    public required ICredentialStore CredentialStore { get; init; }
    public required HttpClient HttpClient { get; init; }
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public SealForgeClientOptions ClientOptions { get; init; } = new();

    public static CliServices CreateDefault()
    {
        var environment = new SystemCliEnvironment();
        var localAppData = environment.LocalApplicationDataPath;
        var profilePath = string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(Path.GetTempPath(), "SealForge", "config.json")
            : Path.Combine(localAppData, "SealForge", "config.json");
        return new CliServices
        {
            Console = new SystemCliConsole(),
            Environment = environment,
            ProfileStore = new JsonProfileStore(profilePath),
            CredentialStore = environment.IsWindows
                ? new WindowsCredentialStore()
                : new UnsupportedCredentialStore(),
            HttpClient = SealForgeClient.CreateHttpClient(),
            TimeProvider = TimeProvider.System,
            ClientOptions = new SealForgeClientOptions()
        };
    }
}
