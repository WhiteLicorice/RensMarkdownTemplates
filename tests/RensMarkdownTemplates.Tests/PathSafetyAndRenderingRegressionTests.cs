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
/// Regression tests for media path safety, code span scanning, wide-table headings, and toolchain locking.
/// </summary>
public class PathSafetyAndRenderingRegressionTests
{
    // --- Finding 1: Path traversal & Windows drive-letter bypass in ResolveMediaPaths ---

    [Theory]
    [InlineData("/../../../../etc/passwd")]
    [InlineData("../../../../etc/passwd")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData("//server/share/image.png")]
    [InlineData(@"\\server\share\image.png")]
    public async Task Generator_TraversalDriveLetterAndUncMediaPaths_AreNotResolvedStagedOrHashed(string imageRef)
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            $"---\ntitle: Traversal Guard\npublished: 2026-03-01\n---\n\n![x]({imageRef})\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var logger = new CollectingLogger();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(logger);

        Assert.Equal(PdfGenerationStatus.Failed, manifest.GetResult("lesson")?.Status);
        Assert.Contains(logger.Warnings, w => w.Contains(imageRef));
        Assert.Empty(runner.Invocations);
        Assert.Empty(runner.MarkdownInputs);
    }

    [Fact]
    public async Task Generator_RootRelativeTraversalIntoContentRootOutsideWwwroot_IsRejected()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        Directory.CreateDirectory(Path.Combine(tempDir.Path, "wwwroot"));
        // File exists inside _contentRoot, but outside wwwroot. Leading '/' must stay inside wwwroot.
        await File.WriteAllBytesAsync(Path.Combine(tempDir.Path, "secret.png"), [0x89, 0x50, 0x4E, 0x47]);

        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: Wwwroot Containment\npublished: 2026-03-01\n---\n\n![x](/../secret.png)\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var logger = new CollectingLogger();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(logger);

        Assert.Equal(PdfGenerationStatus.Failed, manifest.GetResult("lesson")?.Status);
        Assert.Contains(logger.Warnings, w => w.Contains("/../secret.png"));
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task Generator_RelativeTraversalOutsideContentRoot_IsRejectedEvenWhenTargetExists()
    {
        using var parentDir = new TempDirectory();
        var contentRoot = Path.Combine(parentDir.Path, "site");
        await WriteMinimalPipelineAsync(contentRoot);
        // Real file exists outside _contentRoot in a sibling directory.
        await File.WriteAllBytesAsync(Path.Combine(parentDir.Path, "outside.png"), [0x89, 0x50, 0x4E, 0x47]);

        var materials = Path.Combine(contentRoot, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: ContentRoot Containment\npublished: 2026-03-01\n---\n\n![x](../../../outside.png)\n");

        var toolchain = new RecordingToolchainProvider(contentRoot);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var logger = new CollectingLogger();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, contentRoot);

        await generator.RunAsync(logger);

        Assert.Equal(PdfGenerationStatus.Failed, manifest.GetResult("lesson")?.Status);
        Assert.Contains(logger.Warnings, w => w.Contains("../../../outside.png"));
        Assert.Empty(runner.Invocations);
    }

    // --- Finding 2: Inline code spans in pdf.variables.* are not double-escaped ---

    [Fact]
    public async Task BuildSanitizedPdfVariablesMetadataYaml_InlineCodeSpans_NotDoubleEscapedInPandoc()
    {
        var raw = """
            ---
            title: Inline Code Vars
            published: 2026-03-01
            pdf:
              variables:
                venue: "Use `foo_bar` & `baz%`"
                documentType: "Lab & Quiz #1 (100%)"
                omitLicense: true
            ---
            Body text
            """;

        var src = MakeMaterialSource(raw);
        var generator = new PdfGeneratorService(
            new MockToolchainProvider("."),
            new RecordingPdfProcessRunner(),
            new NoOpMermaidRenderer(),
            new PdfCacheService(new MockToolchainProvider(".")),
            new PdfGenerationManifest(),
            ".");

        var metadataYaml = PdfGeneratorService.BuildSanitizedPdfVariablesMetadataYaml(src.RawMarkdown[..src.BodyStart]);
        Assert.NotNull(metadataYaml);
        Assert.Contains(@"Use `foo_bar` \& `baz%`", metadataYaml);
        Assert.Contains(@"Lab \& Quiz \#1 (100\%)", metadataYaml);
        Assert.Contains("omitLicense: true", metadataYaml);

        var body = generator.BuildAugmentedBody(src, new Dictionary<string, string>(), new CollectingLogger());

        var pandoc = await ResolvePandocAsync();
        using var tempDir = new TempDirectory();
        var mdPath = Path.Combine(tempDir.Path, "doc.md");
        var metadataPath = Path.Combine(tempDir.Path, "metadata.yaml");
        var texPath = Path.Combine(tempDir.Path, "doc.tex");
        await File.WriteAllTextAsync(mdPath, body);
        await File.WriteAllTextAsync(metadataPath, metadataYaml);

        var tmplDir = Path.Combine(RepositoryRoot(), "templates", "default");
        var (exitCode, stderr) = await RunPandocTemplateAsync(pandoc, mdPath, texPath, tmplDir, metadataPath);

        Assert.True(exitCode == 0, stderr);
        Assert.True(File.Exists(texPath), stderr);
        var tex = await File.ReadAllTextAsync(texPath);
        Assert.Contains(@"\texttt{foo\_bar} \& \texttt{baz\%}", tex);
        Assert.DoesNotContain(@"\textbackslash{}\_", tex);
        Assert.DoesNotContain(@"\textbackslash{}\%", tex);
        Assert.Contains(@"Lab \& Quiz \#1 (100\%)", tex);
        Assert.DoesNotContain(@"\section*{License}", tex);
    }

    // --- Finding 3: CommonMark fence scanner & backtick-run-aware inline code scanner ---

    [Fact]
    public async Task Generator_TripleBacktickInlineCodeOnOwnLine_DoesNotSwallowFollowingImage()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        Directory.CreateDirectory(Path.Combine(materials, "media"));
        await File.WriteAllBytesAsync(Path.Combine(materials, "media", "fig.png"), [0x89, 0x50, 0x4E, 0x47]);

        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            """
            ---
            title: Triple Inline
            published: 2026-03-01
            ---

            ```inline```

            ![Shot](media/fig.png)
            """);

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("lesson")?.Status);
        var markdown = Assert.Single(runner.MarkdownInputs);
        Assert.Contains("```inline```", markdown);
        Assert.Matches(@"!\[Shot\]\(media/[0-9a-f]{8}-fig\.png\)", markdown);
    }

    [Fact]
    public async Task Generator_FourBacktickCloserClosesThreeBacktickFence_FollowingImageStaged()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        Directory.CreateDirectory(Path.Combine(materials, "media"));
        await File.WriteAllBytesAsync(Path.Combine(materials, "media", "real.png"), [0x89, 0x50, 0x4E, 0x47]);

        var body =
            "---\ntitle: Four Tick Closer\npublished: 2026-03-01\n---\n\n" +
            "```markdown\n" +
            "![Fake](media/missing.png)\n" +
            "````\n\n" +
            "![Real](media/real.png)\n";
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"), body);

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("lesson")?.Status);
        var markdown = Assert.Single(runner.MarkdownInputs);
        Assert.Contains("![Fake](media/missing.png)", markdown);
        Assert.Matches(@"!\[Real\]\(media/[0-9a-f]{8}-real\.png\)", markdown);
    }

    [Fact]
    public async Task Generator_MultiBacktickInlineCodeSpan_SkippedInResolveAndStageMedia()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        Directory.CreateDirectory(Path.Combine(materials, "media"));
        await File.WriteAllBytesAsync(Path.Combine(materials, "media", "fig.png"), [0x89, 0x50, 0x4E, 0x47]);

        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            """
            ---
            title: Multi Backtick Inline
            published: 2026-03-01
            ---

            Literal example: ``![Shot](media/fig.png)`` and missing: ``![Missing](media/nope.png)``

            Real image: ![Shot](media/fig.png)
            """);

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("lesson")?.Status);
        var markdown = Assert.Single(runner.MarkdownInputs);
        Assert.Contains("``![Shot](media/fig.png)``", markdown);
        Assert.Contains("``![Missing](media/nope.png)``", markdown);
        Assert.Matches(@"Real image: !\[Shot\]\(media/[0-9a-f]{8}-fig\.png\)", markdown);
    }

    // --- Finding 4: wide-table.lua study-schedule heading preservation & AST fallback ---

    [Fact]
    public async Task WideTableLua_HeadlessSixColumnTableWithHeading_PreservesHeadingAndTable()
    {
        var pandoc = await ResolvePandocAsync();
        using var tempDir = new TempDirectory();
        var mdPath = Path.Combine(tempDir.Path, "headless-heading.md");
        var texPath = Path.Combine(tempDir.Path, "headless-heading.tex");

        await File.WriteAllTextAsync(mdPath, """
            ::: {.study-schedule}
            ## Headless Schedule

            <table>
            <tbody>
            <tr><td>C1</td><td>C2</td><td>C3</td><td>C4</td><td>C5</td><td>C6</td></tr>
            </tbody>
            </table>
            :::
            """);

        var tmplDir = Path.Combine(RepositoryRoot(), "templates", "default");
        var (exitCode, stderr) = await RunPandocTemplateAsync(pandoc, mdPath, texPath, tmplDir);

        Assert.True(exitCode == 0, stderr);
        var tex = await File.ReadAllTextAsync(texPath);
        Assert.Contains("Headless Schedule", tex);
        Assert.Contains("C1", tex);
        Assert.Contains("C6", tex);
    }

    [Fact]
    public async Task WideTableLua_FourColumnTableWithHeading_PreservesHeadingAndAst()
    {
        var pandoc = await ResolvePandocAsync();
        using var tempDir = new TempDirectory();
        var mdPath = Path.Combine(tempDir.Path, "four-col-heading.md");
        var texPath = Path.Combine(tempDir.Path, "four-col-heading.tex");

        await File.WriteAllTextAsync(mdPath, """
            ::: {.study-schedule}
            ## Compact Grading Breakdown

            | Component | Weight | Due | Notes |
            |---|---|---|---|
            | Lab | 40% | Week 4 | `int x = 1;` |
            :::
            """);

        var tmplDir = Path.Combine(RepositoryRoot(), "templates", "default");
        var (exitCode, stderr) = await RunPandocTemplateAsync(pandoc, mdPath, texPath, tmplDir);

        Assert.True(exitCode == 0, stderr);
        var tex = await File.ReadAllTextAsync(texPath);
        Assert.Contains("Compact Grading Breakdown", tex);
        Assert.Contains("Component", tex);
        Assert.Contains("40\\%", tex);
    }

    [Fact]
    public async Task WideTableLua_TablelessStudyScheduleDivWithHeading_PreservesHeading()
    {
        var pandoc = await ResolvePandocAsync();
        using var tempDir = new TempDirectory();
        var mdPath = Path.Combine(tempDir.Path, "tableless-heading.md");
        var texPath = Path.Combine(tempDir.Path, "tableless-heading.tex");

        await File.WriteAllTextAsync(mdPath, """
            ::: {.study-schedule}
            ## Heading Without Table

            Schedule to be announced.
            :::
            """);

        var tmplDir = Path.Combine(RepositoryRoot(), "templates", "default");
        var (exitCode, stderr) = await RunPandocTemplateAsync(pandoc, mdPath, texPath, tmplDir);

        Assert.True(exitCode == 0, stderr);
        var tex = await File.ReadAllTextAsync(texPath);
        var headingIdx = tex.IndexOf("Heading Without Table", StringComparison.Ordinal);
        var bodyIdx = tex.IndexOf("Schedule to be announced.", StringComparison.Ordinal);
        Assert.True(headingIdx >= 0, "Expected heading to be preserved in LaTeX output");
        Assert.True(bodyIdx > headingIdx, "Expected heading to appear before following paragraph");
    }

    // --- Finding 5: Cross-process lock file & non-deletion of installed versionDir ---

    [Fact]
    public async Task ToolchainProvider_CrossProcessLockFile_WaitsAndReusesInstalledExecutable()
    {
        using var tempDir = new TempDirectory();
        var artifactsDir = Path.Combine(tempDir.Path, "artifacts");
        var stagingRoot = Path.Combine(artifactsDir, "pdf-toolchain", "pandoc", "1.0.0");
        var versionDir = Path.Combine(stagingRoot, "linux-x64");
        var exePath = Path.Combine(versionDir, "bin", "mytool");
        Directory.CreateDirectory(stagingRoot);

        var lockFilePath = ToolchainProvider.GetLockFilePath(artifactsDir, "pandoc", "1.0.0", "linux-x64");
        Directory.CreateDirectory(Path.GetDirectoryName(lockFilePath)!);
        var downloadCount = 0;
        var (zipBytes, sha256) = CreateToolZip("bin/mytool", "downloaded-content");
        var handler = new FakeHttpMessageHandler(() =>
        {
            Interlocked.Increment(ref downloadCount);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes)
            });
        });

        var options = new PdfGeneratorOptions
        {
            ContentRoot = tempDir.Path,
            PipelineRoot = tempDir.Path,
            ArtifactsDirectory = artifactsDir
        };
        var info = new ToolInfo
        {
            Version = "1.0.0",
            Archives = new Dictionary<string, ToolArchive>
            {
                ["linux-x64"] = new ToolArchive
                {
                    Url = "https://example.test/mytool.zip",
                    Sha256 = sha256,
                    ExecutablePath = "bin/mytool"
                }
            }
        };

        var provider = new ToolchainProvider(options, () => new HttpClient(handler, disposeHandler: false));

        // Simulate another process holding the cross-process lock while installing versionDir.
        using var externalLock = new FileStream(
            lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var bootstrapTask = provider.BootstrapToolAsync("pandoc", info, "linux-x64",
            NullLogger.Instance, CancellationToken.None);

        // Give BootstrapToolAsync time to reach the lock and confirm it blocks while lock is held.
        await Task.Delay(150);
        Assert.False(bootstrapTask.IsCompleted);

        // External process finishes installing exePath and writes a sibling marker file.
        Directory.CreateDirectory(Path.GetDirectoryName(exePath)!);
        await File.WriteAllTextAsync(exePath, "installed-by-other-process");
        var markerPath = Path.Combine(versionDir, "installed.marker");
        await File.WriteAllTextAsync(markerPath, "keep-me");
        externalLock.Dispose();

        var ok = await bootstrapTask;

        Assert.True(ok);
        Assert.Equal(0, downloadCount);
        Assert.Equal(Path.GetFullPath(exePath), provider.PandocPath);
        Assert.True(File.Exists(markerPath));
        Assert.Equal("installed-by-other-process", await File.ReadAllTextAsync(exePath));
    }

    [Fact]
    public async Task ToolchainProvider_AlreadyInstalledDuringDownload_NeverDeletesVersionDir()
    {
        using var tempDir = new TempDirectory();
        var artifactsDir = Path.Combine(tempDir.Path, "artifacts");
        var stagingRoot = Path.Combine(artifactsDir, "pdf-toolchain", "pandoc", "1.0.1");
        var versionDir = Path.Combine(stagingRoot, "linux-x64");
        var exePath = Path.Combine(versionDir, "bin", "mytool");
        var markerPath = Path.Combine(versionDir, "preserve.marker");

        var (zipBytes, sha256) = CreateToolZip("bin/mytool", "downloaded-binary");
        var handler = new FakeHttpMessageHandler(async () =>
        {
            // Simulate exePath appearing before the final Directory.Move.
            Directory.CreateDirectory(Path.GetDirectoryName(exePath)!);
            await File.WriteAllTextAsync(exePath, "pre-existing-binary");
            await File.WriteAllTextAsync(markerPath, "do-not-delete");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes)
            };
        });

        var options = new PdfGeneratorOptions
        {
            ContentRoot = tempDir.Path,
            PipelineRoot = tempDir.Path,
            ArtifactsDirectory = artifactsDir
        };
        var info = new ToolInfo
        {
            Version = "1.0.1",
            Archives = new Dictionary<string, ToolArchive>
            {
                ["linux-x64"] = new ToolArchive
                {
                    Url = "https://example.test/mytool.zip",
                    Sha256 = sha256,
                    ExecutablePath = "bin/mytool"
                }
            }
        };

        var provider = new ToolchainProvider(options, () => new HttpClient(handler, disposeHandler: false));
        var ok = await provider.BootstrapToolAsync("pandoc", info, "linux-x64",
            NullLogger.Instance, CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(Path.GetFullPath(exePath), provider.PandocPath);
        Assert.True(File.Exists(markerPath));
        Assert.Equal("pre-existing-binary", await File.ReadAllTextAsync(exePath));
        Assert.Empty(Directory.GetDirectories(stagingRoot, "*.tmp.*"));
    }

    // --- Finding 6: Humanifier CLI log string checks ---

    [Fact]
    public async Task Generator_DuplicateDiagramKeyAndEmptyStep_EmitCleanLogStrings()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");

        await File.WriteAllTextAsync(Path.Combine(materials, "dup.md"), """
            ---
            title: Duplicate Diagram
            published: 2026-03-01
            diagrams:
              - key: flow
                title: First Flow
                steps:
                  - title: Step 1
                    mermaid: "flowchart LR\n  A --> B"
              - key: flow
                title: Second Flow
                steps:
                  - title: Step 1
                    mermaid: "flowchart LR\n  C --> D"
            ---

            <!-- diagram: flow -->
            """);

        await File.WriteAllTextAsync(Path.Combine(materials, "empty.md"), """
            ---
            title: Empty Step
            published: 2026-03-01
            diagrams:
              - key: broken
                title: Broken Flow
                steps:
                  - title: Step 1
                    mermaid: ""
            ---

            <!-- diagram: broken -->
            """);

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var logger = new CollectingLogger();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(logger);

        Assert.Contains(logger.Warnings, w =>
            w.Contains("Duplicate diagram key 'flow' in dup. First declaration wins."));
        Assert.DoesNotContain(logger.Warnings, w => w.Contains("; first declaration wins"));

        Assert.Contains(logger.Warnings, w =>
            w.Contains("Empty Mermaid step 'Step 1' in empty. Failing document."));
        Assert.DoesNotContain(logger.Warnings, w => w.Contains("— failing doc"));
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

    private static MaterialSource MakeMaterialSource(string raw)
    {
        var deser = new YamlDotNet.Serialization.DeserializerBuilder()
            .WithNamingConvention(YamlDotNet.Serialization.NamingConventions.CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        var (fm, bodyStart) = PdfGeneratorService.ParseFrontMatter<MarkdownFrontMatter>(raw, deser);
        return new MaterialSource
        {
            RouteUrl = "test-material",
            Slug = "test-material",
            SourcePath = "",
            RawMarkdown = raw,
            FrontMatter = fm ?? new MarkdownFrontMatter(),
            BodyStart = bodyStart
        };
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

    private static async Task<(int ExitCode, string StdErr)> RunPandocTemplateAsync(
        string pandocPath, string mdPath, string texPath, string tmplDir, string? metadataPath = null)
    {
        var args = new List<string>
        {
            "--from", "markdown-yaml_metadata_block+lists_without_preceding_blankline",
            "--to", "latex",
            "--template", Path.Combine(tmplDir, "template.latex"),
            "--output", texPath,
            "--standalone",
            "--lua-filter", Path.Combine(tmplDir, "code-block.lua"),
            "--lua-filter", Path.Combine(tmplDir, "page-break.lua"),
            "--lua-filter", Path.Combine(tmplDir, "wide-table.lua"),
            "-MtemplateAssets=template-assets"
        };
        if (metadataPath is not null)
        {
            args.Add("--metadata-file");
            args.Add(metadataPath);
        }
        args.Add(mdPath);

        var start = new ProcessStartInfo(pandocPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Failed to start Pandoc");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(stdoutTask, stderrTask);
        await process.WaitForExitAsync();
        return (process.ExitCode, await stderrTask);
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
}
