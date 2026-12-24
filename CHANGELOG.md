# Changelog

## Unreleased

- `--batch` also works with OpenAI and Gemini, at half the price. Tested against a local stand-in for their batch services, not yet with the real ones.
- `--cheap-model <id>`: a cheaper model goes first. It says whether the picture of a page has text to translate at all, so the main model is not asked to find text where there is none, and it translates the text of a page. The main model translates again what leaves lines out, changes a number, is not translated or cannot be read.
- `--memory <file>`: translations are kept by the exact text they translate. Text that is in the file is not sent to the model again, on a later page, in a later run or in the next version of the document.
- Long documents need far less memory: the picture of a page is kept only while that page is worked on. Pages also pass the memory for their pixels on to the next page. A text document of 250 pages went from 7 GB to 1.5 GB.
- Erasing text inside pictures and finding room for the new text are several times faster, with the same result pixel for pixel. A text document of 250 pages is set in less than half the time.
- A page no longer keeps its pictures while it waits for the replies of the model. With `--batch`, where all pages wait together, a text document of 250 pages held 10 GB while waiting and now holds 1.5 GB.
- The new text of several pages is set at the same time. The pages and the review list come out in the same order as before.
- The review list now names text that is left out: form fields and comments, text that cannot be seen (covered, outside the page, on a switched-off layer), text along a curve, text used as a mask, and the undrawn text layer of a scan.
- Lines before the start of a PDF, as some mail programs and scanners write them, no longer end in an error dump.
- An error of a PDF library on a file it does not understand is explained instead of ending in an error dump.
- A page for which the model gives no usable reply (it declines, is cut off or breaks the agreed form three times) no longer costs the whole document: the page stays as it was and is named in the review list. When no page gets a reply, the run still fails.
- Text on a gradient or a photo no longer leaves a dark box behind when it is replaced.
- Brackets in Arabic and Hebrew text reach the model the right way round.
- More than twice as many tests, among them for batches, passwords, turned pages, links, formulas and right-to-left text.
- A corpus of 48 documents made for the tests runs through the whole library with a stand-in model and is compared with a recorded baseline.

## 0.2.0

- OpenAI, Gemini and services with an OpenAI-compatible API, next to Claude. More can be added with `IModelProvider`.
- The library and the command line tool are now two packages, `PdfTranslator` and `pdf-translator`.
- Mistakes in the command, such as a wrong page range, are explained instead of ending in an error dump.

## 0.1.0

- First version: PDFs, scans and pictures with Claude.
