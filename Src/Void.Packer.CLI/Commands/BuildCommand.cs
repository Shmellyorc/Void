namespace Void.Packer.CLI.Commands;

[Verb("build", HelpText = "Build packs from content directory")]
public class BuildCommand
{
    [Option('c', "content", Required = true, HelpText = "Content directory to pack")]
    public string ContentPath { get; set; }

    [Option('o', "output", Required = true, HelpText = "Output directory for .pack and .key files")]
    public string OutputPath { get; set; }

    [Option('n', "name", Default = "GameAssets", HelpText = "Base name for output files")]
    public string Name { get; set; }

    [Option('i', "include", Separator = ',', HelpText = "Include patterns. Repeat the option or use a comma-separated list.")]
    public IEnumerable<string> IncludePatterns { get; set; }

    [Option('e', "exclude", Separator = ',', HelpText = "Exclude patterns. Repeat the option or use a comma-separated list.")]
    public IEnumerable<string> ExcludePatterns { get; set; }

    [Option("encrypt", Default = true, HelpText = "Enable encryption")]
    public bool Encrypt { get; set; }

    [Option("no-encrypt", HelpText = "Build an unencrypted pack.")]
    public bool NoEncrypt { get; set; }

    [Option("no-key", HelpText = "Build an unencrypted pack, the same as --no-encrypt.")]
    public bool NoKey { get; set; }

    [Option("compress", Default = CompressionAlgorithm.Deflate, HelpText = "Compression algorithm: None, Deflate, Brotli")]
    public CompressionAlgorithm Compression { get; set; }

    [Option("adaptive", Default = true, HelpText = "Use adaptive compression")]
    public bool AdaptiveCompression { get; set; }

    [Option("no-adaptive", HelpText = "Disable adaptive compression of asset data.")]
    public bool NoAdaptive { get; set; }

    [Option("max-files", Default = 65535, HelpText = "Maximum files per pack")]
    public int MaxFilesPerPack { get; set; }

    [Option("compression-level", Default = 6, HelpText = "Compression level (1-9)")]
    public int CompressionLevel { get; set; }

    [Option("case-sensitive", Default = false, HelpText = "Case sensitive virtual paths")]
    public bool CaseSensitive { get; set; }

    [Option('v', "verbose", Default = false, HelpText = "Verbose output")]
    public bool Verbose { get; set; }

    [Option("no-wait", Default = false, HelpText = "Don't wait for key press after completion")]
    public bool NoWait { get; set; }

    [Option("no-color", Default = false, HelpText = "Disable colored output")]
    public bool NoColor { get; set; }

    [Option("chunk-size", Default = 1024, HelpText = "Chunk size in KB for chunked encryption (0 = solid encryption)")]
    public int ChunkSizeKB { get; set; }
}
