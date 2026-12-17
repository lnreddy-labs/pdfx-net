namespace PdfX.Cli;

/// <summary>
/// Confines all CLI/MCP filesystem reads and writes strictly inside an allowed --root directory.
/// Prevents path traversal (..), rooted escapes, and cross-drive access.
/// </summary>
public sealed class SandboxPathGuard
{
    public string RootDirectory { get; }

    public SandboxPathGuard(string? rootDirectory)
    {
        string resolved = Path.GetFullPath(string.IsNullOrWhiteSpace(rootDirectory) ? Directory.GetCurrentDirectory() : rootDirectory);
        RootDirectory = resolved.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    }

    public string ResolveSafePath(string requestedPath)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
            throw new UnauthorizedAccessException("Path cannot be empty.");

        string candidate = Path.IsPathRooted(requestedPath)
            ? Path.GetFullPath(requestedPath)
            : Path.GetFullPath(Path.Combine(RootDirectory, requestedPath));

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool isInside = candidate.StartsWith(RootDirectory, comparison)
                        || string.Equals(candidate + Path.DirectorySeparatorChar, RootDirectory, comparison);

        if (!isInside)
            throw new UnauthorizedAccessException($"Access denied: '{requestedPath}' resolves outside sandbox root '{RootDirectory}'.");

        return candidate;
    }
}
