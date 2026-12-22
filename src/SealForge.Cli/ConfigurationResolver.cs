using System.Text;
using SealForge.Client;

namespace SealForge.Cli;

public sealed record ResolvedConfiguration(
    SealForgeConnection Connection,
    Guid AssignmentId,
    bool FromEnvironment);

public static class ConfigurationResolver
{
    public const string UrlVariable = "SEALFORGE_URL";
    public const string AssignmentVariable = "SEALFORGE_ASSIGNMENT_ID";
    public const string ApiKeyFileVariable = "SEALFORGE_API_KEY_FILE";

    public static ResolvedConfiguration Resolve(CliServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var environment = services.Environment;
        var urlDefined = environment.GetEnvironmentVariable(UrlVariable) is not null;
        var assignmentDefined = environment.GetEnvironmentVariable(AssignmentVariable) is not null;
        var keyFileDefined = environment.GetEnvironmentVariable(ApiKeyFileVariable) is not null;

        if (urlDefined || assignmentDefined || keyFileDefined)
            return ResolveEnvironment(environment);

        if (!environment.IsWindows || !services.CredentialStore.IsSupported)
        {
            throw new CliConfigurationException(
                "No environment configuration was found. Set all three SEALFORGE_URL, SEALFORGE_ASSIGNMENT_ID, and SEALFORGE_API_KEY_FILE variables (the Windows user profile from 'sealforge configure' is not available here).");
        }

        StoredProfile? profile;
        try
        {
            profile = services.ProfileStore.Load();
        }
        catch (ProfileFormatException)
        {
            throw new CliConfigurationException(
                "The stored SealForge profile is invalid. Run 'sealforge configure' or set SEALFORGE_URL, SEALFORGE_ASSIGNMENT_ID, and SEALFORGE_API_KEY_FILE.");
        }

        if (profile is null)
        {
            throw new CliConfigurationException(
                "No SealForge configuration was found. Run 'sealforge configure' or set SEALFORGE_URL, SEALFORGE_ASSIGNMENT_ID, and SEALFORGE_API_KEY_FILE.");
        }

        if (!Uri.TryCreate(profile.ServerUrl, UriKind.Absolute, out var parsedUrl))
            throw new CliConfigurationException("The stored SealForge profile has an invalid server URL. Run 'sealforge configure'.");

        Uri baseUri;
        try
        {
            baseUri = ServerEndpoint.Normalize(parsedUrl);
        }
        catch (ArgumentException)
        {
            throw new CliConfigurationException("The stored SealForge profile has an invalid server URL. Run 'sealforge configure'.");
        }
        if (profile.AssignmentId == Guid.Empty)
            throw new CliConfigurationException("The stored SealForge profile has an invalid assignmentId. Run 'sealforge configure'.");

        string? key;
        try
        {
            key = services.CredentialStore.Read(baseUri);
        }
        catch (CliConfigurationException)
        {
            throw new CliConfigurationException(
                "The stored API key could not be read from Windows Credential Manager. Run 'sealforge configure' or use the SEALFORGE_* environment variables.");
        }
        if (string.IsNullOrEmpty(key))
        {
            throw new CliConfigurationException(
                "The API key for the configured server is not available in Windows Credential Manager. Run 'sealforge configure'.");
        }

        SealForgeConnection connection;
        try
        {
            connection = new SealForgeConnection(baseUri, key);
        }
        catch (ArgumentException)
        {
            throw new CliConfigurationException(
                "The stored API key is invalid. Run 'sealforge configure'.");
        }
        return new ResolvedConfiguration(connection, profile.AssignmentId, FromEnvironment: false);
    }

    private static ResolvedConfiguration ResolveEnvironment(ICliEnvironment environment)
    {
        var rawUrl = environment.GetEnvironmentVariable(UrlVariable);
        var rawAssignment = environment.GetEnvironmentVariable(AssignmentVariable);
        var keyFile = environment.GetEnvironmentVariable(ApiKeyFileVariable);

        var presenceErrors = new List<string>();
        if (rawUrl is null) presenceErrors.Add($"{UrlVariable} is not defined.");
        else if (string.IsNullOrWhiteSpace(rawUrl)) presenceErrors.Add($"{UrlVariable} is empty.");
        if (rawAssignment is null) presenceErrors.Add($"{AssignmentVariable} is not defined.");
        else if (string.IsNullOrWhiteSpace(rawAssignment)) presenceErrors.Add($"{AssignmentVariable} is empty.");
        if (keyFile is null) presenceErrors.Add($"{ApiKeyFileVariable} is not defined.");
        else if (string.IsNullOrWhiteSpace(keyFile)) presenceErrors.Add($"{ApiKeyFileVariable} is empty.");
        if (presenceErrors.Count > 0)
            throw new CliConfigurationException(string.Join(" ", presenceErrors));

        if (!Uri.TryCreate(rawUrl!, UriKind.Absolute, out var parsedUrl))
            throw new CliConfigurationException($"{UrlVariable} must be an absolute HTTPS server URL.");

        Uri baseUri;
        try
        {
            baseUri = ServerEndpoint.Normalize(parsedUrl);
        }
        catch (ArgumentException)
        {
            throw new CliConfigurationException($"{UrlVariable} must be an absolute HTTPS server URL without credentials, query, or fragment.");
        }

        if (!Guid.TryParse(rawAssignment, out var assignmentId) || assignmentId == Guid.Empty)
            throw new CliConfigurationException($"{AssignmentVariable} must be a non-zero UUID.");

        string key = ReadApiKeyFile(keyFile!);
        SealForgeConnection connection;
        try
        {
            connection = new SealForgeConnection(baseUri, key);
        }
        catch (ArgumentException)
        {
            throw new CliConfigurationException($"{ApiKeyFileVariable} contains an invalid API key.");
        }
        return new ResolvedConfiguration(connection, assignmentId, FromEnvironment: true);
    }

    private static string ReadApiKeyFile(string path)
    {
        string text;
        try
        {
            if (!File.Exists(path))
                throw new CliConfigurationException($"{ApiKeyFileVariable} does not point to a readable file.");
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (CliConfigurationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new CliConfigurationException($"{ApiKeyFileVariable} does not point to a readable file.");
        }

        if (text.EndsWith("\r\n", StringComparison.Ordinal))
            text = text[..^2];
        else if (text.EndsWith('\n') || text.EndsWith('\r'))
            text = text[..^1];

        if (string.IsNullOrWhiteSpace(text))
            throw new CliConfigurationException($"{ApiKeyFileVariable} contains an empty API key.");
        if (text.Contains('\r') || text.Contains('\n'))
            throw new CliConfigurationException($"{ApiKeyFileVariable} must contain a single-line API key.");
        return text;
    }
}
