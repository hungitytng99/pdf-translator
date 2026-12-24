# Corpus

Documents that are run through the whole library with a stand-in model, so that a change which breaks a kind of document shows up without an API key and without cost.

Every document here was made for these tests. Never add a real document: draw one that shows the same problem.

| Path | Content |
|---|---|
| `documents/` | The documents. `chrome-*` were printed by a browser, `office-*` exported by an office suite, `plot-*` written by a plotting library, `scan-*` are pictures of pages, `var-*` are variants of the others (turned, cropped, protected, damaged), `raw-*` are written command by command for rare parts of the PDF format |
| `baseline.tsv` | What was measured for each document the last time it was recorded |
| `scripts.txt` | One sentence in each of 28 writing systems, for `chrome-scripts.pdf` |
| `make/` | The scripts that made the documents. They are kept to show how; the files in `documents/` are what the tests use |

## What is checked

`CorpusTests` translates each document twice with `StandInModel`:

- **Unchanged**: every line comes back as it was. The result should look like the document and hold the same words.
- **Longer**: every word gets accents and every third word comes twice. No word of the document should be left, and the longer text has to find room.

For each document `baseline.tsv` holds:

| Column | Meaning |
|---|---|
| `outcome` | `done`, `refused` (stopped with an explanation) or `crashed` (any other error) |
| `ink` | Unchanged text: percent of the dark pixels that have no partner within 2 pixels in the other picture, at 60 dpi |
| `lost` | Unchanged text: words of the document that the result no longer holds |
| `left` | Every word changed: words of the document that the result still holds |

A document may get better than its row. The test fails when it gets worse: a worse outcome, 3 more points of `ink`, or clearly more words lost or left. On a machine that lacks a font for the document, only the outcome is checked.

The rows record what the library does today, including what it does wrong. `raw-ocr-layer.pdf` keeps all 190 words of its hidden text layer, `raw-layers.pdf` loses the 9 words of a layer that is switched off. A row is a floor, not a target.

The stand-in returns every line as a block of its own, aligned left. So `ink` is high for justified text and for right-to-left text, and that says nothing about the library.

## Record the baseline again

After a change that is meant to alter the results:

```bash
CORPUS_RECORD=1 dotnet test --filter Category=Corpus
```

Look at the difference in `baseline.tsv` before you commit it: every number that went up needs a reason.

## Add a document

1. Make it with a script in `make/`, or by hand, and put it into `documents/`.
2. Record the baseline.
3. Say in the pull request what the document shows.

To leave these tests out of a quick run: `dotnet test --filter Category!=Corpus`.
