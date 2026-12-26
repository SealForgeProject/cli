using System.Text;

namespace SealForge.Client;

/// <summary>
/// Canonical server root plus the Bearer API key. ToString never includes the key.
/// </summary>
public sealed class SealForgeConnection
{
    public SealForgeConnection(Uri baseUri, string apiKey)
    {
        BaseUri = ServerEndpoint.Normalize(baseUri);
        ApiKey = ValidateApiKey(apiKey);
    }

    public Uri BaseUri { get; }
    public string ApiKey { get; }

    public override string ToString() => $"SealForgeConnection({BaseUri}, key=***)";

    internal static string ValidateApiKey(string apiKey)
    {
        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("API key must not be empty.", nameof(apiKey));
        foreach (var ch in apiKey)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch == '\u007f')
                throw new ArgumentException("API key must be a single non-empty bearer token without whitespace or line breaks.", nameof(apiKey));
        }
        return apiKey;
    }
}

public static class ServerEndpoint
{
    public static Uri Normalize(Uri baseUri)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        if (!baseUri.IsAbsoluteUri || !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Server URL must be an absolute HTTPS URL.", nameof(baseUri));
        if (!string.IsNullOrEmpty(baseUri.UserInfo))
            throw new ArgumentException("Server URL must not contain user information.", nameof(baseUri));
        if (!string.IsNullOrEmpty(baseUri.Query))
            throw new ArgumentException("Server URL must not contain a query string.", nameof(baseUri));
        if (!string.IsNullOrEmpty(baseUri.Fragment))
            throw new ArgumentException("Server URL must not contain a fragment.", nameof(baseUri));
        if (string.IsNullOrEmpty(baseUri.Host))
            throw new ArgumentException("Server URL must contain a host.", nameof(baseUri));

        var path = baseUri.AbsolutePath;
        if (string.IsNullOrEmpty(path)) path = "/";
        path = path.TrimEnd('/');
        if (path.Length == 0) path = "/";

        var builder = new StringBuilder();
        builder.Append(baseUri.Scheme.ToLowerInvariant());
        builder.Append("://");
        builder.Append(baseUri.Authority);
        builder.Append(path);
        if (!path.EndsWith('/')) builder.Append('/');

        var normalized = new Uri(builder.ToString(), UriKind.Absolute);
        var normalizedPath = normalized.AbsolutePath.TrimEnd('/');
        if (normalizedPath.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Server URL must be the server root, not the /api/v1 endpoint.", nameof(baseUri));
        return normalized;
    }

    public static Uri BuildApiUri(Uri normalizedBase, string relativePath)
    {
        ArgumentNullException.ThrowIfNull(normalizedBase);
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        return new Uri(normalizedBase, "api/v1/" + relativePath);
    }

    public static bool IsVstoBundle(string pathOrName) =>
        !string.IsNullOrEmpty(pathOrName)
        && pathOrName.EndsWith(".vsto.zip", StringComparison.OrdinalIgnoreCase);

    public static bool IsSupportedArtifactExtension(string pathOrName)
    {
        if (IsVstoBundle(pathOrName))
            return true;
        var extension = Path.GetExtension(pathOrName);
        return extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".msi", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".nupkg", StringComparison.OrdinalIgnoreCase);
    }
}
