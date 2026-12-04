namespace MultiServerView.Core;

/// <summary>
/// Cross-platform canonical path resolution that resolves symlinks component-by-component from the root downward,
/// including symlinked parent directories and dangling leaf symlinks.
/// </summary>
public static class PathSafety
{
    private const int MaxSymlinkHops = 40;

    /// <summary>
    /// Resolves all symbolic links along every component of <paramref name="path"/> (including ancestor directories
    /// and dangling symlinks) and returns the canonical full path without a trailing separator (except root).
    /// Throws <see cref="IOException"/> if symlink indirection exceeds <see cref="MaxSymlinkHops"/>.
    /// </summary>
    public static string Canonicalize(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        var remaining = SplitSegments(full[root.Length..]);
        var current = root;
        var hops = 0;

        while (remaining.Count > 0)
        {
            var seg = remaining.Dequeue();
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..")
            {
                current = Path.GetDirectoryName(TrimTrailing(current, root)) ?? root;
                continue;
            }

            var candidate = Path.Combine(current, seg);
            var linkTarget = TryReadLinkTarget(candidate);
            if (linkTarget != null)
            {
                if (++hops > MaxSymlinkHops)
                    throw new IOException("Too many symbolic link levels.");

                var resolvedTarget = Path.IsPathRooted(linkTarget)
                    ? Path.GetFullPath(linkTarget)
                    : Path.GetFullPath(Path.Combine(current, linkTarget));

                var targetRoot = Path.GetPathRoot(resolvedTarget) ?? root;
                var nextSegments = SplitSegments(resolvedTarget[targetRoot.Length..]);
                while (remaining.Count > 0) nextSegments.Enqueue(remaining.Dequeue());
                remaining = nextSegments;
                root = targetRoot;
                current = targetRoot;
            }
            else
            {
                current = candidate;
            }
        }

        return TrimTrailing(Path.GetFullPath(current), root);
    }

    private static Queue<string> SplitSegments(string relative)
    {
        var q = new Queue<string>();
        foreach (var part in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            q.Enqueue(part);
        return q;
    }

    private static string TrimTrailing(string path, string root)
    {
        if (path.Length <= root.Length) return path;
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string? TryReadLinkTarget(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.LinkTarget != null) return fi.LinkTarget;
            var di = new DirectoryInfo(path);
            if (di.LinkTarget != null) return di.LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Non-existent or inaccessible intermediate component: treat as literal path segment.
        }
        return null;
    }
}
