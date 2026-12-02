# highlight.js (vendored)

Syntax highlighting for fenced code blocks in the Git Changes markdown preview
(`Components/GitChanges/MarkdownDiffViewer.razor.js`, `highlightCodeIn`).

- Version: 11.12.0
- Source: npm package `@highlightjs/cdn-assets` 11.12.0, files copied unchanged
- License: BSD-3-Clause, see `LICENSE`

| File | What it is |
|---|---|
| `highlight.min.js` | Core plus the "common" languages |
| `languages/powershell.min.js` | PowerShell |
| `languages/fsharp.min.js` | F# |
| `languages/dockerfile.min.js` | Dockerfile |
| `languages/dos.min.js` | Batch |

To update: take the same files from a newer `@highlightjs/cdn-assets`, change the version here, and run
`MarkdownPreviewHighlightTests`, which loads these files and checks the language and alias set.
The token colors are not taken from a highlight.js theme file; they are in `wwwroot/css/git-changes.css`.
