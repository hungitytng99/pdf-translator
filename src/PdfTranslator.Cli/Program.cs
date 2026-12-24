using System.Globalization;
using PdfTranslator;
using PdfTranslator.Cli;

CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture; // same number format on every machine

if (args.Length < 2 || args.Contains("--help"))
{
    Console.WriteLine(CommandLine.Help);
    return args.Contains("--help") ? 0 : 2;
}

CommandLine command;
try { command = CommandLine.Parse(args); }
catch (CommandLineException e) { Console.Error.WriteLine($"{e.Message}. See --help."); return 2; }

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };

command.Options.Log = Console.WriteLine;
var translator = new DocumentTranslator(command.Options);
try
{
    var result = await translator.TranslateAsync(command.Input, command.Language, command.Output, cancel.Token);
    Console.WriteLine($"Saved: {result.OutputPath}");
    if (result.Warnings.Count > 0)
    {
        Console.WriteLine($"{result.Warnings.Count} item(s) to review:");
        foreach (var w in result.Warnings) Console.WriteLine("  - " + w);
    }
    return 0;
}
catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 1; }
catch (Exception e) when (e is TranslationException or IOException or HttpRequestException)
{
    Console.Error.WriteLine("Error: " + e.Message);
    return 1;
}
finally { if (translator.Usage.Steps.Count > 0) Console.WriteLine(translator.Usage); }
