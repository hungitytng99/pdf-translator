# Changelog

## Unreleased

- Text on a gradient or a photo no longer leaves a dark box behind when it is replaced.
- Brackets in Arabic and Hebrew text reach the model the right way round.
- More than twice as many tests, among them for batches, passwords, turned pages, links, formulas and right-to-left text.

## 0.2.0

- OpenAI, Gemini and services with an OpenAI-compatible API, next to Claude. More can be added with `IModelProvider`.
- The library and the command line tool are now two packages, `PdfTranslator` and `pdf-translator`.
- Mistakes in the command, such as a wrong page range, are explained instead of ending in an error dump.

## 0.1.0

- First version: PDFs, scans and pictures with Claude.
