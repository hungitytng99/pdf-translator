# Security

Please do not report a security problem in a public issue. Write to **mhungict99@gmail.com** and describe:

- what can happen, and to whom
- the steps to reproduce it, with a document you made for this purpose
- the version, the operating system and the provider

Do not send confidential documents or API keys. If a key has leaked, revoke it at the provider first.

Only the latest release gets fixes.

## What counts

Examples: a document that makes the tool write or read files elsewhere, an API key that ends up in a log, a result or a saved reply, or a document sent somewhere other than the chosen provider.

These are known and described in the [README](README.md): the text and pictures of a document go to the chosen provider, `<output>.cache/` holds the text of the document, and old text in pictures is covered, not removed.
