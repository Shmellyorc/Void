using Spectre.Console.Rendering;

namespace Void.Packer.CLI.UI;

internal sealed class OverwritePrompt
{
    private enum Choice
    {
        No,
        Yes,
        All,
        Cancel
    }

    private bool _overwriteAll;
    private bool _overwriteAllWithoutEncryption;

    internal bool Approve(string path, string message, bool removesEncryption, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (removesEncryption ? _overwriteAllWithoutEncryption : _overwriteAll)
            return true;

        if (Console.IsInputRedirected || Console.IsOutputRedirected || !AnsiConsole.Profile.Capabilities.Interactive ||
            !AnsiConsole.Profile.Capabilities.Ansi)
            throw new IOException($"'{path}' conflicts with an existing output. {message} Run in an interactive terminal to confirm, or choose a new output path.");

        Choice choice = Choice.No;
        AnsiConsole.Live(CreateDialog(path, message, removesEncryption, choice)).AutoClear(true).Start(context =>
        {
            context.Refresh();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var key = AnsiConsole.Console.Input.ReadKeyAsync(true, token).GetAwaiter().GetResult();
                switch (key?.Key)
                {
                    case ConsoleKey.Y: choice = Choice.Yes; return;
                    case ConsoleKey.N: choice = Choice.No; return;
                    case ConsoleKey.A: choice = Choice.All; return;
                    case ConsoleKey.C:
                    case ConsoleKey.Escape:
                    case null: choice = Choice.Cancel; return;
                    case ConsoleKey.Enter: return;
                    case ConsoleKey.UpArrow: choice = (Choice)(((int)choice + 3) % 4); break;
                    case ConsoleKey.DownArrow: choice = (Choice)(((int)choice + 1) % 4); break;
                    default: continue;
                }
                context.UpdateTarget(CreateDialog(path, message, removesEncryption, choice));
                context.Refresh();
            }
        });

        if (choice == Choice.Cancel)
            throw new OperationCanceledException();
        if (choice == Choice.All)
        {
            if (removesEncryption)
                _overwriteAllWithoutEncryption = true;
            else
                _overwriteAll = true;
        }
        return choice is Choice.Yes or Choice.All;
    }

    private static Panel CreateDialog(string path, string message, bool removesEncryption, Choice selected)
    {
        string[] choices = ["[N] No, skip this", "[Y] Yes, overwrite", "[A] Yes to all similar conflicts",
            "[C] Cancel this command"];
        var rows = new List<IRenderable>
        {
            new Text(Terminal.Plain(path), new Style(Color.Aqua)),
            new Text(" "),
            new Text(message),
            new Text(" ")
        };
        for (int index = 0; index < choices.Length; index++)
        {
            bool active = index == (int)selected;
            rows.Add(new Text((active ? "> " : "  ") + choices[index],
                active ? new Style(Color.Yellow, decoration: Decoration.Bold) : null));
        }

        string title = removesEncryption ? " Replace with an unencrypted pack? " : " Overwrite output? ";
        return new Panel(new Rows(rows))
        {
            Header = new PanelHeader($"[bold]{title}[/]"),
            Border = BoxBorder.Ascii,
            BorderStyle = new Style(Color.Blue),
            Padding = new Padding(2, 1, 2, 1),
            Width = Math.Min(72, AnsiConsole.Profile.Width)
        };
    }
}
