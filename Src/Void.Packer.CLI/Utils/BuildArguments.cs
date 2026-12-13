namespace Void.Packer.CLI.Utils;

internal static class BuildArguments
{
    internal static string[] Normalize(string[] args)
    {
        if (args.Length == 0 || args[0] != "build")
            return args;

        var result = new List<string> { args[0] };
        var includes = new List<string>();
        var excludes = new List<string>();
        for (int index = 1; index < args.Length; index++)
        {
            string argument = args[index];
            int separator = argument.IndexOf('=');
            string option = separator < 0 ? argument : argument[..separator];
            string value = separator < 0 ? null : argument[(separator + 1)..];

            if (option is "-i" or "--include" or "-e" or "--exclude")
            {
                var patterns = option is "-i" or "--include" ? includes : excludes;
                int previousCount = patterns.Count;
                if (value != null)
                    AddPatterns(value, patterns);
                while (index + 1 < args.Length && !args[index + 1].StartsWith('-'))
                    AddPatterns(args[++index], patterns);
                if (patterns.Count == previousCount)
                    throw new ArgumentException($"'{option}' requires at least one wildcard pattern.");
            }
            else if (option is "--encrypt" or "--adaptive")
            {
                if (value == null && index + 1 < args.Length && bool.TryParse(args[index + 1], out _))
                    value = args[++index];
                if (value == null)
                    result.Add(option);
                else if (bool.TryParse(value, out bool enabled))
                    result.Add(enabled ? option : "--no-" + option[2..]);
                else
                    throw new ArgumentException($"'{option}' expects true or false.");
            }
            else
            {
                result.Add(argument);
            }
        }

        if (includes.Count > 0)
        {
            result.Add("--include");
            result.AddRange(includes);
        }
        if (excludes.Count > 0)
        {
            result.Add("--exclude");
            result.AddRange(excludes);
        }
        return result.ToArray();
    }

    private static void AddPatterns(string value, List<string> patterns)
        => patterns.AddRange(value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
}
