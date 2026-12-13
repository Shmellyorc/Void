using Spectre.Console.Rendering;

namespace Void.Packer.CLI.UI;

public class ProgressData
{
    public int TotalFiles { get; set; }
    public int CompletedFiles { get; set; }
    public string CurrentFile { get; set; } = string.Empty;
    public long CurrentFileSize { get; set; }
    public DateTime StartTime { get; set; }
    public long TotalBytesProcessed { get; set; }
}

public static class ProgressRenderer
{
    internal static void Run(int count, string phase, Action<Action<string, bool>> action, string unit = "files")
    {
        if (Console.IsOutputRedirected || !AnsiConsole.Profile.Capabilities.Interactive ||
            !AnsiConsole.Profile.Capabilities.Ansi)
        {
            AnsiConsole.WriteLine($"{phase} {count} {unit}");
            action((_, _) => { });
            return;
        }

        var data = new ProgressData { TotalFiles = count, CurrentFile = phase, StartTime = DateTime.UtcNow };
        AnsiConsole.Live(CreateView(data, unit)).AutoClear(false).Start(context =>
        {
            action((description, completed) =>
            {
                data.CurrentFile = description;
                if (completed)
                    data.CompletedFiles++;
                context.UpdateTarget(CreateView(data, unit));
                context.Refresh();
            });
        });
    }

    public static void Render(ProgressData data) => AnsiConsole.Write(CreateView(data, "files"));

    private static IRenderable CreateView(ProgressData data, string unit)
    {
        double progress = data.TotalFiles > 0 ? (double)data.CompletedFiles / data.TotalFiles : 0;
        TimeSpan elapsed = DateTime.UtcNow - data.StartTime.ToUniversalTime();
        int width = AnsiConsole.Profile.Width;
        int barWidth = Math.Clamp(width - 9, 1, 50);
        var bar = new ProgressBar(progress).SetColor(Color.Green).SetRemainingColor(Color.Grey);
        string file = Terminal.Shorten(Terminal.Plain(data.CurrentFile), Math.Max(1, width - 18));
        string status = $"[bold blue]▶[/] Processing: [bold]{Terminal.Escape(file)}[/]";
        string stats = $"📁 {data.CompletedFiles}/{data.TotalFiles} {unit}  |  ⏱ {ResultRenderer.FormatTime(elapsed)}";
        if (data.CompletedFiles > 5 && data.CompletedFiles < data.TotalFiles && width >= 56)
        {
            TimeSpan remaining = TimeSpan.FromSeconds(
                Math.Max(0, elapsed.TotalSeconds / data.CompletedFiles * data.TotalFiles - elapsed.TotalSeconds));
            stats += $"  |  ⏳ {ResultRenderer.FormatTime(remaining)}";
        }

        var rows = new Rows(
            new Markup(bar.Format(barWidth)),
            new Markup(status),
            new Markup($"[grey]{stats}[/]"));
        return new Padder(rows, new Padding(0, 0, 2, 0)) { Expand = true };
    }
}

public class ProgressBar
{
    private readonly double _progress;
    private readonly Color _color;
    private readonly Color _remainingColor;

    public ProgressBar(double progress, Color color = default, Color remainingColor = default)
    {
        _progress = Math.Clamp(progress, 0, 1);
        _color = color == default ? Color.Green : color;
        _remainingColor = remainingColor == default ? Color.Grey : remainingColor;
    }

    public ProgressBar SetColor(Color color) => new(_progress, color, _remainingColor);
    public ProgressBar SetRemainingColor(Color color) => new(_progress, _color, color);

    public override string ToString() => Format(50);

    internal string Format(int width)
    {
        int filled = (int)(_progress * width);
        string filledBar = new('█', filled);
        string emptyBar = new('░', width - filled);
        return $"[{_color}]{filledBar}[/][{_remainingColor}]{emptyBar}[/] {_progress * 100:F0}%";
    }
}
