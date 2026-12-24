# pdf-translator

Translate a PDF, a scan or an image into another language and get back a PDF that looks like the original. Tables, colors, drawings, links and bookmarks stay where they are, and text inside pictures is translated too.

![A maintenance sheet in English, and the same sheet in French: the table, the colors, the link and the labels in the drawing are in the same places](docs/before-after.png)

<sub>A sample sheet that was drawn for this page. The page on the right is the unedited output of the tool. To make it without an API key, the French text was written by hand and fed in where the model's reply goes: the picture shows the layout, not the quality of a translation.</sub>

It is a .NET command line tool and library. The translation is done by a language model of your choice: [Claude](https://platform.claude.com), [GPT](https://platform.openai.com), [Gemini](https://ai.google.dev), or anything with an OpenAI-compatible API, including models on your own computer.

```bash
pdf-translator manual.pdf French
```

> **Your document is sent to the provider you choose.** The text and an image of each page go to its API, under your own API key and at your own cost. Do not use a cloud provider for documents that you may not share with a third party.

**Contents:** [The problem](#the-problem) · [Why it is hard](#why-it-is-hard) · [The approach](#the-approach) · [Providers](#providers) · [Cost](#cost) · [Install](#install) · [Usage](#usage) · [Output](#output) · [Limits](#limits) · [Contributing](#contributing) · [Contact](#contact)

## The problem

Manuals, training slides, forms and reports are often available only as a PDF. The source file is lost, or it was never shared. To read such a document in another language, people usually have two options, and both lose something:

- **Copy the text into a translator.** The words are translated, but the tables, arrows, colors and pictures that give them meaning are gone.
- **Convert the PDF to Word, translate, and convert back.** The conversion guesses the structure of the page. On anything denser than plain paragraphs, tables break, text boxes move and somebody has to repair the document by hand.

Neither one touches the text inside screenshots, diagrams and scans.

This tool takes a third way: it edits the PDF itself. Only the text is replaced. Everything else on the page is left as it was.

## Why it is hard

A PDF is not a document in the usual sense. It is a list of drawing commands: put these glyphs at this position, draw this line, paint this picture.

| Difficulty | What goes wrong |
|---|---|
| **There are no paragraphs, tables or cells** | The file holds letters with coordinates. Which lines form a sentence, and which belong to two neighboring cells, must be worked out from the page |
| **The translation has another length** | It has to fit into a space that was made for the original. Making everything smaller is easy and unreadable |
| **Old text must disappear without a trace** | Covering it with a white box fails on colored cells, gradients and photos, and leaves the old text in the file |
| **Text inside pictures is only pixels** | It must be found, erased and replaced, and the background behind it restored |
| **Pages are translated separately** | The same term can be translated in three ways in one document, and a sentence can run across two pages |
| **Models leave things out** | On a dense page a language model can skip a line, join two cells or change a number, and the result still reads well |
| **Fonts are incomplete** | An embedded font often holds only the letters that the original used. Some fonts do not even say which letter a glyph stands for |
| **Scripts behave differently** | Arabic and Hebrew run from right to left, Thai and Khmer have no spaces to break lines at, Japanese has rules for what may start a line |

## The approach

The work is divided by what each side does well. **The model reads and translates. Ordinary code measures, erases and draws.** The model never decides where text goes on a page that has real text. It refers to lines by number and says whether a block is aligned left, centered or right; the code knows where each line is.

```mermaid
flowchart LR
    A[PDF, scan<br>or image] --> B[Read letters,<br>positions, colors]
    B --> C[Collect<br>recurring terms]
    C --> D[The model<br>translates each page]
    D --> E[Remove<br>the old text]
    E --> F[Set<br>the new text]
    F --> G[Translated PDF<br>+ review list]
```

1. **Read the page.** Letters are joined into lines from their positions, together with font, size, color and the ruled lines around them. Formulas are recognized and kept in their original form. Text that is hidden behind something else is found and left out.

2. **Fix the terms first.** One request reads the text of the whole document and chooses a translation for each recurring term. Every page then uses the same list. You can edit the list or bring your own.

3. **Translate with the page in view.** The model gets the numbered lines and an image of the page. The image shows what belongs together, so a wrapped sentence is translated as one sentence and two neighboring cells stay separate. The end of the page before and the start of the next one are added when a sentence runs across. Very dense pages are divided into parts.

4. **Check the reply.** Replies must follow a fixed JSON schema. Every line has to come back, either translated or marked as unchanged, and lines that are missing are asked for again, up to twice. Numbers are compared with the original.

5. **Remove the old text, and nothing else.** For real text, only the drawing commands of those letters are taken out of the page, so the background needs no repair. In pictures, the model gives the position of each text, and the code erases the strokes of the letters and fills in the background around them.

6. **Set the new text.** It keeps its size when it fits. When it does not, it first uses the free space around it, up to the next line, border or picture, and only then becomes smaller. Neighboring cells share one size, so that a table does not look uneven. Only the letters in use are embedded.

7. **Say what needs a second look.** Text that had to shrink a lot or does not fit, numbers that differ and terms that were not used consistently are written to a review list.

### Keeping cost and time down

- **Replies are saved.** The same command again costs nothing, and an interrupted run continues where it stopped.
- **Pages run in parallel,** 12 requests at a time by default.
- **Output is short.** It is the expensive part, so the model returns line numbers and translations, never the original text or coordinates of real text.
- **Pictures are read only where needed:** on pages with large pictures or scans.
- **Repeated forms on a page are translated once.**
- **Batch mode** halves the price when you can wait: Claude, OpenAI and Gemini.
- **A cheaper model can go first** (`--cheap-model`). It says whether the picture of a page has any text to translate, and it translates the text. The main model reads the pictures that have text and redoes what fails the checks.
- **A translation memory** (`--memory`) keeps translations by the exact text they translate. The next version of a document then costs what has changed.

## Providers

| `--provider` | Default model | API key | Library |
|---|---|---|---|
| `claude` (default) | `claude-opus-5-6` | `ANTHROPIC_API_KEY` | Anthropic |
| `openai` | `gpt-6.2-sol` | `OPENAI_API_KEY` | OpenAI, Responses API |
| `gemini` | `gemini-4-carbon` | `GEMINI_API_KEY` | Google.GenAI |
| `compatible` | none, use `--model` | `COMPATIBLE_API_KEY`, if there is one | OpenAI, Chat Completions |

```bash
pdf-translator manual.pdf French --provider openai
pdf-translator manual.pdf French --model gemini-3.8-flash        # the provider follows from the model
pdf-translator manual.pdf French --provider compatible --base-url http://localhost:11434/v1 --model <a model that reads images>
```

**How well tested is each one?** The prompts were developed with Claude. The other providers pass the same automated tests, but against a local stand-in, not yet with the real services. Translate a few pages with `--pages` and look at them before you rely on one. The model must be able to read images.

What differs between providers is handled in one place each:

| | Claude | OpenAI | Gemini | Compatible |
|---|---|---|---|---|
| Positions in pictures | pixels | pixels | thousandths, y first | pixels |
| JSON schema | enforced | enforced | enforced | also written into the prompt, checked, asked again |
| Batch at half price | yes | yes | yes | no |
| Another model when a page is declined | yes | no | no | no |

### Add a provider

The translator knows only the interface `IModelProvider`: a prompt with an optional picture goes in, JSON comes out. There are two ways to add one.

**There is a client for [Microsoft.Extensions.AI](https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai).** This is the common .NET interface for language models. Wrap the client and register it:

```csharp
ModelProviders.Register(new ProviderInfo(
    Names: ["mycompany"], DefaultModel: "my-model", KeyVariable: "MYCOMPANY_API_KEY", ModelPrefixes: ["my-"],
    Create: s => new ChatClientProvider(CreateMyChatClient(s.ApiKey, s.Model), s.Model, new ImageLimits(Patch: 28, MaxEdge: 1568, MaxPatches: 1568))));

var translator = new DocumentTranslator(new TranslateOptions { Provider = "mycompany" });
```

`ImageLimits` is the largest picture that the model reads without shrinking it. Look it up in the provider's documentation: when it is wrong, text in pictures is erased at the wrong place.

**There is none, or you need something special.** Implement `IModelProvider`, and `IBatchProvider` if it has batches. `ClaudeProvider` is an example of both.

To add one to this project, put it in its own file under `Providers/` and add it to the list in `ModelProviders.cs`. Prices go into the table in `ModelPrice.cs`.

## Cost

You pay the provider for the tokens of each request. The cost depends mostly on the number of pages, on how much text and how many pictures they hold, and on the model.

- The cost so far is shown while the tool runs, and the total at the end.
- To estimate a large document, translate a few typical pages first: `--pages 1,10-12`.
- Smaller models have a lower price, but they can lose or misplace text on dense pages. Compare a few pages before you choose one with `--model`.
- `--batch` halves the price when you can wait (Claude, OpenAI, Gemini).
- `--cheap-model <id>` lets a cheaper model go first. Its translation of a page stands when it names every line once, leaves almost none out, changes no number and did translate; otherwise the main model translates that part again, and both are paid. These checks find a reply that is broken, not one that is merely worse, so compare a few pages first. The model can belong to another provider. Not together with `--batch`.
- `--memory <file>` keeps every translated block of text in a file, one per line, and takes from it what is the same text again: on a later page, in a later run or in the next version of the document. Only whole blocks with exactly the same text are taken. Blocks with a passage in another style (bold words, links) are always asked for again. A memory serves the language, model and glossary it was filled with.

## Install

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download) or later and an API key of your [provider](#providers).

```bash
git clone https://github.com/hungitytng99/pdf-translator.git
cd pdf-translator
dotnet pack src/PdfTranslator.Cli -c Release -o artifacts
dotnet tool install --global pdf-translator --add-source artifacts
```

To install a [release](https://github.com/hungitytng99/pdf-translator/releases) instead, download `pdf-translator.<version>.nupkg` and give its folder as `--add-source`.

Or run it from the source without installing: `dotnet run --project src/PdfTranslator.Cli -- manual.pdf French`

Windows, macOS and Linux (glibc and musl) on x64 and arm64 are included. On Linux, also install ICU (`libicu`) and fonts for the target language, for example `fonts-liberation`, `fonts-dejavu-core` and `fonts-noto-cjk`.

## Usage

```bash
export ANTHROPIC_API_KEY=...
pdf-translator manual.pdf French
```

This writes `manual.French.pdf`. Progress, cost and time are shown while it runs. PDF, PNG, JPG and WebP files are accepted.

| Option | Meaning |
|---|---|
| `--source German` | Translate only text in this language, for bilingual documents |
| `--glossary terms.txt` | Fixed translations, one `term = translation` per line |
| `--terms auto\|off` | `auto` (default) collects recurring terms first. One more request |
| `--ocr auto\|always\|never` | Read text inside pictures. `auto` does so only for pages with large pictures or scans |
| `--provider <name>` | `claude` (default), `openai`, `gemini` or `compatible`. See [Providers](#providers) |
| `--model <id>` | Default: the default model of the provider |
| `--base-url <address>` | Address of an OpenAI-compatible API, or of a proxy |
| `--pages 1,3-5` | Translate only these pages |
| `--batch` | Half the price, but the result can take up to an hour, in rare cases a day. Claude, OpenAI and Gemini |
| `--cheap-model <id>` | A cheaper model goes first, the main model does what it cannot. See [Cost](#cost) |
| `--memory <file>` | Keep translations in this file and do not pay again for text that is in it. See [Cost](#cost) |
| `--parallel 12` | Requests at the same time. Lower it when you hit rate limits (429) |

| Environment variable | Meaning |
|---|---|
| `ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, `GEMINI_API_KEY`, `COMPATIBLE_API_KEY` | The key of the provider you use |
| `ANTHROPIC_WORKSPACE_ID` | Claude only. Needed for a key that covers the whole organization |
| `PDF_PASSWORD` | Owner password of a PDF that is protected against changes. The result has no password |

### From code

Reference the project `src/PdfTranslator`, or its package `PdfTranslator` from a [release](https://github.com/hungitytng99/pdf-translator/releases).

```csharp
using PdfTranslator;

var translator = new DocumentTranslator(new TranslateOptions { SourceLanguage = "German", Log = Console.WriteLine });
var result = await translator.TranslateAsync("in.pdf", "English", "out.pdf");
Console.WriteLine($"{result.Usage.CostUsd} USD, {result.Warnings.Count} places to review");
```

Use one `DocumentTranslator` per translation.

## Output

| File | Content |
|---|---|
| `<output>.pdf` | The translated document |
| `<output>.review.txt` | Places a person should check |
| `<output>.glossary.txt` | The terms that were chosen. Edit them and pass the file with `--glossary` to translate again |
| `<output>.usage.csv` | Tokens and cost of every request |
| `<output>.cache/` | The model's replies. **Holds the text of your document: delete it when you are done** |

The review list does not catch everything. A dropped or misplaced sentence can go unreported, so have someone read important documents.

The cost is an estimate from the list prices in `ModelPrice.cs`. Prices change: your provider has the exact amount.

## Limits

- Arabic and Hebrew text runs the right way, but the page is not mirrored.
- Comments and the contents of form fields are not translated.
- Vertical Japanese or Chinese text, and table columns that almost touch, can be grouped wrongly.
- WordArt becomes plain text in the same color. Tilted text inside pictures is not supported.
- Old text in pictures is covered, not removed from the file. Do not use this tool to hide confidential information.

## Contributing

Bug reports, ideas and pull requests are welcome. [CONTRIBUTING.md](CONTRIBUTING.md) has the rules, explains how the code is organized and where to make common changes. Changes are listed in [CHANGELOG.md](CHANGELOG.md).

## Contact

- **Bugs and ideas:** [open an issue](https://github.com/hungitytng99/pdf-translator/issues). Issues are public, so do not attach confidential documents.
- **Anything else, and security problems:** Henry Tran, [mhungict99@gmail.com](mailto:mhungict99@gmail.com). See [SECURITY.md](SECURITY.md) for what a security report needs.

## Credits

- The handling of formulas and of text that runs across pages follows ideas from the [BabelDOC paper](https://arxiv.org/abs/2605.10845).
- Consistent terms, asking again for missing lines and shared font sizes follow ideas from [retain-pdf](https://github.com/wxyhgk/retain-pdf).

No code was copied from either.

## License

[Apache-2.0](LICENSE). All dependencies are MIT or Apache-2.0. PDFsharp is pinned to 6.2.4 because later versions are AGPL-3.0.

This is an independent project. It is not affiliated with or endorsed by Anthropic, OpenAI or Google.
