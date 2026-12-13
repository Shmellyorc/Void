namespace Void.Packer.CLI.Services;

internal static class PackService
{
    internal static List<(string VirtualPath, string FullPath)> ScanFiles(string root, string output,
        IEnumerable<string> includes, IEnumerable<string> excludes, CancellationToken token)
    {
        var include = CompilePatterns(includes);
        var exclude = CompilePatterns(excludes);
        var nestedOutput = FilePaths.IsWithin(root, output);
        var result = new List<(string VirtualPath, string FullPath)>();

        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };

        foreach (string path in Directory.EnumerateFiles(root, "*", enumeration))
        {
            token.ThrowIfCancellationRequested();
            if (nestedOutput && FilePaths.IsWithin(output, path))
                continue;
            string extension = Path.GetExtension(path);
            if (extension.Equals(".key", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".pack", StringComparison.OrdinalIgnoreCase))
                continue;

            string virtualPath = Path.GetRelativePath(root, path).Replace('\\', '/');
            if ((include.Length == 0 || include.Any(pattern => pattern.IsMatch(virtualPath))) &&
                !exclude.Any(pattern => pattern.IsMatch(virtualPath)))
                result.Add((virtualPath, path));
        }

        result.Sort((left, right) => StringComparer.Ordinal.Compare(left.VirtualPath, right.VirtualPath));

        return result;
    }

    private static Glob[] CompilePatterns(IEnumerable<string> patterns)
        => (patterns ?? []).Select(pattern => Glob.Parse(pattern)).ToArray();
}
