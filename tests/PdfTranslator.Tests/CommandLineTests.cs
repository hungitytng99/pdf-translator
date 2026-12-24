using PdfTranslator.Cli;
using Xunit;

namespace PdfTranslator.Tests;

public sealed class CommandLineTests
{
    [Fact]
    public void Names_the_output_after_the_input_and_the_language()
    {
        var command = CommandLine.Parse(["folder/manual.pdf", "French"]);
        Assert.Equal(Path.GetFullPath("folder/manual.French.pdf"), command.Output);
        Assert.Equal("other.pdf", CommandLine.Parse(["manual.pdf", "French", "other.pdf"]).Output);
    }

    [Fact]
    public void Reads_the_options()
    {
        var options = CommandLine.Parse(["a.pdf", "French", "--pages", "1,3-5", "--ocr", "Never", "--terms", "off", "--batch",
            "--provider", "gemini", "--model", "m", "--base-url", "http://localhost", "--parallel", "3", "--source", "German",
            "--cheap-model", "small", "--memory", "memory.jsonl"]).Options;
        Assert.Equal([1, 3, 4, 5], options.Pages!.Order());
        Assert.Equal(OcrMode.Never, options.Ocr);
        Assert.False(options.AutoTerms);
        Assert.True(options.Batch);
        Assert.Equal(("small", "memory.jsonl"), (options.CheapModel, options.Memory));
        Assert.Equal(("gemini", "m", "http://localhost", 3, "German"), (options.Provider, options.Model, options.BaseUrl, options.Parallelism, options.SourceLanguage));
    }

    [Theory]
    [InlineData("--pages", "x")]
    [InlineData("--pages", "5-3")]
    [InlineData("--pages", "1-2-3")]
    [InlineData("--parallel", "0")]
    [InlineData("--ocr", "maybe")]
    [InlineData("--terms", "maybe")]
    [InlineData("--glossary", "missing.txt")]
    [InlineData("--nothing", "x")]
    public void Explains_a_wrong_option(string name, string value) =>
        Assert.Contains(name == "--glossary" ? value : name, Assert.Throws<CommandLineException>(() => CommandLine.Parse(["a.pdf", "French", name, value])).Message);

    [Fact]
    public void Explains_a_missing_value_or_language()
    {
        Assert.Contains("--model", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["a.pdf", "French", "--model"])).Message);
        Assert.Contains("language", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["a.pdf", "--pages", "1"])).Message);
    }
}
