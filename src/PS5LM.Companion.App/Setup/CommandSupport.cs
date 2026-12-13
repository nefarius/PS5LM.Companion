using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Setup;

using Spectre.Console;

namespace PS5LM.Companion.App.Setup;

internal sealed class ConsoleUi : ISetupUi
{
    public bool CanPrompt => !Console.IsInputRedirected;

    public void Info(string message) =>
        Console.WriteLine($"{Ansi.Paint(DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), Ansi.Dim)} {Ansi.Highlight(message)}");

    public bool Confirm(string question)
    {
        Console.Write(question + " [y/N] ");
        return Console.ReadLine()?.Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase) == true;
    }
}

/// <summary>ANSI colours, only when stdout is a terminal that can show them (NO_COLOR and TERM=dumb switch them off).</summary>
internal static class Ansi
{
    public const string Dim = "90";
    public const string Red = "31";
    public const string Green = "32";
    public const string Yellow = "33";

    private static readonly bool Enabled = Detect();

    public static string Paint(string text, string code) => Enabled ? $"\u001b[{code}m{text}\u001b[0m" : text;

    /// <summary>Colours a leading OK / WARN / FAIL word, as printed by <c>--verify-manifest</c>.</summary>
    public static string Highlight(string message)
    {
        foreach (var (word, code) in new[] { ("OK", Green), ("WARN", Yellow), ("FAIL", Red) })
        {
            if (message.StartsWith(word + " ", StringComparison.Ordinal))
            {
                return Paint(word, code) + message[word.Length..];
            }
        }

        return message;
    }

    private static bool Detect()
    {
        if (Console.IsOutputRedirected || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")))
        {
            return false;
        }

        var term = Environment.GetEnvironmentVariable("TERM");
        return !string.Equals(term, "dumb", StringComparison.OrdinalIgnoreCase)
            && (OperatingSystem.IsWindows() || !string.IsNullOrEmpty(term));
    }
}

/// <summary>Parsed command line. <see cref="Repeated"/> keeps every value of a repeatable option, in order.</summary>
internal sealed class ParsedArgs
{
    public Dictionary<string, string?> Values { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, List<string>> Repeated { get; } = new(StringComparer.Ordinal);

    public bool Has(string name) => Values.ContainsKey(name);

    public string? Get(string name) => Values.GetValueOrDefault(name);

    public IReadOnlyList<string> Repeat(string name) =>
        Repeated.TryGetValue(name, out var values) ? values : [];
}

/// <summary>Argument parsing and report printing shared by <c>setup</c> and <c>update</c>.</summary>
internal static class CommandSupport
{
    private static bool TrySplitOption(string arg, out string name, out string? value)
    {
        value = null;
        if (!arg.StartsWith("--", StringComparison.Ordinal))
        {
            name = string.Empty;
            return false;
        }

        var body = arg[2..];
        var equals = body.IndexOf('=');
        if (equals < 0)
        {
            name = body;
            return true;
        }

        name = body[..equals];
        value = body[(equals + 1)..];
        return true;
    }

    public static Dictionary<string, string?> Parse(string[] args, string[] flags, string[] valued)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "-h" or "-?" or "--help")
            {
                result["help"] = null;
                continue;
            }

            if (!TrySplitOption(arg, out var name, out var inlineValue))
            {
                throw new ArgumentException($"Unexpected argument '{arg}'.");
            }

            if (inlineValue is not null)
            {
                if (flags.Contains(name))
                {
                    throw new ArgumentException($"--{name} does not take a value.");
                }

                if (!valued.Contains(name))
                {
                    throw new ArgumentException($"Unknown option '--{name}'.");
                }

                result[name] = inlineValue;
                continue;
            }

            if (flags.Contains(name))
            {
                result[name] = null;
            }
            else if (valued.Contains(name))
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    throw new ArgumentException($"--{name} needs a value.");
                }

                result[name] = args[++i];
            }
            else
            {
                throw new ArgumentException($"Unknown option '{arg}'.");
            }
        }

        return result;
    }

    /// <summary>Like <see cref="Parse"/>, and collects every value of a key that may be passed more than once.</summary>
    public static ParsedArgs ParseWithRepeated(string[] args, string[] flags, string[] valued, string[] repeated)
    {
        var result = new ParsedArgs();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "-h" or "-?" or "--help")
            {
                result.Values["help"] = null;
                continue;
            }

            if (!TrySplitOption(arg, out var name, out var inlineValue))
            {
                throw new ArgumentException($"Unexpected argument '{arg}'.");
            }

            if (inlineValue is not null)
            {
                if (flags.Contains(name))
                {
                    throw new ArgumentException($"--{name} does not take a value.");
                }

                if (!valued.Contains(name) && !repeated.Contains(name))
                {
                    throw new ArgumentException($"Unknown option '--{name}'.");
                }

                var value = inlineValue;
                result.Values[name] = value;
                if (repeated.Contains(name))
                {
                    if (!result.Repeated.TryGetValue(name, out var values))
                    {
                        result.Repeated[name] = values = [];
                    }

                    values.Add(value);
                }

                continue;
            }

            if (flags.Contains(name))
            {
                result.Values[name] = null;
            }
            else if (valued.Contains(name) || repeated.Contains(name))
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    throw new ArgumentException($"--{name} needs a value.");
                }

                var value = args[++i];
                result.Values[name] = value;
                if (repeated.Contains(name))
                {
                    if (!result.Repeated.TryGetValue(name, out var values))
                    {
                        result.Repeated[name] = values = [];
                    }

                    values.Add(value);
                }
            }
            else
            {
                throw new ArgumentException($"Unknown option '{arg}'.");
            }
        }

        return result;
    }

    public static int ParseFtpPort(Dictionary<string, string?> values)
    {
        var ftpPort = 2121;
        if (values.TryGetValue("ftp-port", out var ftp)
            && (!int.TryParse(ftp, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ftpPort) || ftpPort is < 1 or > 65535))
        {
            throw new ArgumentException($"--ftp-port must be an integer from 1 to 65535, got '{ftp}'.");
        }

        return ftpPort;
    }

    public static void PrintReport(IReadOnlyList<ReportLine> lines) => PrintReport(AnsiConsole.Console, lines);

    internal static void PrintReport(IAnsiConsole console, IReadOnlyList<ReportLine> lines)
    {
        console.WriteLine();
        var table = new Table().Border(TableBorder.Rounded).Title("Report");
        table.AddColumn("Status");
        table.AddColumn("Component");
        table.AddColumn("Message");
        foreach (var line in lines)
        {
            var (tag, style) = line.Status switch
            {
                SetupStatus.Ok => ("OK", "green"),
                SetupStatus.Warn => ("WARN", "yellow"),
                _ => ("FAIL", "red"),
            };
            table.AddRow(new Markup($"[{style}]{tag}[/]"), new Text(line.Component), new Text(line.Message));
        }

        console.Write(table);
    }
}
