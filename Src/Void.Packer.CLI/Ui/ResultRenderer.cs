namespace Void.Packer.CLI.UI;

internal static class ResultRenderer
{
    internal static bool TryShowAssetTree(string packName, IEnumerable<string> paths, CancellationToken token)
    {
        int levelsThatFit = (AnsiConsole.Profile.Width - 2) / 4;
        var tree = new Tree(new Text(Terminal.Plain(packName), new Style(decoration: Decoration.Bold)));
        var folders = new Dictionary<string, TreeNode>(StringComparer.Ordinal);
        var folderStyle = new Style(Color.Blue);
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (path.Count(character => character == '/') >= levelsThatFit)
                return false;

            IHasTreeNodes parent = tree;
            int start = 0;
            int separator;
            while ((separator = path.IndexOf('/', start)) >= 0)
            {
                string folderPath = path[..separator];
                if (!folders.TryGetValue(folderPath, out var folder))
                {
                    string label = Terminal.Plain(path[start..(separator + 1)]);
                    folder = parent.AddNode(new Text(label, folderStyle));
                    folders.Add(folderPath, folder);
                }
                parent = folder;
                start = separator + 1;
            }

            parent.AddNode(new Text(Terminal.Plain(path[start..])));
        }

        AnsiConsole.Write(tree);
        AnsiConsole.WriteLine();
        return true;
    }

    internal static void ShowBuildResult(int fileCount, int packCount, long originalSize, long packedSize,
        string outputPath, IReadOnlyList<string> outputFiles, TimeSpan elapsed)
    {
        var grid = new Grid();
        grid.AddColumn();
        grid.AddColumn();
        grid.AddRow(new Text("✅ Pack complete!", new Style(Color.Green, decoration: Decoration.Bold)));
        grid.AddRow("  📁 Files", $"{fileCount}");
        grid.AddRow("  📦 Packs", $"{packCount}");
        grid.AddRow("  💾 Original", FormatSize(originalSize));
        grid.AddRow("  💾 Packed", FormatSize(packedSize));
        if (originalSize > 0)
        {
            double change = 100.0 * (packedSize - originalSize) / originalSize;
            string difference = change > 0 ? $"{change:F1}% larger" : $"{-change:F1}% saved";
            grid.AddRow("  🔥 Compression", difference);
        }
        grid.AddRow("  ⏱ Time", FormatTime(elapsed));
        grid.AddRow("");
        grid.AddRow("  [bold]Output files:[/]", "");
        foreach (string path in outputFiles)
        {
            string icon = Path.GetExtension(path) == ".key" ? "🔑" : "📦";
            grid.AddRow($"    {icon} {Terminal.Escape(Path.GetFileName(path))}",
                FormatSize(new System.IO.FileInfo(path).Length));
        }
        grid.AddRow("");
        grid.AddRow("  📂 Output", Terminal.Escape(outputPath));
        AnsiConsole.Write(grid);
    }

    private static string FormatSize(long bytes)
    {
        string[] sizes = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < sizes.Length - 1)
        {
            unit++;
            size /= 1024;
        }
        return $"{size:0.##} {sizes[unit]}";
    }

    internal static string FormatTime(TimeSpan time)
    {
        if (time.TotalHours >= 1)
            return $"{time:hh\\:mm\\:ss}";
        if (time.TotalMinutes >= 1)
            return $"{time:mm\\:ss}";
        return $"{time:ss\\s}";
    }
}
