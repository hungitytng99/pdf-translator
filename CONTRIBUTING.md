# Contributing

Bug reports, ideas and pull requests are welcome. For questions, open an issue or write to mhungict99@gmail.com. Report security problems [by email](SECURITY.md), not in an issue. Everyone here follows the [code of conduct](CODE_OF_CONDUCT.md).

## Rules for pull requests

1. **Talk first about large changes.** Open an issue before you add a provider, an option or a dependency, or change how pages are laid out. Small fixes need no issue.
2. **One subject for each pull request**, on a branch of your fork, against `main`. No reformatting of code that you do not change otherwise.
3. **Every change in behavior comes with a test** that fails without it. See [Tests](#tests).
4. **The checks pass** on Linux, macOS and Windows: tests, formatting, no warnings, no vulnerable packages.
5. **Users can read about it.** Update the README, and add a line under `Unreleased` in `CHANGELOG.md` when users notice the change.
6. **No documents, results or API keys**, not even in the history of the branch. Do not attach confidential documents to an issue either.
7. **New dependencies are MIT, BSD or Apache-2.0**, and there is a reason why the code cannot do without them.
8. **Say what it costs.** When a change sends more, or something else, to the model, write in the pull request what that does to the price and to saved replies.

Write the subject of a commit as an instruction, such as "Keep links on turned pages", and explain the reason below it when it is not obvious.

Your contribution is licensed under [Apache-2.0](LICENSE), like the rest of the project. Only submit what you may license that way: do not copy code from projects under the GPL or AGPL, which includes several PDF tools.

## Build and test

```bash
dotnet test
dotnet format                    # before you commit
dotnet run --project src/PdfTranslator.Cli -- manual.pdf French
```

You need the .NET 8 SDK or a later one. On Linux, install the fonts `fonts-liberation` and `fonts-dejavu-core`.

`.gitignore` leaves out PDFs, pictures and the files that the tool writes.

## Code style

`dotnet format` and `.editorconfig` settle the formatting. Beyond that:

- Write for the reader: plain names, short comments that say why and not what.
- Prefer a rule that holds for all documents to an exception for one. Numbers are relative to the size of the text, not fixed pixels.
- When something cannot be done reliably, keep the original and add it to the review list. Never drop text silently.
- Keep types `internal` unless users of the library need them.

## Tests

The tests draw their own documents and talk to a local stand-in for the APIs: no key, no cost, nothing leaves your computer.

| File | For |
|---|---|
| `DocumentTest` | base class: translates a document and reads the result |
| `Samples`, `RawPdf` | the documents. `RawPdf` writes a page command by command, for what drawing libraries do not produce |
| `FakeModels` | the stand-in for the providers. Set `Reply` to answer something special |
| `CorpusTests`, `StandInModel` | runs every document in `Corpus/documents` through the library and compares with a recorded baseline. See [the corpus](tests/PdfTranslator.Tests/Corpus/README.md) |

Translate a whole document and check the result as a reader would see it, rather than calling single methods. Add a new kind of document to `Samples` or draw it in the test. The only files are those of the corpus, for documents that only another program can write, such as a browser's print: they are made for the tests, never taken from a real document.

## Where things are

```
src/PdfTranslator/        the library
  DocumentTranslator.cs   runs the steps, start reading here
  TranslateOptions.cs     all settings
  Pages/                  reading: what is on a page
  Translation/            asking the model
  Providers/              one file for each provider
  Writing/                making the new file
  Reporting/              progress, cost, review list
src/PdfTranslator.Cli/    the command line tool: options and messages only
tests/                    tests for both
docs/                     pictures for the README
Directory.Build.props     version and settings of all projects
Directory.Packages.props  versions of all packages
```

The steps, in the order in which `DocumentTranslator` runs them:

| Step | Files |
|---|---|
| Open the file | `SourceFile` makes a PDF from a picture and removes the protection |
| Read the pages | `PageReader`, `PageText` (letters to lines, formulas), `DocumentFacts` (headers, logos and sentences that run across pages) |
| Find hidden text | `HiddenTextFinder`, `HiddenText` |
| Fix the terms | `TermList` |
| Translate a page | `PageTranslator`, `PageParts` (dividing dense pages, repeated forms), `StyleTags` (the text format sent to the model) |
| Ask the model | `ModelTranslator` (all prompts, saved replies), `BatchJobs`, then a provider |
| Set the new text | `PageComposer` (where each text goes), `TextLayout` (line breaks, size), `PlacedText` (even sizes and colors) |
| Remove the old text | `TextRemover`, `ContentStripper` |
| Write the file | `DocumentWriter`, `Bookmarks`, `FontSubset` |

Two classes are used by several steps: `PageWork` holds everything known about one page, and `Raster` answers questions about its pixels, such as where a border or free space is.

## Common changes

| To | Change |
|---|---|
| Add a provider | A new file in `Providers/` and one line in `ModelProviders.cs`. See [Providers](README.md#add-a-provider) |
| Add or update a price | `Reporting/ModelPrice.cs` |
| Change a prompt | `Translation/ModelTranslator.cs`. Saved replies then no longer match, so documents are translated, and paid for, again |
| Add an option | `TranslateOptions.cs`, `CommandLine.cs` and the table in the README |
| Update a package | `Directory.Packages.props`. Keep PDFsharp at 6.2.4: later versions are AGPL-3.0 |

## Release

1. Set `Version` in `Directory.Build.props` and describe the changes in `CHANGELOG.md`.
2. Commit, then push a tag with the same version:

```bash
git tag v0.2.0 && git push origin v0.2.0
```

The release workflow runs all tests on Linux, macOS and Windows, and then makes a GitHub release with the packages.
