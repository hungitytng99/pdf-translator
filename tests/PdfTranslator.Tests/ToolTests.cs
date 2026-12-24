using System.Diagnostics;
using Xunit;

namespace PdfTranslator.Tests;

/// The command line tool as a program of its own.
public sealed class ToolTests : DocumentTest
{
    async Task<(int Code, string Output, string Errors)> Run(params string[] args)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "PdfTranslator.Cli.dll"));
        foreach (string arg in args) start.ArgumentList.Add(arg);
        start.Environment["ANTHROPIC_API_KEY"] = "fake-key";
        using var process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(), errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output, await errors);
    }

    [Fact]
    public async Task Translates_a_file_and_shows_what_it_cost()
    {
        var (code, output, errors) = await Run(Samples.Pdf(_folder), "French", Out, "--base-url", _models.Url);
        Assert.Equal((0, ""), (code, errors));
        Assert.Contains($"Saved: {Out}", output);
        Assert.Contains("Cost: $", output);
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
        Assert.DoesNotContain("to review", output);
    }

    [Fact]
    public async Task Lists_what_a_person_should_look_at()
    {
        _models.Dictionary = new Dictionary<string, string> { ["Tighten all bolts to 25 Nm."] = "Serrez toutes les vis à 52 Nm." };
        var (code, output, _) = await Run(Samples.Pdf(_folder), "French", Out, "--base-url", _models.Url);
        Assert.Equal(0, code);
        Assert.Contains("1 item(s) to review:", output);
        Assert.Contains("different numbers", output);
    }

    [Fact]
    public async Task Explains_what_went_wrong()
    {
        var help = Run("--help");
        var option = Run("a.pdf", "French", "--pages", "x");
        var missing = Run(Path.Combine(_folder, "missing.pdf"), "French");
        Assert.Equal(0, (await help).Code);
        Assert.Contains("Usage:", (await help).Output);
        Assert.Equal(2, (await option).Code);
        Assert.Contains("--pages", (await option).Errors);
        Assert.Equal(1, (await missing).Code);
        Assert.StartsWith("Error: File not found", (await missing).Errors);
    }
}
