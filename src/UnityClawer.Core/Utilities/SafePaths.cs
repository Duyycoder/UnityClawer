using UnityClawer.Core.Exceptions;

namespace UnityClawer.Core.Utilities;

public static class SafePaths
{
    public static string SanitizeSegment(string value)
    {
        string sanitized = string.Concat(value.Select(character =>
            char.IsControl(character) || Path.GetInvalidFileNameChars().Contains(character)
                ? '_'
                : character));

        sanitized = sanitized.Trim().TrimEnd('.');
        if (sanitized.Length == 0)
        {
            sanitized = "unnamed";
        }

        if (sanitized.Length > 120)
        {
            sanitized = $"{sanitized[..100]}-{Hashing.ShortStableId(value)}";
        }

        return sanitized;
    }

    public static string ResolveArchiveEntry(string root, string entryName)
    {
        string normalized = entryName.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains('\0'))
        {
            throw new ExtractionException($"Unsafe absolute archive path: {entryName}");
        }

        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment is "." or ".." || segment.Contains(':')))
        {
            throw new ExtractionException($"Unsafe archive path traversal: {entryName}");
        }

        string relative = Path.Combine(segments.Select(SanitizeSegment).ToArray());
        string fullRoot = Path.GetFullPath(root);
        string target = Path.GetFullPath(Path.Combine(fullRoot, relative));
        string rootPrefix = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        if (!target.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ExtractionException($"Archive entry escaped output root: {entryName}");
        }

        return target;
    }

    public static bool IsSubPathOf(string candidate, string root)
    {
        string fullCandidate = Path.GetFullPath(candidate);
        string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }
}
