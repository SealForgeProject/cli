using System.Text;

namespace SealForge.Client;

/// <summary>
/// Validated NUPKG inner-signing selection. PackageOnly is the default.
/// </summary>
public sealed class NupkgSelection
{
    public const int MaxInnerEntries = 256;
    public const int MaxInnerEntryLength = 512;

    private NupkgSelection(IReadOnlyList<string> innerExtensions, IReadOnlyList<string> innerEntries)
    {
        InnerExtensions = innerExtensions;
        InnerEntries = innerEntries;
    }

    public static NupkgSelection PackageOnly { get; } = new(Array.Empty<string>(), Array.Empty<string>());

    public IReadOnlyList<string> InnerExtensions { get; }
    public IReadOnlyList<string> InnerEntries { get; }

    public bool IsPackageOnly => InnerExtensions.Count == 0 && InnerEntries.Count == 0;
    public bool HasExtensions => InnerExtensions.Count != 0;
    public bool HasEntries => InnerEntries.Count != 0;

    public static NupkgSelection FromExtensions(IEnumerable<string> rawExtensions)
    {
        ArgumentNullException.ThrowIfNull(rawExtensions);
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var raw in rawExtensions)
        {
            foreach (var token in SplitCommaList(raw))
            {
                var normalized = NormalizeExtension(token);
                if (normalized is null)
                    throw new ArgumentException("Inner extensions may only be .exe and .dll.", nameof(rawExtensions));
                set.Add(normalized);
            }
        }
        if (set.Count == 0)
            throw new ArgumentException("At least one inner extension is required.", nameof(rawExtensions));
        return new NupkgSelection(set.ToArray(), Array.Empty<string>());
    }

    public static NupkgSelection FromEntries(IEnumerable<string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!TryValidateEntry(entry, out var error))
                throw new ArgumentException(error, nameof(entries));
            if (!seen.Add(entry))
                throw new ArgumentException($"Duplicate inner entry: '{entry}'.", nameof(entries));
            list.Add(entry);
        }
        if (list.Count == 0)
            throw new ArgumentException("At least one inner entry is required.", nameof(entries));
        if (list.Count > MaxInnerEntries)
            throw new ArgumentException($"At most {MaxInnerEntries} inner entries may be selected.", nameof(entries));
        return new NupkgSelection(Array.Empty<string>(), list.AsReadOnly());
    }

    public static bool TryValidateEntry(string? entry, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrEmpty(entry))
        {
            error = "Inner entry path must not be empty.";
            return false;
        }
        if (entry.Length > MaxInnerEntryLength)
        {
            error = $"Inner entry path must not exceed {MaxInnerEntryLength} characters.";
            return false;
        }
        if (entry[0] == '/')
        {
            error = "Inner entry path must be relative.";
            return false;
        }
        if (entry.Contains('\\'))
        {
            error = "Inner entry path must use forward slashes.";
            return false;
        }
        foreach (var ch in entry)
        {
            if (char.IsControl(ch))
            {
                error = "Inner entry path must not contain control characters.";
                return false;
            }
            if (ch is '*' or '?' or '[' or ']')
            {
                error = "Inner entry path must not contain glob characters.";
                return false;
            }
            if (ch == ':')
            {
                error = "Inner entry path must not contain a drive prefix or colon.";
                return false;
            }
        }
        var segments = entry.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0)
            {
                error = "Inner entry path must not contain empty segments.";
                return false;
            }
            if (segment is "." or "..")
            {
                error = "Inner entry path must not contain '.' or '..' segments.";
                return false;
            }
        }
        return true;
    }

    public static IReadOnlyList<(string FieldName, string Value)> ToFields(NupkgSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.HasExtensions)
            return selection.InnerExtensions.Select(static value => ("innerExtensions", value)).ToArray();
        if (selection.HasEntries)
            return selection.InnerEntries.Select(static value => ("innerEntries", value)).ToArray();
        return Array.Empty<(string, string)>();
    }

    private static IEnumerable<string> SplitCommaList(string raw)
    {
        if (raw is null) throw new ArgumentException("Inner extension value must not be null.");
        foreach (var part in raw.Split(','))
            yield return part;
    }

    private static string? NormalizeExtension(string raw)
    {
        var value = raw.Trim().ToLowerInvariant();
        if (value.Length == 0) return null;
        if (!value.StartsWith('.')) value = "." + value;
        return value is ".exe" or ".dll" ? value : null;
    }
}
