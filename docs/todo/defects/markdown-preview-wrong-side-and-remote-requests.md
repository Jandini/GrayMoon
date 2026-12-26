# Markdown preview of the working view: wrong image, and requests to any address

Status: open. Found while building Branch Activity, written 2026-12-25. The read only review of a commit does not have these problems: it reads exact versions and requests nothing. The preview of uncommitted changes, and for diagrams the Documents page, still have them.

## What is wrong

1. **The image can come from the wrong side.** When an image was replaced under the same name, or belongs to a document that was renamed, one side of the preview shows the image of the other. Found by reading.
2. **An encoded path is not decoded.** `my%20plan.png` is not found although `my plan.png` exists. Found by reading.
3. **Remote images are downloaded from any host.** `MarkdownImageEmbedder` has no host policy, so a document can make the App request loopback and intranet addresses. An answer larger than 2 MB is refused, but without a `Content-Length` it is read into memory completely before its size is checked. Found by reading.
4. **A diagram can load remote addresses in the browser.** Of 20 forms tried in Mermaid diagrams, 15 sent a request in the way the preview draws them (headless Edge, 2026-12-25). Opening such a document tells its author that it was opened.

`AGENTS.md`, "Trust boundaries (App)", rule 5, asks for a size cap and a deliberate host policy.

## Direction

- 1 and 2: resolve the image by the version of the document on that side, and decode the path once.
- 3: a host policy that refuses loopback, private and link-local addresses, also after a redirect and after name resolution, and a read that stops at the cap.
- 4: `MarkdownDiffViewer` can already draw diagrams in an isolated frame (`IsolateDiagrams`); the working view and the Documents page opt out because links and formatted text in diagrams are lost there. A Content-Security-Policy for the whole App would close it for every page. **Owner question:** which of the two.
