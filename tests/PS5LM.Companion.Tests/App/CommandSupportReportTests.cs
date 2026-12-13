using PS5LM.Companion.App.Setup;
using PS5LM.Companion.Core.Setup;
using Spectre.Console;

namespace PS5LM.Companion.Tests.App;

public sealed class CommandSupportReportTests
{
    [Fact]
    public void Report_fields_render_as_literal_text_not_markup()
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer),
        });
        console.Profile.Width = 120;

        CommandSupport.PrintReport(console, [new ReportLine("PS5LM [red]", SetupStatus.Ok, "installed [/] [bold]now[/]")]);

        var output = writer.ToString();
        Assert.Contains("PS5LM [red]", output);
        Assert.Contains("installed [/] [bold]now[/]", output);
    }
}