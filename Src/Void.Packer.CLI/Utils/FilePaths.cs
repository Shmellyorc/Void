namespace Void.Packer.CLI.Utils;

internal static class FilePaths
{
    internal static bool IsWithin(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        return relative is not ("." or "..") && !Path.IsPathRooted(relative) &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static string ExtractionPath(string root, string virtualPath)
    {
        string[] parts = virtualPath.Replace('\\', '/').Split('/');
        if (parts.Any(part => part is "" or "." or ".." ||
            (OperatingSystem.IsWindows() ? !IsFileName(part) : part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)))
            throw new IOException($"Invalid extraction path '{virtualPath}'.");
        string target = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
        if (!IsWithin(root, target))
            throw new IOException($"Extraction path '{virtualPath}' falls outside the output directory.");
        return target;
    }

    internal static bool IsFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(['/', '\\', ':', '<', '>', '|', '*', '?', '"']) >= 0 || name.Any(char.IsControl))
            return false;
        string stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
               !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                                     stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                 stem[3] is >= '1' and <= '9' or '¹' or '²' or '³');
    }

    internal static void EnsureExtractionDirectories(string root, string destination)
    {
        string directory = Path.GetDirectoryName(destination);
        EnsureOrdinaryDirectory(root);
        string relative = Path.GetRelativePath(root, directory);
        if (relative == ".")
            return;

        string current = root;
        foreach (string segment in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            Directory.CreateDirectory(current);
            EnsureOrdinaryDirectory(current);
        }
    }

    private static void EnsureOrdinaryDirectory(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Extraction cannot use the linked directory '{path}'.");
    }
}
