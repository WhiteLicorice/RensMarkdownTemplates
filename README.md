# RensMarkdownTemplates

This repository owns the Markdown-to-PDF pipeline shared by
[Ren's Courses](https://github.com/WhiteLicorice/Ren-s-Courses) and the private
course-materials workspace. It contains the .NET generator, command-line entrypoint,
Pandoc templates and Lua filters, pinned Pandoc and Tectonic manifests, and the
Mermaid CLI configuration. Consumer repositories include it as a pinned Git
submodule rather than copying these files.

The repository is public so GitHub Actions can initialize the dependency without a
cross-repository credential. It is proprietary, not open source. See
[`LICENSE.md`](LICENSE.md) before using the code, templates, or institutional assets.

## Requirements

- .NET 9 SDK
- Node.js and npm
- Windows x64 or Linux x64

The first build runs `npm ci --include=dev`, so user-level `omit=dev` npm settings never
strip Mermaid CLI or Puppeteer. The generator downloads the pinned Pandoc and Tectonic
archives after verifying their SHA-256 checksums. It keeps those downloaded tools and
generated-document state under the configured `ArtifactsDirectory`, while Puppeteer's
browser cache (`<pipeline-root>/artifacts/puppeteer`) and Tectonic's default package cache
(`<pipeline-root>/artifacts/tectonic-cache`) live under the pipeline root.

## Render one document

```powershell
dotnet run --project src/RensMarkdownTemplates.Cli -- render `
  --input path/to/material.md `
  --output path/to/material.pdf `
  --content-root path/to/consumer `
  --cache-root path/to/consumer/.cache `
  --pipeline-root .
```

Add `--force` to invalidate that document's generated-PDF cache before rendering.
Repository-wide consumers should call `scripts/Convert-All.ps1`, which retains the
course-materials repository's Git-aware discovery, `.pdfignore`, `<!--no-pdf-->`,
Marp exclusions, adjacent output, and source/pipeline hash cache.

## Tectonic cache and offline runs

Tectonic reads its package cache from `<pipeline-root>/artifacts/tectonic-cache` by
default. That path derives from the pipeline root, not from the artifacts directory.

`PdfGeneratorOptions.OnlyCachedTectonic` passes `--only-cached` to Tectonic. The default
is `false`. `PDF_TECTONIC_ONLY_CACHED=1` sets the same mode. The values `1` and `true`
(case-insensitive) enable it. Other values, including `0`, `false`, and padded text, do
not. The mode is on when the option or the variable enables it. An explicit `false` does
not override an enabled variable.

`PdfGeneratorOptions.TectonicCacheDirectory` sets the cache path. The default is the
path above. `PDF_TECTONIC_CACHE_DIR` sets the same path when the option is not set. A
non-empty option wins over the variable. A relative path resolves against the current
directory of the generator process, not the content root or the pipeline root.

Cached mode needs a complete cache. A complete cache holds the bundle index, the format,
and every font the document uses. With a complete cache, a cached run makes no request to
the bundle host. A cold cache has no bundle index. Tectonic then tries to read the index
over the network. The run fails when the host is rate-limited or unreachable. An
incomplete cache can also fail for a missing format or font. The run fails in both cases,
and the log names the cached resource Tectonic could not read.

Render one document from a complete cache with no network:

```powershell
$env:PDF_TECTONIC_ONLY_CACHED = "1"
$env:PDF_TECTONIC_CACHE_DIR = "path/to/tectonic-cache"
dotnet run --project src/RensMarkdownTemplates.Cli -- render `
  --input path/to/material.md `
  --output path/to/material.pdf `
  --content-root path/to/consumer `
  --cache-root path/to/consumer/.cache `
  --pipeline-root .
```

A library caller sets the two options on `PdfGeneratorOptions` instead of the
environment variables.

## Canonical frontmatter

Both consumers accept the same YAML frontmatter. Fields used only by the course site
remain valid when a document is rendered directly.

```yaml
---
title: Example Laboratory
subtitle: CMSC 125 Laboratory Manual 1
lead: A short web-facing summary.
published: 2026-08-01
deadline: 2026-08-08
tags: [cmsc-125]
authors:
  - name: Rene Andre Bedonia Jocsing
    gitHubUserName: WhiteLicorice
    nickname: Ren
isDraft: false
downloadLink: https://drive.google.com/drive/folders/example
submissions:
  - name: Source code
    link: https://example.com/submission
pdf:
  template: default
  variables:
    documentType: Course Syllabus
    courseCode: CMSC 125
    academicTerm: 2nd Semester, A.Y. 2025-2026
    meetingSchedule: "Lecture: MTh 9:00-11:00 AM"
    venue: MILC
---
```

The `pdf` block is optional. `pdf.template` selects a directory under `templates/` and
defaults to `default`. Entries in `pdf.variables` become
`$pdf.variables.<name>$` values in the Pandoc template.

`downloadLink` is optional and exempts one document from generation. A document without
it takes the default path, and the pipeline generates a native PDF. A document with it
owns its own download. The pipeline skips that document, reports it as
`PdfGenerationStatus.External`, and prunes any PDF the document held before. Use it when
an external location carries more than the PDF, such as a folder that bundles starter
files. A blank or whitespace value counts as absent.

Batch discovery applies the exemption. An explicit single-document render does not,
because `render --input` names the document itself. Set
`PdfGeneratorOptions.IncludeExternalDownloads` to `true` for the same override in a
library call.

## License page

Every PDF rendered from `templates/default/template.latex` ends with a standalone `License` page starting on a new page (`\clearpage`). It mirrors the course-material sections of `Ren-s-Courses/LICENSE.md` (Proprietary Nature, Course Materials, Disclaimer, and Limitation of Liability) and omits website source-code sections.

The page is enabled by default. To omit it on a specific document, set `pdf.variables.omitLicense: true` in YAML frontmatter. When `Ren-s-Courses/LICENSE.md` changes, update the matching text in `templates/default/template.latex` manually and re-run the test suite.

## Mermaid diagrams

Mermaid uses the same frontmatter and marker contract on the website and in generated
PDFs. Each step contains a complete Mermaid definition. Put the diagram marker on its
own line where the diagram belongs.

Mermaid paints an edge label's box at half opacity, so the arrow line shows through
the label text. `mermaid.css` at the pipeline root makes that box opaque. The renderer
passes the file to the Mermaid CLI. The CLI appends it to the end of the SVG. The rule
carries the `#my-svg` scope, which matches the SVG id the renderer produces. It
therefore has the same specificity as a diagram's own `%%{init}%%` themeCSS. Source
order then makes it win. Image and icon nodes draw their label box at the same half
opacity. The rule covers them too.

```yaml
diagrams:
  - title: Bubble sort
    key: bubble-sort-pass
    description: Follow one pass through the array.
    steps:
      - title: Compare the first pair
        description: Five is greater than two, so the values are out of order.
        mermaid: |
          flowchart LR
              A[5] --> B[2]
```

```markdown
<!-- diagram: bubble-sort-pass -->
```

Keys use lower-case kebab case. Markers inside fenced code blocks remain literal.
Unreferenced diagrams are not rendered. Repeating a marker repeats the diagram, and the
first declaration wins when frontmatter contains a duplicate key. A Mermaid failure
fails that document without preventing the course site from generating its other PDFs.

In a generated PDF, each step keeps its heading, its description, and its figure on one
page. The diagram heading and its description are a unit of their own. The template holds
that unit until the first step closes. The keep-together unit boxes the step first, so TeX
knows the height of the step. When the step fits on one page and the space left is smaller
than the step, the page breaks before the step.

When the diagram heading and the step fit on one page together, the page breaks before the
heading. The heading then stays with its step. When the two do not fit on one page
together, the heading starts a new page. The step follows it. The heading never stays at
the foot of the page above.

If the step does not fit under the heading on that new page, the page breaks before the
step. The step keeps the next page whole. A heading sits alone at the top of a page only
in that case. It cannot share a page with a step that fits on one page.

A step that fits stays on its page when the page overflows later. A step taller than one
page still renders, and breaks inside itself. The figure keeps its own scale.

Mermaid rendering keeps Chromium sandboxing enabled by default through an empty
`puppeteer-config.json`. Restricted container or CI environments that cannot launch the
Chromium sandbox can opt into `--no-sandbox` and `--disable-setuid-sandbox` by setting
`MERMAID_NO_SANDBOX=1` (or `CI=true`).

## Templates and tests

The default template supports ordinary course materials and the formal syllabus
variables shown above. It also handles syntax-colored code, ruled schedule tables,
institutional assets, and standalone `<!-- newpage -->` markers.

Content between `<!-- landscape-start -->` and `<!-- landscape-end -->` markers, each on
its own line, is rotated onto landscape pages along with its headings and prose. Nothing
else rotates a page. The markers have to pair up, and an unclosed one fails that document
rather than quietly rotating everything after it.

A `::: {.study-schedule}` wrapper draws 6- or 7-column tables that have a header row in
the OBE form's ruled, shaded style with a repeating header, and a heading inside the
wrapper titles the table. Tables with a different column count or no header row fall back
to standard rendering. That is a drawing choice on its own. Nest it inside the markers
when the page also needs turning.

Run the maintained unit gate with:

```powershell
dotnet test tests/RensMarkdownTemplates.Tests/RensMarkdownTemplates.Tests.csproj
```

For the full toolchain path, render `tests/fixtures/mermaid.md` with the CLI and confirm
that the output starts with the `%PDF-` signature. CI runs both checks on Linux.

## Updating consumer pins

Change the pipeline here first and run its tests. After the commit is available on
GitHub, update each consumer's submodule pin and run that consumer's documented build.
Do not copy a template, filter, tool manifest, or generator class back into a consumer.
