using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RensMarkdownTemplates.Models;
using RensMarkdownTemplates.Services;

namespace RensMarkdownTemplates.Tests;

/// <summary>
/// Regression tests for toolchain lock persistence, LaTeX escaping, front matter allowlisting, and symlink containment.
/// </summary>
public class EscapingAndContainmentRegressionTests
{
    // --- Finding 1: Persistent lock file without FileOptions.DeleteOnClose ---

    [Fact]
    public async Task ToolchainProvider_LockFile_PersistsInLocksDirectoryAndKeepsStagingRootClean()
    {
        using var tempDir = new TempDirectory();
        var artifactsDir = Path.Combine(tempDir.Path, "artifacts");

        var (brokenZip, brokenSha) = CreateToolZip("bin/wrong-name", "wrong");
        var brokenHandler = new FakeHttpMessageHandler(() => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(brokenZip) }));

        var options = new PdfGeneratorOptions
        {
            ContentRoot = tempDir.Path,
            PipelineRoot = tempDir.Path,
            ArtifactsDirectory = artifactsDir
        };

        var brokenInfo = new ToolInfo
        {
            Version = "1.0.0",
            Archives = new Dictionary<string, ToolArchive>
            {
                ["linux-x64"] = new ToolArchive
                {
                    Url = "https://example.test/broken.zip",
                    Sha256 = brokenSha,
                    ExecutablePath = "bin/expected-tool"
                }
            }
        };

        var lockPath = ToolchainProvider.GetLockFilePath(artifactsDir, "pandoc", "1.0.0", "linux-x64");
        var stagingRoot = Path.Combine(artifactsDir, "pdf-toolchain", "pandoc", "1.0.0");

        var failingProvider = new ToolchainProvider(options, () => new HttpClient(brokenHandler, disposeHandler: false));
        var failedOk = await failingProvider.BootstrapToolAsync("pandoc", brokenInfo, "linux-x64",
            NullLogger.Instance, CancellationToken.None);

        Assert.False(failedOk);
        // Staging root must remain completely clean of lock files and temp artifacts.
        Assert.Empty(Directory.GetFiles(stagingRoot));
        Assert.Empty(Directory.GetDirectories(stagingRoot));
        // Lock file must persist on disk (not opened with FileOptions.DeleteOnClose).
        Assert.True(File.Exists(lockPath));

        var (goodZip, goodSha) = CreateToolZip("bin/expected-tool", "valid-binary");
        var goodHandler = new FakeHttpMessageHandler(() => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(goodZip) }));
        var goodInfo = new ToolInfo
        {
            Version = "1.0.0",
            Archives = new Dictionary<string, ToolArchive>
            {
                ["linux-x64"] = new ToolArchive
                {
                    Url = "https://example.test/good.zip",
                    Sha256 = goodSha,
                    ExecutablePath = "bin/expected-tool"
                }
            }
        };

        var okProvider = new ToolchainProvider(options, () => new HttpClient(goodHandler, disposeHandler: false));
        var ok = await okProvider.BootstrapToolAsync("pandoc", goodInfo, "linux-x64",
            NullLogger.Instance, CancellationToken.None);

        Assert.True(ok);
        Assert.True(File.Exists(lockPath));
        Assert.NotNull(okProvider.PandocPath);
    }

    // --- Finding 2: Fenced raw-LaTeX bypass in EscapeFrontMatterPdfVariables ---

    [Theory]
    [InlineData("```{=latex}\n\\write18{id}\n```")]
    [InlineData("  ```{=latex}\n\\write18{id}\n  ```")]
    [InlineData("````{=latex}\n\\write18{id}\n````")]
    public void EscapeLatexOutsideInlineCode_FencedRawLatexBlock_IsEscapedCompletely(string input)
    {
        Assert.Empty(PdfGeneratorService.GetInlineCodeRanges(input));

        var escaped = PdfGeneratorService.EscapeLatexOutsideInlineCode(input);

        Assert.DoesNotContain("{=latex}", escaped);
        Assert.DoesNotContain(@"\write18{id}", escaped);
        Assert.Contains(@"\{=latex\}", escaped);
        Assert.Contains(@"\textbackslash{}write18\{id\}", escaped);
    }

    [Fact]
    public async Task Generator_FencedRawLatexInPdfVariables_CannotInjectRawLatexIntoTex()
    {
        var pandoc = await ResolvePandocAsync();
        using var tempDir = new TempDirectory();
        await WriteRealTemplatePipelineAsync(tempDir.Path);

        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "fence-var.md"), """
            ---
            title: Fenced Variable Guard
            published: 2026-03-01
            pdf:
              variables:
                documentType: "Lab & Quiz #1 (100%)"
                courseCode: FIXTURE 101
                venue: |
                  ```{=latex}
                  \write18{pwn_fence}
                  ```
                meetingSchedule: "Use `foo_bar` & `baz%`"
                omitLicense: true
            ---

            Body paragraph.
            """);

        var toolchain = new RealPandocToolchainProvider(tempDir.Path, pandoc);
        var runner = new RealPandocFakeTectonicRunner(pandoc);
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("fence-var")?.Status);
        var tex = Assert.Single(runner.GeneratedTexContents);
        Assert.DoesNotContain(@"\write18{pwn_fence}", tex);
        Assert.Contains(@"Lab \& Quiz \#1 (100\%)", tex);
        Assert.Contains(@"\texttt{foo\_bar} \& \texttt{baz\%}", tex);
        Assert.DoesNotContain(@"\section*{License}", tex);
    }

    [Theory]
    [InlineData("> ```{=latex}\n> \\write18{pwn}\n> ```")]
    [InlineData("> > ```{=latex}\n> > \\write18{pwn}\n> > ```")]
    [InlineData("- ```{=latex}\n  \\write18{pwn}\n  ```")]
    [InlineData("+ ```{=latex}\n  \\write18{pwn}\n  ```")]
    [InlineData("* ```{=latex}\n  \\write18{pwn}\n  ```")]
    [InlineData("1. ```{=latex}\n   \\write18{pwn}\n   ```")]
    [InlineData("- item\n\n    ```{=latex}\n    \\write18{pwn}\n    ```")]
    [InlineData("> ~~~{=latex}\n> \\write18{pwn}\n> ~~~")]
    [InlineData("- ~~~{=latex}\n  \\write18{pwn}\n  ~~~")]
    [InlineData("> `foo\n>\n> \\write18{pwn}\n> bar`")]
    public void EscapeLatexOutsideInlineCode_ContainerNestedFencesAndMultilineSpans_AreEscapedCompletely(string input)
    {
        Assert.Empty(PdfGeneratorService.GetInlineCodeRanges(input));

        var escaped = PdfGeneratorService.EscapeLatexOutsideInlineCode(input);

        Assert.DoesNotContain("{=latex}", escaped);
        Assert.DoesNotContain(@"\write18{pwn}", escaped);
        Assert.Contains(@"\textbackslash{}write18\{pwn\}", escaped);
    }

    [Fact]
    public void EscapeLatexOutsideInlineCode_InlineRawAttributeAndLegitimateInlineCode_HandledSafely()
    {
        var rawAttr = @"`\write18{pwn}`{=latex}";
        var escapedRawAttr = PdfGeneratorService.EscapeLatexOutsideInlineCode(rawAttr);
        Assert.DoesNotContain("{=latex}", escapedRawAttr);
        Assert.Contains(@"\{=latex\}", escapedRawAttr);

        var legit = "See `foo_bar` for details & 100%";
        var escapedLegit = PdfGeneratorService.EscapeLatexOutsideInlineCode(legit);
        Assert.Equal(@"See `foo_bar` for details \& 100\%", escapedLegit);

        var nestedTicks = "Use `` `a_b` `` & `c%d`";
        var escapedNested = PdfGeneratorService.EscapeLatexOutsideInlineCode(nestedTicks);
        Assert.Equal(@"Use `` `a_b` `` \& `c%d`", escapedNested);
    }

    [Fact]
    public async Task Generator_ContainerNestedFencedRawLatexInPdfVariables_CannotInjectRawLatexIntoTex()
    {
        var pandoc = await ResolvePandocAsync();
        using var tempDir = new TempDirectory();
        await WriteRealTemplatePipelineAsync(tempDir.Path);

        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "container-fence-var.md"), """
            ---
            title: Container Fence Guard
            published: 2026-03-01
            pdf:
              variables:
                courseCode: |
                  > ```{=latex}
                  > \write18{pwn_bq}
                  > ```
                documentType: |
                  - ```{=latex}
                    \write18{pwn_list}
                    ```
                venue: |
                  > ~~~{=latex}
                  > \write18{pwn_tilde}
                  > ~~~

                  - item

                      ```{=latex}
                      \write18{pwn_indent}
                      ```

                  > `foo
                  >
                  > \write18{pwn_bq_split}
                  > bar`

                  `\write18{pwn_inline}`{=latex}
                meetingSchedule: "See `foo_bar` for details"
            ---

            Body paragraph.
            """);

        var toolchain = new RealPandocToolchainProvider(tempDir.Path, pandoc);
        var runner = new RealPandocFakeTectonicRunner(pandoc);
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("container-fence-var")?.Status);
        var tex = Assert.Single(runner.GeneratedTexContents);
        Assert.DoesNotContain(@"\write18{pwn_bq}", tex);
        Assert.DoesNotContain(@"\write18{pwn_list}", tex);
        Assert.DoesNotContain(@"\write18{pwn_tilde}", tex);
        Assert.DoesNotContain(@"\write18{pwn_indent}", tex);
        Assert.DoesNotContain(@"\write18{pwn_bq_split}", tex);
        Assert.DoesNotContain(@"\write18{pwn_inline}", tex);
        Assert.Contains(@"See \texttt{foo\_bar} for details", tex);
    }

    // --- Finding 3: Dead $if(math)$ removed & yaml_metadata_block disabled ---

    [Fact]
    public async Task TemplateLatex_DoesNotContainDeadMathVariable()
    {
        var templatePath = Path.Combine(RepositoryRoot(), "templates", "default", "template.latex");
        var template = await File.ReadAllTextAsync(templatePath);

        Assert.DoesNotContain("$if(math)$", template);
        Assert.DoesNotContain("$math$", template);
    }

    [Fact]
    public async Task Generator_BlocksUnallowlistedFrontmatterAndBodyYamlInjection_WhilePreservingHighlightingAndRules()
    {
        var pandoc = await ResolvePandocAsync();
        using var tempDir = new TempDirectory();
        await WriteRealTemplatePipelineAsync(tempDir.Path);

        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "injection-guard.md"), """
            ---
            title: 'Safe Title & 100%'
            published: 2026-03-01
            tags:
              - fixture-101
            math: '\write18{math_pwn}'
            author: '\write18{raw_author_pwn}'
            highlighting-macros: '\write18{hm_pwn}'
            firstTag: '\write18{tag_pwn}'
            publishedFormatted: '\write18{pub_pwn}'
            deadlineFormatted: '\write18{dl_pwn}'
            authors:
              - name: 'Alice \write18{auth_pwn} & Bob'
            pdf:
              variables:
                courseCode: FIXTURE 101
            ---

            Intro text.

            ---

            ---
            math: '\write18{body_math}'
            highlighting-macros: '\write18{body_hm}'
            author: '\write18{body_author}'
            pdf:
              variables:
                venue: '\write18{body_venue}'
            ---

            ```csharp
            public class Demo { public int Value => 42; }
            ```
            """);

        var toolchain = new RealPandocToolchainProvider(tempDir.Path, pandoc);
        var runner = new RealPandocFakeTectonicRunner(pandoc);
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("injection-guard")?.Status);
        var pandocCall = Assert.Single(runner.Invocations, c => c.Executable == pandoc);
        Assert.Contains("markdown-yaml_metadata_block+lists_without_preceding_blankline", pandocCall.Args);

        var tex = Assert.Single(runner.GeneratedTexContents);
        var beginDocIdx = tex.IndexOf(@"\begin{document}", StringComparison.Ordinal);
        Assert.True(beginDocIdx > 0);
        var preamble = tex[..beginDocIdx];

        // None of the unallowlisted frontmatter or body YAML keys may inject raw LaTeX.
        Assert.DoesNotContain(@"\write18{math_pwn}", tex);
        Assert.DoesNotContain(@"\write18{raw_author_pwn}", tex);
        Assert.DoesNotContain(@"\write18{auth_pwn}", tex);
        Assert.DoesNotContain(@"\write18{hm_pwn}", tex);
        Assert.DoesNotContain(@"\write18{tag_pwn}", tex);
        Assert.DoesNotContain(@"\write18{pub_pwn}", tex);
        Assert.DoesNotContain(@"\write18{dl_pwn}", tex);
        Assert.DoesNotContain("body_math", preamble);
        Assert.DoesNotContain("body_hm", preamble);
        Assert.DoesNotContain("body_author", preamble);
        Assert.DoesNotContain("body_venue", preamble);

        // Legitimate metadata, syntax highlighting, and horizontal rules still work.
        Assert.Contains(@"Safe Title \& 100\%", tex);
        Assert.Contains("FIXTURE 101", tex);
        Assert.Contains(@"\newcommand{\KeywordTok}", preamble);
        Assert.Contains(@"\begin{Highlighting}", tex);
        Assert.Contains(@"\rule{0.5\linewidth}{0.5pt}", tex);
    }

    // --- Finding 4: Symlink containment bypass in ResolveMediaPaths ---

    [Fact]
    public async Task Generator_FileSymlinkPointingOutsideContentRoot_IsRejected()
    {
        using var parentDir = new TempDirectory();
        var contentRoot = Path.Combine(parentDir.Path, "site");
        await WriteMinimalPipelineAsync(contentRoot);

        var outsideFile = Path.Combine(parentDir.Path, "outside-secret.png");
        await File.WriteAllBytesAsync(outsideFile, [0x89, 0x50, 0x4E, 0x47]);

        var materials = Path.Combine(contentRoot, "Content", "Materials");
        var mediaDir = Path.Combine(materials, "media");
        Directory.CreateDirectory(mediaDir);
        File.CreateSymbolicLink(Path.Combine(mediaDir, "evil-link.png"), outsideFile);

        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: File Symlink Guard\npublished: 2026-03-01\n---\n\n![x](media/evil-link.png)\n");

        var toolchain = new RecordingToolchainProvider(contentRoot);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var logger = new CollectingLogger();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, contentRoot);

        await generator.RunAsync(logger);

        Assert.Equal(PdfGenerationStatus.Failed, manifest.GetResult("lesson")?.Status);
        Assert.Contains(logger.Warnings, w => w.Contains("media/evil-link.png"));
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task Generator_DirectorySymlinkPointingOutsideContentRoot_IsRejected()
    {
        using var parentDir = new TempDirectory();
        var contentRoot = Path.Combine(parentDir.Path, "site");
        await WriteMinimalPipelineAsync(contentRoot);

        var outsideDir = Path.Combine(parentDir.Path, "outside-dir");
        Directory.CreateDirectory(outsideDir);
        await File.WriteAllBytesAsync(Path.Combine(outsideDir, "secret.png"), [0x89, 0x50, 0x4E, 0x47]);

        var materials = Path.Combine(contentRoot, "Content", "Materials");
        Directory.CreateSymbolicLink(Path.Combine(materials, "media"), outsideDir);

        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: Dir Symlink Guard\npublished: 2026-03-01\n---\n\n![x](media/secret.png)\n");

        var toolchain = new RecordingToolchainProvider(contentRoot);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var logger = new CollectingLogger();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, contentRoot);

        await generator.RunAsync(logger);

        Assert.Equal(PdfGenerationStatus.Failed, manifest.GetResult("lesson")?.Status);
        Assert.Contains(logger.Warnings, w => w.Contains("media/secret.png"));
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task Generator_WwwrootSymlinkEscapingToContentRoot_IsRejected()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);

        var secretInContentRoot = Path.Combine(tempDir.Path, "secret.png");
        await File.WriteAllBytesAsync(secretInContentRoot, [0x89, 0x50, 0x4E, 0x47]);

        var wwwrootImages = Path.Combine(tempDir.Path, "wwwroot", "images");
        Directory.CreateDirectory(wwwrootImages);
        File.CreateSymbolicLink(Path.Combine(wwwrootImages, "escape.png"), secretInContentRoot);

        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: Wwwroot Symlink Guard\npublished: 2026-03-01\n---\n\n![x](/images/escape.png)\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var logger = new CollectingLogger();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(logger);

        Assert.Equal(PdfGenerationStatus.Failed, manifest.GetResult("lesson")?.Status);
        Assert.Contains(logger.Warnings, w => w.Contains("/images/escape.png"));
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task Generator_InRootSymlinkInsideContentRoot_IsAllowed()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);

        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        var mediaDir = Path.Combine(materials, "media");
        Directory.CreateDirectory(mediaDir);
        var realFile = Path.Combine(mediaDir, "real.png");
        await File.WriteAllBytesAsync(realFile, [0x89, 0x50, 0x4E, 0x47]);
        File.CreateSymbolicLink(Path.Combine(mediaDir, "alias.png"), realFile);

        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: In-Root Symlink\npublished: 2026-03-01\n---\n\n![x](media/alias.png)\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("lesson")?.Status);
        var markdown = Assert.Single(runner.MarkdownInputs);
        Assert.Matches(@"!\[x\]\(media/[0-9a-f]{8}-real\.png\)", markdown);
    }

    // --- Helpers ---

    private static async Task WriteMinimalPipelineAsync(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "Content", "Materials"));
        Directory.CreateDirectory(Path.Combine(root, "PdfTemplates", "default"));
        await File.WriteAllTextAsync(
            Path.Combine(root, "PdfTemplates", "default", "template.latex"), "$body$");
        await File.WriteAllTextAsync(Path.Combine(root, ".mmdc.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(root, "package-lock.json"), "{}");
    }

    private static async Task WriteRealTemplatePipelineAsync(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "Content", "Materials"));
        var targetTmpl = Path.Combine(root, "templates", "default");
        Directory.CreateDirectory(targetTmpl);
        var sourceTmpl = Path.Combine(RepositoryRoot(), "templates", "default");
        foreach (var file in Directory.EnumerateFiles(sourceTmpl))
            File.Copy(file, Path.Combine(targetTmpl, Path.GetFileName(file)), overwrite: true);
        await File.WriteAllTextAsync(Path.Combine(root, ".mmdc.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(root, "package-lock.json"), "{}");
    }

    private static (byte[] ZipBytes, string Sha256) CreateToolZip(string entryPath, string content)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(entryPath);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }

        var bytes = ms.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return (bytes, hash);
    }

    private static async Task<string> ResolvePandocAsync()
    {
        var root = RepositoryRoot();
        using var outputTemp = new TempDirectory();
        var toolchain = new ToolchainProvider(new PdfGeneratorOptions
        {
            ContentRoot = root,
            PipelineRoot = root,
            OutputDirectory = outputTemp.Path
        });
        if (await toolchain.BootstrapAsync(NullLogger.Instance) && toolchain.PandocPath is not null)
            return toolchain.PandocPath;
        return "pandoc";
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "templates")))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("the repository root was not found above the test binary");
    }

    private sealed class FakeHttpMessageHandler(Func<Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder();
    }

    private sealed class RealPandocToolchainProvider(string root, string pandocPath) : IToolchainProvider
    {
        public Task<bool> BootstrapAsync(Microsoft.Extensions.Logging.ILogger logger, CancellationToken ct = default)
            => Task.FromResult(true);
        public string RuntimeIdentifier => "linux-x64";
        public bool IsSupported => true;
        public string? PandocPath => pandocPath;
        public string? TectonicPath => Path.Combine(root, "fake-tectonic");
        public string TectonicBundleUrl => "https://example.test/bundle.tar";
        public string TemplatesPath => Path.Combine(root, "templates");
        public string MermaidConfigPath => Path.Combine(root, ".mmdc.json");
        public string OutputDirectory => Path.Combine(root, "wwwroot", "pdfs");
        public string CacheStateDirectory => Path.Combine(root, "artifacts", "material-pdfs", "state");
        public string WorkDirectory => Path.Combine(root, "artifacts", "material-pdfs", "work");
        public string PuppeteerCachePath => Path.Combine(root, "artifacts", "puppeteer");
        public string NodeModulesPath => Path.Combine(root, "node_modules");
        public string PuppeteerConfigPath => Path.Combine(root, "puppeteer-config.json");
        public string PackageLockPath => Path.Combine(root, "package-lock.json");
    }

    private sealed class RealPandocFakeTectonicRunner(string pandocPath) : IProcessRunner
    {
        public List<(string Executable, string[] Args)> Invocations { get; } = new();
        public List<string> GeneratedTexContents { get; } = new();

        public async Task<ProcessResult> RunAsync(
            string executable,
            string[] args,
            string? workingDirectory = null,
            Dictionary<string, string?>? environmentVariables = null,
            int timeoutMs = 180_000,
            CancellationToken ct = default)
        {
            Invocations.Add((executable, args));

            if (string.Equals(executable, pandocPath, StringComparison.Ordinal))
            {
                var start = new ProcessStartInfo(executable)
                {
                    WorkingDirectory = workingDirectory ?? "",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                foreach (var arg in args)
                    start.ArgumentList.Add(arg);

                using var process = Process.Start(start)
                    ?? throw new InvalidOperationException("Failed to start Pandoc");
                var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
                var stderrTask = process.StandardError.ReadToEndAsync(ct);
                await Task.WhenAll(stdoutTask, stderrTask);
                await process.WaitForExitAsync(ct);
                var stdout = await stdoutTask;
                var stderr = await stderrTask;

                var outIdx = Array.IndexOf(args, "--output");
                if (outIdx >= 0 && outIdx + 1 < args.Length && File.Exists(args[outIdx + 1]))
                    GeneratedTexContents.Add(await File.ReadAllTextAsync(args[outIdx + 1], ct));

                return new ProcessResult { ExitCode = process.ExitCode, StdOut = stdout, StdErr = stderr, TimedOut = false };
            }

            // Fake Tectonic: write a valid minimal PDF header to the requested output directory.
            var outdirIdx = Array.IndexOf(args, "--outdir");
            if (outdirIdx >= 0 && outdirIdx + 1 < args.Length)
            {
                var pdfPath = Path.Combine(args[outdirIdx + 1], "document.pdf");
                await File.WriteAllTextAsync(pdfPath, "%PDF-1.4\n%%EOF\n", ct);
            }
            return new ProcessResult { ExitCode = 0, StdOut = "", StdErr = "", TimedOut = false };
        }
    }
}
