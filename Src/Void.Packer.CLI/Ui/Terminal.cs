namespace Void.Packer.CLI.UI;

internal static class Terminal
{
    internal static void Configure(bool noColor)
    {
        if (noColor)
            AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings { ColorSystem = ColorSystemSupport.NoColors });
    }

    internal static string Escape(string value)
        => Markup.Escape(Plain(value));

    internal static string Plain(string value)
        => string.Concat(value.Select(character => char.IsControl(character) ? ' ' : character));

    internal static string Shorten(string description, int capacity)
    {
        if (description.GetCellWidth() <= capacity)
            return description;
        if (capacity < 6)
            return new string('.', capacity);

        int prefixWidth = Math.Min(18, (capacity - 3) / 2);
        int prefixEnd = 0;
        int used = 0;
        while (prefixEnd < description.Length && used + description[prefixEnd].GetCellWidth() <= prefixWidth)
            used += description[prefixEnd++].GetCellWidth();
        int suffixStart = description.Length;
        while (suffixStart > prefixEnd && used + description[suffixStart - 1].GetCellWidth() + 3 <= capacity)
            used += description[--suffixStart].GetCellWidth();
        return description[..prefixEnd] + "..." + description[suffixStart..];
    }

    internal static void Wait(bool noWait)
    {
        if (!noWait && AnsiConsole.Profile.Capabilities.Interactive &&
            !Console.IsInputRedirected && !Console.IsOutputRedirected)
        {
            AnsiConsole.WriteLine("Press any key to exit...");
            Console.ReadKey(intercept: true);
        }
    }
}
