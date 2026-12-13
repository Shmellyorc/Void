using Spectre.Console.Rendering;

namespace Void.Packer.CLI;

public static class Program
{
    public static int Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            var token = cancellation.Token;
            return Parser.Default.ParseArguments<BuildCommand, ExtractCommand, VerifyCommand, ListCommand, UpdateCommand>(
                    BuildArguments.Normalize(args))
                .MapResult(
                    (BuildCommand opts) => Execute(opts.NoColor, opts.NoWait, () => Build(opts, token)),
                    (ExtractCommand opts) => Execute(opts.NoColor, opts.NoWait, () => Extract(opts, token)),
                    (VerifyCommand opts) => Execute(opts.NoColor, opts.NoWait, () => Verify(opts, token)),
                    (ListCommand opts) => Execute(opts.NoColor, opts.NoWait, () => List(opts, token)),
                    (UpdateCommand opts) => Execute(opts.NoColor, opts.NoWait, () => Update(opts, token)),
                    errors => errors.All(error => error is HelpRequestedError or HelpVerbRequestedError or VersionRequestedError) ? 0 : 1);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            string code = ex is PackException packError ? $" [{packError.Error}]" : "";
            Console.Error.WriteLine($"Error{code}: {Terminal.Plain(ex.Message)}");
            if (args.Contains("--verbose") || args.Contains("-v"))
                Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static int Execute(bool noColor, bool noWait, Action command)
    {
        Terminal.Configure(noColor);
        command();
        Terminal.Wait(noWait);
        return 0;
    }

    private static void Build(BuildCommand opts, CancellationToken token)
    {
        string root = Path.GetFullPath(opts.ContentPath);
        string output = Path.GetFullPath(opts.OutputPath);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Content directory '{root}' was not found.");
        if (!FilePaths.IsFileName(opts.Name))
            throw new ArgumentException("The pack name must be a single valid file name.");
        if (opts.MaxFilesPerPack is < 1 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(opts.MaxFilesPerPack), "The file limit must be between 1 and 65535.");
        if (opts.ChunkSizeKB is < 0 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(opts.ChunkSizeKB), "The chunk size must be between 0 and 65535 KB.");
        if (opts.CompressionLevel is < 1 or > 9)
            throw new ArgumentOutOfRangeException(nameof(opts.CompressionLevel), "The compression level must be between 1 and 9.");

        var files = PackService.ScanFiles(root, output, opts.IncludePatterns, opts.ExcludePatterns, token);
        if (files.Count == 0)
            throw new PackException(PackError.NoFilesToPack, "No assets matched the specified patterns.");

        var options = new PackOptions
        {
            Encrypt = opts.Encrypt && !opts.NoEncrypt && !opts.NoKey,
            Compression = opts.Compression,
            AdaptiveCompression = opts.AdaptiveCompression && !opts.NoAdaptive,
            MaxFilesPerPack = (ushort)opts.MaxFilesPerPack,
            CompressionLevel = opts.CompressionLevel,
            CaseSensitive = opts.CaseSensitive,
            ChunkSizeKB = (ushort)opts.ChunkSizeKB
        };

        var comparer = options.CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var virtualPaths = new HashSet<string>(comparer);
        foreach (var (path, _) in files)
        {
            if (!virtualPaths.Add(Void.Packer.Utils.PathNormalizer.Normalize(path)))
                throw new PackException(PackError.DuplicatePath, $"Duplicate file path: {path}");
        }

        var groups = files.Chunk(options.MaxFilesPerPack).ToArray();
        var destinations = groups.Select((_, index)
            => Path.Combine(output, opts.Name + (groups.Length == 1 ? "" : $".{index + 1}") + ".pack")).ToArray();
        var prompt = new OverwritePrompt();
        var outputs = new List<(int Index, string Path, bool ReplacePack, bool ReplaceKey)>();

        for (int index = 0; index < destinations.Length; index++)
        {
            string path = destinations[index];
            bool replacePack = OutputFiles.Exists(path);
            bool replaceKey = OutputFiles.Exists(Path.ChangeExtension(path, ".key"));
            bool encryptedPack = !options.Encrypt && replacePack && IsEncryptedPack(path);
            bool removesEncryption = !options.Encrypt && (replaceKey || encryptedPack);

            if (replacePack || replaceKey)
            {
                string message = removesEncryption
                    ? (encryptedPack ? "The existing pack is encrypted. Replace it with an unencrypted pack?"
                        : "A key already exists for this output. Write an unencrypted pack?")
                    : "An output file already exists. Overwrite it?";
                if (replaceKey)
                    message += options.Encrypt ? "\nThe existing key will be replaced." : "\nThe existing key will be removed.";
                if (!prompt.Approve(path, message, removesEncryption, token))
                    continue;
            }

            outputs.Add((index, path, replacePack, replaceKey));
        }

        int skipped = destinations.Length - outputs.Count;
        if (outputs.Count == 0)
        {
            AnsiConsole.WriteLine($"Skipped {skipped} pack(s).");
            return;
        }

        Directory.CreateDirectory(output);
        var created = new List<string>();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        int fileCount = outputs.Sum(item => groups[item.Index].Length);
        long originalSize = outputs.Sum(item => groups[item.Index].Sum(file => new System.IO.FileInfo(file.FullPath).Length));

        using (var writes = new OutputFiles(token))
        {
            bool solid = options.Encrypt && options.ChunkSizeKB == 0;
            ProgressRenderer.Run(fileCount * (solid ? 1 : 2), "Building", advance =>
            {
                foreach (var (index, destination, replacePack, replaceKey) in outputs)
                {
                    token.ThrowIfCancellationRequested();
                    var builder = new SolidPackBuilder(options);
                    foreach (var (path, location) in groups[index])
                        builder.AddFile(path, location);

                    WritePack(builder, solid, writes, destination, replacePack, replaceKey, advance, token);
                    created.Add(destination);
                    if (options.Encrypt)
                        created.Add(Path.ChangeExtension(destination, ".key"));
                }
            }, solid ? "files" : "steps");
            writes.Commit();
        }

        long packedSize = outputs.Sum(item => new System.IO.FileInfo(item.Path).Length);
        ResultRenderer.ShowBuildResult(fileCount, outputs.Count, originalSize, packedSize, output, created, stopwatch.Elapsed);

        if (skipped > 0)
            AnsiConsole.WriteLine($"Skipped {skipped} pack(s).");
    }

    private static void Extract(ExtractCommand opts, CancellationToken token)
    {
        using var reader = OpenPack(opts.PackPath, opts.KeyPath);
        string root = Path.GetFullPath(opts.OutputPath);
        var targets = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var files = new List<(string Path, string Target, bool Replace)>();
        var prompt = new OverwritePrompt();
        int skipped = 0;

        foreach (string path in reader.ListFiles())
        {
            token.ThrowIfCancellationRequested();
            string target = FilePaths.ExtractionPath(root, path);

            if (!targets.Add(target))
                throw new IOException($"More than one asset resolves to '{target}'.");

            bool replace = OutputFiles.Exists(target);
            if (replace && !prompt.Approve(target, "A file already exists here. Overwrite it?", false, token))
            {
                skipped++;
                continue;
            }

            files.Add((path, target, replace));
        }

        if (files.Count > 0)
        {
            Directory.CreateDirectory(root);
            using var writes = new OutputFiles(token);

            ProgressRenderer.Run(files.Count, "Extracting", advance =>
            {
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    advance($"Extracting {file.Path}", false);
                    FilePaths.EnsureExtractionDirectories(root, file.Target);
                    byte[] data = reader.ReadFile(file.Path);
                    writes.Write(file.Target, data, file.Replace);
                    advance($"Extracting {file.Path}", true);
                }
            });

            writes.Commit();
        }

        AnsiConsole.MarkupLine($"[green]Extracted {files.Count} assets.[/]");
        if (skipped > 0)
            AnsiConsole.WriteLine($"Skipped {skipped} existing file(s).");
    }

    private static void Verify(VerifyCommand opts, CancellationToken token)
    {
        using var reader = OpenPack(opts.PackPath, opts.KeyPath);
        ProgressRenderer.Run(reader.FileCount, "Verifying",
            advance => reader.VerifyFiles(path => advance($"Verifying {path}", true), token));
        AnsiConsole.MarkupLine($"[green]Pack is valid. Verified {reader.FileCount} assets.[/]");
    }

    private static void List(ListCommand opts, CancellationToken token)
    {
        using var reader = OpenPack(opts.PackPath, opts.KeyPath);
        if (opts.Detailed)
        {
            var table = new Table().AddColumns("Path", "Bytes", "Stored bytes", "Compressed", "CRC32");
            foreach (string path in reader.ListFiles())
            {
                token.ThrowIfCancellationRequested();
                var info = reader.GetFileInfo(path);
                table.AddRow(Terminal.Escape(path), $"{info.UncompressedSize:N0}", $"{info.StoredSize:N0}",
                    info.IsCompressed ? "Yes" : "No", $"{info.CRC32:X8}");
            }
            if (Console.IsOutputRedirected)
            {
                var profile = AnsiConsole.Profile;
                var options = new RenderOptions(profile.Capabilities, new Size(int.MaxValue, profile.Height));
                var measurement = ((IRenderable)table).Measure(options, int.MaxValue);
                profile.Width = Math.Max(profile.Width, measurement.Max);
            }
            AnsiConsole.Write(table);
        }
        else if (Console.IsOutputRedirected || !AnsiConsole.Profile.Capabilities.Interactive
            || !ResultRenderer.TryShowAssetTree(Path.GetFileName(opts.PackPath), reader.ListFiles(), token))
        {
            foreach (string path in reader.ListFiles())
            {
                token.ThrowIfCancellationRequested();
                Console.WriteLine(Terminal.Plain(path));
            }
        }

        Console.WriteLine($"Total: {reader.FileCount} files");
    }

    private static void Update(UpdateCommand opts, CancellationToken token)
    {
        string input = Path.GetFullPath(opts.PackPath);
        string output = Path.GetFullPath(opts.OutputPath ??
            Path.Combine(Path.GetDirectoryName(input), Path.GetFileNameWithoutExtension(input) + ".updated.pack"));
        EnsureNewPack(output);

        var paths = (opts.AddPaths ?? []).Select(Path.GetFullPath).ToArray();
        var removals = (opts.RemovePaths ?? []).ToArray();
        if (paths.Length == 0 && removals.Length == 0)
            throw new ArgumentException("Specify at least one file to add or remove.");

        using var reader = OpenPack(input, opts.KeyPath);
        foreach (string path in removals)
        {
            token.ThrowIfCancellationRequested();
            if (!reader.FileExists(path))
                throw new PackException(PackError.FileNotFound, $"File '{path}' was not found in the archive.");
        }

        string contentRoot = UpdateRoot(opts.ContentPath, paths);
        var additions = FindAdditions(contentRoot, paths, token);
        var options = reader.GetOptions();
        var update = Packer.PrepareUpdate(reader, additions, removals, options, token);
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        using (var writes = new OutputFiles(token))
        {
            bool solid = options.Encrypt && options.ChunkSizeKB == 0;
            ProgressRenderer.Run(update.FileCount * (solid ? 1 : 2), "Updating",
                advance => WritePack(update.Builder, solid, writes, output, false, false, advance, token),
                solid ? "files" : "steps");
            writes.Commit();
        }

        AnsiConsole.MarkupLine($"[green]Added {update.Added.Count}, updated {update.Updated.Count}, removed {update.Removed.Count}.[/]");
        Console.WriteLine(Terminal.Plain(output));

        if (options.Encrypt)
            Console.WriteLine(Terminal.Plain(Path.ChangeExtension(output, ".key")));
    }

    private static string UpdateRoot(string configured, string[] paths)
    {
        if (!string.IsNullOrEmpty(configured))
        {
            string explicitRoot = Path.GetFullPath(configured);
            if (!Directory.Exists(explicitRoot))
                throw new DirectoryNotFoundException($"Content directory '{explicitRoot}' was not found.");
            return explicitRoot;
        }

        string current = Directory.GetCurrentDirectory();
        string conventional = Path.Combine(current, "Content");
        return Directory.Exists(conventional) && paths.All(path =>
            FilePaths.IsWithin(conventional, path) || Path.GetRelativePath(conventional, path) == ".")
            ? conventional
            : current;
    }

    private static List<Packer.UpdateSource> FindAdditions(string root, string[] paths, CancellationToken token)
    {
        var files = new List<Packer.UpdateSource>();
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(path))
            {
                if (!FilePaths.IsWithin(root, path) && Path.GetRelativePath(root, path) != ".")
                    throw new ArgumentException($"'{path}' is outside the content root. Set --content to its asset root.");
                foreach (var (_, asset) in PackService.ScanFiles(path, path, null, null, token))
                {
                    token.ThrowIfCancellationRequested();
                    string relative = Path.GetRelativePath(root, asset).Replace('\\', '/');
                    files.Add(new Packer.UpdateSource(relative, null, asset));
                }
            }
            else
            {
                if (!File.Exists(path))
                    throw new FileNotFoundException($"Asset '{path}' was not found.");
                if (!FilePaths.IsWithin(root, path))
                    throw new ArgumentException($"'{path}' is outside the content root. Set --content to its asset root.");
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                files.Add(new Packer.UpdateSource(relative, null, path));
            }
        }

        if (files.Count == 0 && paths.Length > 0)
            throw new PackException(PackError.NoFilesToPack, "No assets were found in the paths to add.");
        return files;
    }

    private static SolidPackReader OpenPack(string path, string keyPath)
    {
        byte[] key = ReadKey(keyPath);
        try
        {
            return OpenPack(path, key);
        }
        finally
        {
            if (key != null)
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }
    }

    private static SolidPackReader OpenPack(string path, byte[] key)
    {
        if (!Packer.TryLoadPack(path, key, out var reader, out var error, out var detail))
            throw new PackException(error, detail ?? "Could not open the archive.");
        return reader;
    }

    private static byte[] ReadKey(string path)
    {
        if (string.IsNullOrEmpty(path))
            return null;

        using var stream = File.OpenRead(path);
        if (stream.Length != AesGcmEncryptor.KeySize)
            throw new PackException(PackError.InvalidKey, $"Key file '{path}' must contain 32 bytes.");
        byte[] key = new byte[AesGcmEncryptor.KeySize];
        stream.ReadExactly(key);
        return key;
    }

    private static void EnsureNewPack(string path)
    {
        string keyPath = Path.ChangeExtension(path, ".key");
        if (OutputFiles.Exists(path))
            throw new IOException($"'{path}' already exists. Choose a new output path.");
        if (OutputFiles.Exists(keyPath))
            throw new IOException($"'{keyPath}' already exists. Choose a new output path.");
    }

    private static bool IsEncryptedPack(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> bootstrap = stackalloc byte[PackConstants.BootstrapHeaderSize];
        return stream.ReadAtLeast(bootstrap, bootstrap.Length, false) == bootstrap.Length &&
            bootstrap[..PackConstants.MagicSize].SequenceEqual(PackConstants.MagicBytes) &&
            (bootstrap[PackConstants.FlagOffset] & PackConstants.FlagHeaderEncrypted) != 0;
    }

    private static void WritePack(SolidPackBuilder builder, bool solid, OutputFiles writes, string destination,
        bool replacePack, bool replaceKey, Action<string, bool> advance, CancellationToken token)
    {
        byte[] key = null;
        try
        {
            if (solid)
            {
                var pack = builder.Build((path, done) => advance($"Preparing {path}", done), token);
                key = pack.Key;
                writes.Write(destination, pack.Data, replacePack);
            }
            else
            {
                key = builder.BuildToStream(() => writes.Open(destination, replacePack),
                    (path, done) => advance($"Sizing {path}", done),
                    (path, done) => advance($"Packing {path}", done), token);
            }

            string keyPath = Path.ChangeExtension(destination, ".key");
            if (key != null)
                writes.Write(keyPath, key, replaceKey);
            else if (replaceKey)
                writes.Remove(keyPath);
        }
        finally
        {
            if (key != null)
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }
    }
}
