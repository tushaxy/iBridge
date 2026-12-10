using iBridge.Core.Errors;

namespace iBridge.Protocol.Security;

public static class SafePathValidator
{
    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string ResolveSafeChildPath(string rootDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
            throw new IBridgeException(IBridgeErrorCode.PathTraversalRejected, "Empty destination root");

        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Contains('\0'))
            throw new IBridgeException(IBridgeErrorCode.PathTraversalRejected, "Empty or NUL-byte relative path");

        if (Path.IsPathRooted(relativePath) || relativePath.StartsWith("\\\\") || relativePath.StartsWith("//"))
            throw new IBridgeException(IBridgeErrorCode.PathTraversalRejected, relativePath);

        var normalizedRelative = relativePath.Replace('/', Path.DirectorySeparatorChar)
                                             .Replace('\\', Path.DirectorySeparatorChar);

        var segments = normalizedRelative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg == "." || seg == "..")
                throw new IBridgeException(IBridgeErrorCode.PathTraversalRejected, relativePath);
        }

        var fullRoot = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var combined = Path.GetFullPath(Path.Combine(fullRoot, normalizedRelative));

        var prefix = fullRoot + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new IBridgeException(IBridgeErrorCode.PathTraversalRejected, relativePath);
        }

        return combined;
    }

    public static string SanitizeFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "unnamed_file";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new char[fileName.Length];
        for (var i = 0; i < fileName.Length; i++)
        {
            var c = fileName[i];
            cleaned[i] = Array.IndexOf(invalid, c) >= 0 || char.IsControl(c) ? '_' : c;
        }

        var result = new string(cleaned).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(result))
        {
            result = "unnamed_file";
        }

        var stem = Path.GetFileNameWithoutExtension(result);
        var ext = Path.GetExtension(result);
        if (ReservedWindowsNames.Contains(stem))
        {
            result = "_" + stem + ext;
        }

        return result;
    }
}
