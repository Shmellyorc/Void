namespace Void.Packer.CLI.Commands;

[Verb("update", HelpText = "Update an existing pack")]
public class UpdateCommand
{
    [Option("pack", Required = true, HelpText = "Pack file to update")]
    public string PackPath { get; set; }

    [Option('a', "add", HelpText = "Files/folders to add (can specify multiple)")]
    public IEnumerable<string> AddPaths { get; set; }

    [Option('r', "remove", HelpText = "Files to remove (can specify multiple)")]
    public IEnumerable<string> RemovePaths { get; set; }

    [Option("key", HelpText = "Key file. Defaults to the matching .key file next to the pack.")]
    public string KeyPath { get; set; }

    [Option('c', "content", HelpText = "Content root for the virtual paths of added files.")]
    public string ContentPath { get; set; }

    [Option('o', "output", HelpText = "New output path for the updated pack (default: <name>.updated.pack).")]
    public string OutputPath { get; set; }

    [Option('v', "verbose", Default = false, HelpText = "Verbose output")]
    public bool Verbose { get; set; }

    [Option("no-wait", Default = false, HelpText = "Don't wait for key press after completion")]
    public bool NoWait { get; set; }

    [Option("no-color", Default = false, HelpText = "Disable colored output")]
    public bool NoColor { get; set; }
}
