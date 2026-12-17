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
/// Regression tests for media path resolution, concurrent generation, template edge cases, and CLI parsing.
/// </summary>
public class MediaPathAndConcurrencyRegressionTests
{
    // --- Finding 1: Root-relative /... media paths & Windows backslash normalization ---

    [Fact]
    public async Task Generator_RootRelativeImagePath_ResolvesAgainstWwwrootOnLinux()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var wwwImages = Path.Combine(tempDir.Path, "wwwroot", "images");
        Directory.CreateDirectory(wwwImages);
        await File.WriteAllBytesAsync(Path.Combine(wwwImages, "foo.png"), [0x89, 0x50, 0x4E, 0x47]);

        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: Root Relative\npublished: 2026-03-01\n---\n\n![Foo](/images/foo.png)\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("lesson")?.Status);
        var markdown = Assert.Single(runner.MarkdownInputs);
        Assert.DoesNotContain("](/images/foo.png)", markdown);
        Assert.Matches(@"\]\(media/[0-9a-f]{8}-foo\.png\)", markdown);
    }

    [Fact]
    public async Task Generator_BackslashRelativeImagePath_ResolvesCleanly()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        Directory.CreateDirectory(Path.Combine(materials, "media"));
        await File.WriteAllBytesAsync(Path.Combine(materials, "media", "fig.png"), [0x89, 0x50, 0x4E, 0x47]);

        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: Backslash Path\npublished: 2026-03-01\n---\n\n![Fig](media\\fig.png)\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("lesson")?.Status);
        var markdown = Assert.Single(runner.MarkdownInputs);
        Assert.DoesNotContain("](media\\fig.png)", markdown);
        Assert.Matches(@"\]\(media/[0-9a-f]{8}-fig\.png\)", markdown);
    }

    [Theory]
    [InlineData("https://example.com/remote.png")]
    [InlineData("file:///etc/passwd")]
    public async Task Generator_RemoteAndFileUriImages_RemainUnresolved(string imageRef)
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            $"---\ntitle: Remote\npublished: 2026-03-01\n---\n\n![Img]({imageRef})\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var logger = new CollectingLogger();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(logger);

        Assert.Equal(PdfGenerationStatus.Failed, manifest.GetResult("lesson")?.Status);
        Assert.Contains(logger.Warnings, w => w.Contains(imageRef));
    }

    // --- Finding 2: Concurrent run collisions ---

    [Fact]
    public async Task PdfCacheService_ConcurrentRecordAndTryHit_DoesNotCollideOrLeakTmpFiles()
    {
        using var tempDir = new TempDirectory();
        var toolchain = new MockToolchainProvider(tempDir.Path);
        var cache = new PdfCacheService(toolchain);

        const string slug = "concurrent-doc";
        const string fp = "abcdef0123456789abcdef0123456789abcdef01";
        var outputName = $"{slug}.{fp[..12]}.pdf";
        Directory.CreateDirectory(toolchain.OutputDirectory);
        await File.WriteAllTextAsync(Path.Combine(toolchain.OutputDirectory, outputName), "%PDF-1.7\n");

        var tasks = Enumerable.Range(0, 24).Select(async i =>
        {
            if (i % 2 == 0)
            {
                await cache.RecordAsync(slug, fp, outputName, NullLogger.Instance);
            }
            else
            {
                await cache.TryHitAsync(slug, fp, NullLogger.Instance);
            }
        });

        await Task.WhenAll(tasks);

        var (hit, cachedUrl) = await cache.TryHitAsync(slug, fp, NullLogger.Instance);
        Assert.True(hit);
        Assert.Equal(outputName, cachedUrl);
        Assert.Empty(Directory.GetFiles(toolchain.CacheStateDirectory, "*.tmp"));
    }

    [Fact]
    public async Task Generator_ConcurrentRunsOnSameDocument_UseDistinctWorkDirectories()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: Concurrent\npublished: 2026-03-01\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner1 = new RecordingPdfProcessRunner();
        var runner2 = new RecordingPdfProcessRunner();
        var alwaysMissCache = new AlwaysMissPdfCacheService();
        var manifest1 = new PdfGenerationManifest();
        var manifest2 = new PdfGenerationManifest();

        var gen1 = new PdfGeneratorService(toolchain, runner1, new NoOpMermaidRenderer(),
            alwaysMissCache, manifest1, tempDir.Path);
        var gen2 = new PdfGeneratorService(toolchain, runner2, new NoOpMermaidRenderer(),
            alwaysMissCache, manifest2, tempDir.Path);

        await Task.WhenAll(gen1.RunAsync(NullLogger.Instance), gen2.RunAsync(NullLogger.Instance));

        Assert.Equal(PdfGenerationStatus.Generated, manifest1.GetResult("lesson")?.Status);
        Assert.Equal(PdfGenerationStatus.Generated, manifest2.GetResult("lesson")?.Status);

        var pandoc1 = Assert.Single(runner1.Invocations, c => c.Executable == toolchain.PandocPath);
        var pandoc2 = Assert.Single(runner2.Invocations, c => c.Executable == toolchain.PandocPath);
        var out1 = pandoc1.Args[Array.IndexOf(pandoc1.Args, "--output") + 1];
        var out2 = pandoc2.Args[Array.IndexOf(pandoc2.Args, "--output") + 1];

        Assert.NotEqual(Path.GetDirectoryName(out1), Path.GetDirectoryName(out2));
    }

    [Fact]
    public async Task ToolchainProvider_ConcurrentColdBootstrap_SerializesAndDownloadsOnce()
    {
        using var tempDir = new TempDirectory();
        var (zipBytes, sha256) = CreateToolZip("bin/mytool", "fake-binary-content");
        var downloadCount = 0;

        var handler = new FakeHttpMessageHandler(async () =>
        {
            Interlocked.Increment(ref downloadCount);
            await Task.Delay(50);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes)
            };
        });

        var options = new PdfGeneratorOptions
        {
            ContentRoot = tempDir.Path,
            PipelineRoot = tempDir.Path,
            ArtifactsDirectory = Path.Combine(tempDir.Path, "artifacts")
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

        var providers = Enumerable.Range(0, 6)
            .Select(_ => new ToolchainProvider(options, () => new HttpClient(handler, disposeHandler: false)))
            .ToArray();

        var results = await Task.WhenAll(providers.Select(p =>
            p.BootstrapToolAsync("pandoc", info, "linux-x64", NullLogger.Instance, CancellationToken.None)));

        Assert.All(results, Assert.True);
        Assert.Equal(1, downloadCount);
        Assert.All(providers, p => Assert.NotNull(p.PandocPath));

        var stagingRoot = Path.Combine(options.ArtifactsDirectory, "pdf-toolchain", "pandoc", "1.0.0");
        Assert.Empty(Directory.GetFiles(stagingRoot, "*.partial"));
        Assert.Empty(Directory.GetFiles(stagingRoot, "*.zip"));
        Assert.Empty(Directory.GetDirectories(stagingRoot, "*.tmp.*"));
    }

    // --- Finding 3: Code blocks inside <!-- landscape-start --> preserve $highlighting-macros$ ---

    [Fact]
    public async Task WideTableLua_CodeBlockOnlyInsideLandscape_PreservesHighlightingMacros()
    {
        var pandoc = await ResolvePandocAsync();
        using var tempDir = new TempDirectory();

        var mdPath = Path.Combine(tempDir.Path, "doc.md");
        var texPath = Path.Combine(tempDir.Path, "doc.tex");
        await File.WriteAllTextAsync(mdPath, """
            <!-- landscape-start -->

            ```csharp
            public class Demo { public int Value => 42; }
            ```

            <!-- landscape-end -->
            """);

        var tmplDir = Path.Combine(RepositoryRoot(), "templates", "default");
        var (exitCode, stderr) = await RunPandocTemplateAsync(pandoc, mdPath, texPath, tmplDir);

        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(texPath), stderr);
        var tex = await File.ReadAllTextAsync(texPath);
        Assert.Contains("\\SyllabusLandscapeBegin", tex);
        Assert.Contains("\\SyllabusLandscapeEnd", tex);
        Assert.Contains("\\begin{Highlighting}", tex);
        Assert.Contains("\\newcommand{\\KeywordTok}", tex);
    }

    // --- Finding 4: Angle-bracketed spaced image paths & StageMedia skips code spans ---

    [Fact]
    public async Task Generator_AngleBracketedSpacedImagePath_ResolvesAndStages()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllBytesAsync(Path.Combine(materials, "my figure #1.final.png"),
            [0x89, 0x50, 0x4E, 0x47]);
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: Spaced Image\npublished: 2026-03-01\n---\n\n![Shot](<my figure #1.final.png>)\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("lesson")?.Status);
        var markdown = Assert.Single(runner.MarkdownInputs);
        Assert.DoesNotContain("my figure #1.final.png", markdown);
        Assert.Matches(@"!\[Shot\]\(<media/[0-9a-f]{8}-my-figure--1-final\.png>\)", markdown);
    }

    [Fact]
    public void StageMedia_DoesNotRewriteImageSyntaxInsideFencedOrInlineCode()
    {
        using var tempDir = new TempDirectory();
        var mediaDir = Path.Combine(tempDir.Path, "media");
        Directory.CreateDirectory(mediaDir);
        var image = Path.Combine(mediaDir, "figure-1.png");
        File.WriteAllBytes(image, [0x89, 0x50, 0x4E, 0x47]);
        var workDir = Path.Combine(tempDir.Path, "work");
        Directory.CreateDirectory(workDir);

        var src = MakeMaterialSource("---\ntitle: Test\npublished: 2026-01-01\n---\nBody");
        src.MediaPaths.Add(new MediaAsset("media/figure-1.png", image));

        var markdown = """
            Real image: ![Shot](media/figure-1.png)

            Inline markdown: `![Shot](media/figure-1.png)` and html: `<img src="media/figure-1.png">`

            ```markdown
            ![Shot](media/figure-1.png)
            <img src="media/figure-1.png">
            ```

            ~~~html
            <img src="media/figure-1.png">
            ~~~
            """;

        var generator = new PdfGeneratorService(
            new MockToolchainProvider("."),
            new RecordingPdfProcessRunner(),
            new NoOpMermaidRenderer(),
            new PdfCacheService(new MockToolchainProvider(".")),
            new PdfGenerationManifest(),
            ".");

        var result = generator.StageMedia(src, workDir, markdown, new CollectingLogger());
        var staged = Path.GetFileName(Directory.GetFiles(Path.Combine(workDir, "media")).Single());

        Assert.Contains($"Real image: ![Shot](media/{staged})", result);
        Assert.Contains("`![Shot](media/figure-1.png)`", result);
        Assert.Contains("`<img src=\"media/figure-1.png\">`", result);
        Assert.Contains("```markdown\n![Shot](media/figure-1.png)\n<img src=\"media/figure-1.png\">\n```",
            result.Replace("\r\n", "\n"));
        Assert.Contains("~~~html\n<img src=\"media/figure-1.png\">\n~~~",
            result.Replace("\r\n", "\n"));
    }

    // --- Finding 5: Dead -Mpdf.variables.* loop removed & YAML pdf.variables.* escaping ---

    [Fact]
    public async Task Generator_DoesNotPassDeadDottedPdfVariablesMetaArgs()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: Vars\npublished: 2026-03-01\npdf:\n  variables:\n    courseCode: FIXTURE 101\n    omitLicense: true\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), new PdfGenerationManifest(), tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        var pandoc = Assert.Single(runner.Invocations, c => c.Executable == toolchain.PandocPath);
        Assert.DoesNotContain(pandoc.Args, arg => arg.StartsWith("-Mpdf.variables.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildSanitizedPdfVariablesMetadataYaml_EscapesLatexSpecials_WhilePreservingBooleans()
    {
        var raw = """
            ---
            title: Escaping Test
            published: 2026-03-01
            pdf:
              variables:
                documentType: 'Lab & Quiz #1 (100%)'
                courseCode: 'FIXTURE_101 $x$ \foo {A} ~ ^'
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
        Assert.Contains(@"Lab \& Quiz \#1 (100\%)", metadataYaml);
        Assert.Contains(@"FIXTURE\_101 \$x\$ \textbackslash{}foo \{A\} \textasciitilde{} \textasciicircum{}", metadataYaml);
        Assert.Contains("omitLicense: true", metadataYaml);

        var body = generator.BuildAugmentedBody(src, new Dictionary<string, string>(), new CollectingLogger());

        // Verify real Pandoc renders escaped LaTeX and honors omitLicense: true via --metadata-file
        var pandoc = await ResolvePandocAsync();
        using var tempDir = new TempDirectory();
        var mdPath = Path.Combine(tempDir.Path, "doc.md");
        var metadataPath = Path.Combine(tempDir.Path, "metadata.yaml");
        var texPath = Path.Combine(tempDir.Path, "doc.tex");
        await File.WriteAllTextAsync(mdPath, body);
        await File.WriteAllTextAsync(metadataPath, metadataYaml);

        var tmplDir = Path.Combine(RepositoryRoot(), "templates", "default");
        var (exitCode, stderr) = await RunPandocTemplateAsync(pandoc, mdPath, texPath, tmplDir, metadataPath);

        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(texPath), stderr);
        var tex = await File.ReadAllTextAsync(texPath);
        Assert.Contains(@"Lab \& Quiz \#1 (100\%)", tex);
        Assert.Contains(@"\textbackslash{}foo", tex);
        Assert.DoesNotContain(@"\section*{License}", tex);
    }

    // --- Finding 6: Headless 6- or 7-column table inside ::: {.study-schedule} ---

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    public async Task WideTableLua_HeadlessStudyScheduleTable_DoesNotCrash(int columns)
    {
        var pandoc = await ResolvePandocAsync();
        using var tempDir = new TempDirectory();

        var cells = string.Join("", Enumerable.Range(1, columns).Select(i => $"<td>C{i}</td>"));
        var mdPath = Path.Combine(tempDir.Path, "headless.md");
        var texPath = Path.Combine(tempDir.Path, "headless.tex");
        await File.WriteAllTextAsync(mdPath, $$"""
            ::: {.study-schedule}
            <table>
            <tbody>
            <tr>{{cells}}</tr>
            </tbody>
            </table>
            :::
            """);

        var tmplDir = Path.Combine(RepositoryRoot(), "templates", "default");
        var (exitCode, stderr) = await RunPandocTemplateAsync(pandoc, mdPath, texPath, tmplDir);

        Assert.True(exitCode == 0, $"Pandoc failed on headless {columns}-col table: {stderr}");
        Assert.True(File.Exists(texPath));
        var tex = await File.ReadAllTextAsync(texPath);
        Assert.Contains("C1", tex);
        Assert.Contains($"C{columns}", tex);
    }

    // --- Finding 7: Temp-dir cleanup on error paths & case-insensitive --force flag ---

    [Fact]
    public async Task ToolchainProvider_MissingExpectedExecutable_CleansUpTempDirAndArchives()
    {
        using var tempDir = new TempDirectory();
        var (zipBytes, sha256) = CreateToolZip("bin/wrong-name", "not-the-expected-exe");

        var handler = new FakeHttpMessageHandler(() => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes)
            }));

        var options = new PdfGeneratorOptions
        {
            ContentRoot = tempDir.Path,
            PipelineRoot = tempDir.Path,
            ArtifactsDirectory = Path.Combine(tempDir.Path, "artifacts")
        };

        var info = new ToolInfo
        {
            Version = "1.0.0",
            Archives = new Dictionary<string, ToolArchive>
            {
                ["linux-x64"] = new ToolArchive
                {
                    Url = "https://example.test/broken.zip",
                    Sha256 = sha256,
                    ExecutablePath = "bin/expected-tool"
                }
            }
        };

        var provider = new ToolchainProvider(options, () => new HttpClient(handler, disposeHandler: false));
        var ok = await provider.BootstrapToolAsync("pandoc", info, "linux-x64", NullLogger.Instance, CancellationToken.None);

        Assert.False(ok);
        var stagingRoot = Path.Combine(options.ArtifactsDirectory, "pdf-toolchain", "pandoc", "1.0.0");
        Assert.Empty(Directory.GetFiles(stagingRoot));
        Assert.Empty(Directory.GetDirectories(stagingRoot));
    }

    [Theory]
    [InlineData("--force")]
    [InlineData("--Force")]
    [InlineData("--FORCE")]
    public void CliParseArguments_ForceFlag_IsCaseInsensitive(string forceFlag)
    {
        var parsed = Program.ParseArguments(["--input", "doc.md", forceFlag, "--output", "doc.pdf"]);

        Assert.Equal("doc.md", parsed["input"]);
        Assert.Equal("doc.pdf", parsed["output"]);
        Assert.True(parsed.ContainsKey("force"));
        Assert.Equal("true", parsed["force"]);
    }

    [Fact]
    public void CliParseArguments_InvalidInputs_ThrowArgumentException()
    {
        Assert.Throws<ArgumentException>(() => Program.ParseArguments(["positional"]));
        Assert.Throws<ArgumentException>(() => Program.ParseArguments(["--input"]));
        Assert.Throws<ArgumentException>(() => Program.ParseArguments(["--unknown", "value"]));
    }

    // --- Finding 8: MarkdownFrontMatter.Published defaults to default(DateTime) ---

    [Fact]
    public void MarkdownFrontMatter_Published_DefaultsToDefaultDateTime()
    {
        var fm = new MarkdownFrontMatter();
        Assert.Equal(default, fm.Published);
    }

    [Fact]
    public async Task Generator_UndatedDocument_DoesNotPassPublishedMetadataToPandoc()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "undated.md"),
            "---\ntitle: Undated\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("undated")?.Status);
        var pandoc = Assert.Single(runner.Invocations, c => c.Executable == toolchain.PandocPath);
        Assert.DoesNotContain(pandoc.Args, arg => arg.StartsWith("-Mpublished=", StringComparison.Ordinal));
        Assert.DoesNotContain(pandoc.Args, arg => arg.StartsWith("-MpublishedFormatted=", StringComparison.Ordinal));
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

    private sealed class AlwaysMissPdfCacheService : IPdfCacheService
    {
        public Task<(bool hit, string? cachedUrl)> TryHitAsync(string slug, string fingerprint, Microsoft.Extensions.Logging.ILogger logger)
            => Task.FromResult<(bool, string?)>((false, null));
        public Task RecordAsync(string slug, string fingerprint, string generatedUrl, Microsoft.Extensions.Logging.ILogger logger)
            => Task.CompletedTask;
        public Task InvalidateAsync(string slug, Microsoft.Extensions.Logging.ILogger logger, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task PruneAsync(HashSet<string> activeSlugs, Microsoft.Extensions.Logging.ILogger logger, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class FakeHttpMessageHandler(Func<Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder();
    }
}
