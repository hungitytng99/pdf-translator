# Working on pdf-translator

## Build and test

```bash
dotnet test
dotnet run --project src/PdfTranslator.Cli -- manual.pdf French
```

The tests draw their own documents and talk to a local stand-in for the APIs: no key, no cost, nothing leaves your computer.

Never commit documents or results. `.gitignore` leaves out PDFs, pictures and the files the tool writes. Please do not attach confidential documents to an issue either.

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
