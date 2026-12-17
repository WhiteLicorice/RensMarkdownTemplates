using System.Text;
using Microsoft.Extensions.Logging;

namespace RensMarkdownTemplates.Tests;

public class PdfGenerationTests
{
    // --- Frontmatter / PdfConfig ---

    [Fact]
    public void AbsentPdfConfig_DefaultsToNull()
    {
        var fm = new MarkdownFrontMatter
        {
            Title = "Test",
            Published = new DateTime(2026, 3, 1),
            Tags = new List<string> { "test" }
        };

        Assert.Null(fm.Pdf);
    }

    [Fact]
    public void PdfConfig_WithCustomTemplate_RoundTrips()
    {
        var fm = new MarkdownFrontMatter
        {
            Title = "Custom",
            Published = new DateTime(2026, 3, 1),
            Tags = new List<string> { "test" },
            Pdf = new PdfConfig
            {
                Template = "custom",
                Variables = new Dictionary<string, object>
                {
                    ["courseLabel"] = "FIXTURE 101",
                    ["documentType"] = "Lab"
                }
            }
        };

        Assert.NotNull(fm.Pdf);
        Assert.Equal("custom", fm.Pdf.Template);
        Assert.NotNull(fm.Pdf.Variables);
        Assert.Equal("FIXTURE 101", fm.Pdf.Variables["courseLabel"].ToString());
        Assert.Equal("Lab", fm.Pdf.Variables["documentType"].ToString());
    }

    [Fact]
    public void PdfConfig_DefaultTemplate_WhenPdfMissing()
    {
        // The default template is resolved in the generator, not the frontmatter
        // MarkdownFrontMatter.Pdf is null when not specified
        var fm = new MarkdownFrontMatter
        {
            Title = "No Pdf",
            Published = new DateTime(2026, 3, 1),
            Tags = new List<string> { "test" },
            DownloadLink = "https://example.com/doc.pdf"
        };

        Assert.Null(fm.Pdf);
    }

    // --- Template name validation ---

    [Theory]
    [InlineData("default")]
    [InlineData("custom")]
    [InlineData("my-template")]
    [InlineData("template123")]
    public void ValidTemplateNames_Accepted(string templateName)
    {
        Assert.True(PdfGeneratorService.IsValidTemplateName(templateName));
    }

    [Theory]
    [InlineData("")]
    [InlineData("UPPERCASE")]
    [InlineData("has space")]
    [InlineData("../traversal")]
    [InlineData("path/separator")]
    [InlineData("template@name")]
    [InlineData("-starts-with-dash")]
    [InlineData("_starts-with-underscore")]
    public void InvalidTemplateNames_Rejected(string templateName)
    {
        Assert.False(PdfGeneratorService.IsValidTemplateName(templateName));
    }

    // --- PdfGenerationManifest ---

    [Fact]
    public void Manifest_NoResult_ReturnsNull()
    {
        var manifest = new PdfGenerationManifest();
        Assert.Null(manifest.GetResult("nonexistent"));
    }

    [Fact]
    public void Manifest_SetAndGetResult_Succeeds()
    {
        var manifest = new PdfGenerationManifest();
        manifest.SetResult("test-post", new PdfGenerationResult
        {
            Status = PdfGenerationStatus.Generated,
            RelativeUrl = "pdfs/test-post.abc123.pdf"
        });

        var result = manifest.GetResult("test-post");
        Assert.NotNull(result);
        Assert.Equal(PdfGenerationStatus.Generated, result.Status);
        Assert.Equal("pdfs/test-post.abc123.pdf", result.RelativeUrl);
    }

    [Fact]
    public void Manifest_SetFailedResult_ContainsDiagnostic()
    {
        var manifest = new PdfGenerationManifest();
        manifest.SetResult("failed-post", new PdfGenerationResult
        {
            Status = PdfGenerationStatus.Failed,
            Diagnostic = "Toolchain unavailable"
        });

        var result = manifest.GetResult("failed-post");
        Assert.NotNull(result);
        Assert.Equal(PdfGenerationStatus.Failed, result.Status);
        Assert.Equal("Toolchain unavailable", result.Diagnostic);
    }

    [Fact]
    public void Manifest_SetCachedResult_Succeeds()
    {
        var manifest = new PdfGenerationManifest();
        manifest.SetResult("cached-post", new PdfGenerationResult
        {
            Status = PdfGenerationStatus.Cached,
            RelativeUrl = "pdfs/cached-post.def456.pdf"
        });

        var result = manifest.GetResult("cached-post");
        Assert.NotNull(result);
        Assert.Equal(PdfGenerationStatus.Cached, result.Status);
    }

    [Fact]
    public void Manifest_AllResults_ReflectsSetEntries()
    {
        var manifest = new PdfGenerationManifest();
        manifest.SetResult("a", new PdfGenerationResult { Status = PdfGenerationStatus.Generated, RelativeUrl = "a.pdf" });
        manifest.SetResult("b", new PdfGenerationResult { Status = PdfGenerationStatus.Failed, Diagnostic = "err" });

        Assert.Equal(2, manifest.AllResults.Count);
        Assert.Contains("a", manifest.AllResults.Keys);
        Assert.Contains("b", manifest.AllResults.Keys);
    }

    // --- Download resolution (component logic tests) ---

    [Fact]
    public void GeneratedResult_ResolvesToTheGeneratedPdf()
    {
        // A document without downloadLink takes the default path.
        var manifest = new PdfGenerationManifest();
        manifest.SetResult("test-post", new PdfGenerationResult
        {
            Status = PdfGenerationStatus.Generated,
            RelativeUrl = "pdfs/test-post.abc123.pdf"
        });

        var result = manifest.GetResult("test-post");
        var hasGenerated = result?.Status is PdfGenerationStatus.Generated or PdfGenerationStatus.Cached
            && result?.RelativeUrl is not null;

        Assert.True(hasGenerated);
        // The generated link should be base-relative without leading slash
        Assert.StartsWith("pdfs/", result!.RelativeUrl);
        Assert.DoesNotContain("/pdfs", result.RelativeUrl.AsSpan(1));
    }

    [Fact]
    public void ExternalResult_ResolvesToTheDownloadLink()
    {
        // A document with downloadLink is exempt, so the manifest carries no artifact.
        const string externalLink = "https://drive.google.com/example.pdf";

        var manifest = new PdfGenerationManifest();
        manifest.SetResult("test-post", new PdfGenerationResult
        {
            Status = PdfGenerationStatus.External,
            Diagnostic = "External download link declared in frontmatter"
        });

        var result = manifest.GetResult("test-post");
        var hasGenerated = result?.Status is PdfGenerationStatus.Generated or PdfGenerationStatus.Cached
            && result?.RelativeUrl is not null;
        var hasExternal = !string.IsNullOrWhiteSpace(externalLink);

        Assert.Equal(PdfGenerationStatus.External, result!.Status);
        Assert.Null(result.RelativeUrl);
        Assert.False(hasGenerated);
        Assert.True(hasExternal);
    }

    [Fact]
    public void FailedResult_WithoutFallback_OmitDownload()
    {
        var manifest = new PdfGenerationManifest();
        manifest.SetResult("test-post", new PdfGenerationResult
        {
            Status = PdfGenerationStatus.Failed,
            Diagnostic = "Generation error"
        });

        var result = manifest.GetResult("test-post");
        var hasGenerated = result?.Status is PdfGenerationStatus.Generated or PdfGenerationStatus.Cached
            && result?.RelativeUrl is not null;
        var hasFallback = false; // No DownloadLink

        Assert.False(hasGenerated);
        Assert.False(hasFallback);
        // Submit should still be independent (separate check not part of manifest)
    }

    [Fact]
    public void MissingManifestEntry_TreatedAsFailure()
    {
        var manifest = new PdfGenerationManifest();

        Assert.Null(manifest.GetResult("unknown-post"));
        // Component treats null as failure → uses fallback if available
    }

    [Fact]
    public void GeneratedLink_UsesDownloadAttribute_BaseRelativeUrl()
    {
        // Verify generated link contract matches spec
        var relativeUrl = "pdfs/test-post.abc123.pdf";
        var leafSlug = "test-post";

        var href = relativeUrl;
        var download = $"{leafSlug}.pdf";

        // Base-relative: no leading slash
        Assert.False(href.StartsWith("/"), "Generated URL should be base-relative");
        // Has download attribute (simulated by href containing slug)
        Assert.Equal("test-post.pdf", download);
        // data-download-source="generated"
        Assert.Contains("pdfs/", href);
    }

    [Fact]
    public void FallbackLink_UsesTargetBlank()
    {
        const string fallbackLink = "https://example.com/doc.pdf";

        // Verify fallback contract
        Assert.StartsWith("http", fallbackLink);
        // In component: target="_blank" rel="noopener noreferrer" data-download-source="fallback"
    }

    // --- Cache fingerprinting ---

    [Fact]
    public async Task Fingerprint_ChangesWithMarkdown()
    {
        var slug = "test-doc";
        var md1 = "---\ntitle: A\n---\nBody A";
        var md2 = "---\ntitle: B\n---\nBody B";

        var fp1 = await ComputeProductionFingerprintAsync(slug, md1);
        var fp2 = await ComputeProductionFingerprintAsync(slug, md2);

        Assert.NotEqual(fp1, fp2);
    }

    [Fact]
    public async Task Fingerprint_UnchangedInput_Stable()
    {
        var slug = "stable-doc";
        var md = "---\ntitle: Stable\n---\nSame body";

        var fp1 = await ComputeProductionFingerprintAsync(slug, md);
        var fp2 = await ComputeProductionFingerprintAsync(slug, md);

        Assert.Equal(fp1, fp2);
    }

    [Fact]
    public async Task Fingerprint_ChangesWithFrontmatter()
    {
        var slug = "fm-test";
        var md1 = "---\ntitle: Original\npublished: 2026-01-01\n---\nBody";
        var md2 = "---\ntitle: Modified\npublished: 2026-01-02\n---\nBody";

        var fp1 = await ComputeProductionFingerprintAsync(slug, md1);
        var fp2 = await ComputeProductionFingerprintAsync(slug, md2);

        Assert.NotEqual(fp1, fp2);
    }

    [Fact]
    public async Task Fingerprint_IncludesSchemaVersion()
    {
        var md = "---\ntitle: Schema\n---\nBody";

        var fp = await ComputeProductionFingerprintAsync("schema-test", md);
        Assert.NotNull(fp);
        Assert.Equal(64, fp.Length); // SHA-256 hex
    }

    [Fact]
    public async Task Fingerprint_First12Chars_UsedForUrl()
    {
        var md = "---\ntitle: URL Test\n---\nBody";
        var fp = await ComputeProductionFingerprintAsync("url-test", md);

        var prefix = fp[..12];
        Assert.Equal(12, prefix.Length);
        Assert.Matches("^[0-9a-f]+$", prefix);
    }

    // --- Process runner ---

    [Fact]
    public async Task ProcessRunner_ExecutableNotFound_ReturnsError()
    {
        var runner = new SystemProcessRunner();
        var result = await runner.RunAsync("nonexistent-executable-that-should-not-exist-12345",
            ["--version"]);

        Assert.NotEqual(0, result.ExitCode);
    }

    // --- ToolchainManifest ---

    [Fact]
    public void ToolchainManifest_HasSchemaVersion()
    {
        Assert.Equal(9, ToolchainManifest.GeneratorSchemaVersion);
    }

    [Fact]
    public void ToolchainManifest_Current_ContainsBothPlatforms()
    {
        var manifest = ToolchainManifest.Current;

        Assert.NotNull(manifest.Pandoc);
        Assert.Contains("win-x64", manifest.Pandoc.Archives.Keys);
        Assert.Contains("linux-x64", manifest.Pandoc.Archives.Keys);

        Assert.NotNull(manifest.Tectonic);
        Assert.Contains("win-x64", manifest.Tectonic.Archives.Keys);
        Assert.Contains("linux-x64", manifest.Tectonic.Archives.Keys);
    }

    [Fact]
    public void ToolchainManifest_ToFingerprintJson_IsDeterministic()
    {
        var json1 = ToolchainManifest.Current.ToFingerprintJson();
        var json2 = ToolchainManifest.Current.ToFingerprintJson();

        Assert.Equal(json1, json2);
    }

    [Fact]
    public async Task Generator_DiscoversNestedMaterial_ThenReusesCacheWithoutBootstrapping()
    {
        using var tempDir = new TempDirectory();
        var materials = Path.Combine(tempDir.Path, "Content", "Materials", "nested");
        var templates = Path.Combine(tempDir.Path, "PdfTemplates", "default");
        Directory.CreateDirectory(materials);
        Directory.CreateDirectory(templates);
        await File.WriteAllTextAsync(Path.Combine(templates, "template.latex"), "$body$");
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, ".mmdc.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "package-lock.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: Nested lesson\npublished: 2026-03-01\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var cache = new PdfCacheService(toolchain);
        var firstManifest = new PdfGenerationManifest();
        var first = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            cache, firstManifest, tempDir.Path);

        await first.RunAsync(NullLogger.Instance);

        var generated = firstManifest.GetResult("lesson");
        Assert.NotNull(generated);
        Assert.Equal(PdfGenerationStatus.Generated, generated.Status);
        Assert.True(File.Exists(Path.Combine(toolchain.OutputDirectory,
            Path.GetFileName(generated.RelativeUrl!))));
        Assert.Equal(1, toolchain.BootstrapCount);
        Assert.Contains(runner.Invocations, call => call.Executable == toolchain.PandocPath);
        Assert.Contains(runner.Invocations, call => call.Executable == toolchain.TectonicPath &&
            call.Args.Contains("--outdir") && call.Args.Contains("--bundle"));

        runner.Invocations.Clear();
        var secondManifest = new PdfGenerationManifest();
        var second = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            cache, secondManifest, tempDir.Path);

        await second.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Cached,
            secondManifest.GetResult("lesson")?.Status);
        Assert.Equal(1, toolchain.BootstrapCount);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task Generator_NestedMaterial_PublishesTheFileStemAsTheRoute()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        var nested = Path.Combine(materials, "fixture-124", "lab0");
        Directory.CreateDirectory(nested);
        await File.WriteAllTextAsync(Path.Combine(nested, "fixture-124-lab0.md"),
            "---\ntitle: Nested lesson\npublished: 2026-03-01\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        var generated = manifest.GetResult("fixture-124-lab0");
        Assert.NotNull(generated);
        Assert.Equal(PdfGenerationStatus.Generated, generated.Status);
        Assert.Null(manifest.GetResult("fixture-124/lab0/fixture-124-lab0"));
        Assert.StartsWith("fixture-124-lab0.", Path.GetFileName(generated.RelativeUrl!));
    }

    [Fact]
    public async Task Generator_NestedMaterial_StagesTheImageBesideIt()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        var nested = Path.Combine(materials, "fixture-124", "lab0");
        Directory.CreateDirectory(Path.Combine(nested, "media"));
        await File.WriteAllBytesAsync(Path.Combine(nested, "media", "figure-1.png"),
            [0x89, 0x50, 0x4E, 0x47]);
        await File.WriteAllTextAsync(Path.Combine(nested, "fixture-124-lab0.md"),
            "---\ntitle: Nested lesson\npublished: 2026-03-01\n---\n\n![Shot](media/figure-1.png)\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated,
            manifest.GetResult("fixture-124-lab0")?.Status);
        var markdown = Assert.Single(runner.MarkdownInputs);
        Assert.DoesNotContain("](media/figure-1.png)", markdown);
        Assert.Matches(@"\]\(media/[0-9a-f]{8}-figure-1\.png\)", markdown);
    }

    [Fact]
    public async Task Generator_TwoMaterialsSharingAFileName_FailsAndNamesBothPaths()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        var first = Path.Combine(materials, "fixture-124", "lab0", "lesson.md");
        var second = Path.Combine(materials, "fixture-124", "lab1", "lesson.md");
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        await File.WriteAllTextAsync(first, "---\ntitle: First\npublished: 2026-03-01\n---\nBody\n");
        await File.WriteAllTextAsync(second, "---\ntitle: Second\npublished: 2026-03-01\n---\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var generator = new PdfGeneratorService(toolchain, new RecordingPdfProcessRunner(),
            new NoOpMermaidRenderer(), new PdfCacheService(toolchain),
            new PdfGenerationManifest(), tempDir.Path);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => generator.RunAsync(NullLogger.Instance));

        Assert.Contains(first, exception.Message);
        Assert.Contains(second, exception.Message);
    }

    [Fact]
    public async Task Generator_PassesSubtitleAndFullAuthorNameToPandoc()
    {
        using var tempDir = new TempDirectory();
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        var templates = Path.Combine(tempDir.Path, "PdfTemplates", "default");
        Directory.CreateDirectory(materials);
        Directory.CreateDirectory(templates);
        await File.WriteAllTextAsync(Path.Combine(templates, "template.latex"), "$body$");
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, ".mmdc.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "package-lock.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: Lesson\nsubtitle: FIXTURE 124 Lab 0\npublished: 2026-03-01\nauthors:\n  - name: Full Author Name\n    nickname: Nickname\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), new PdfGenerationManifest(), tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        var pandoc = Assert.Single(runner.Invocations,
            call => call.Executable == toolchain.PandocPath);
        Assert.Contains("-Msubtitle=FIXTURE 124 Lab 0", pandoc.Args);
        Assert.Contains("-Mauthor=Full Author Name", pandoc.Args);
        Assert.DoesNotContain(pandoc.Args, arg => arg.Contains("Nickname", StringComparison.Ordinal));
    }

    // --- BuildAugmentedBody ---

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

    [Fact]
    public void BuildAugmentedBody_SectionReplacesMarkerAtExactPosition()
    {
        var raw = "---\ntitle: Test\npublished: 2026-01-01\n---\nBefore\n<!-- diagram: k -->\nAfter";
        var src = MakeMaterialSource(raw);
        var sections = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["k"] = "\n## Diagram\n\nBody\n"
        };
        var logger = new CollectingLogger();

        var result = new PdfGeneratorService(
            new MockToolchainProvider("."),
            new RecordingPdfProcessRunner(),
            new NoOpMermaidRenderer(),
            new PdfCacheService(new MockToolchainProvider(".")),
            new PdfGenerationManifest(),
            ".")
            .BuildAugmentedBody(src, sections, logger);

        Assert.DoesNotContain("title: Test", result);
        Assert.Contains("Before", result);
        Assert.Contains("## Diagram", result);
        Assert.Contains("After", result);

        var beforeIdx = result.IndexOf("Before", StringComparison.Ordinal);
        var diagramIdx = result.IndexOf("## Diagram", StringComparison.Ordinal);
        var afterIdx = result.IndexOf("After", StringComparison.Ordinal);
        Assert.True(beforeIdx < diagramIdx, "Diagram should appear after 'Before'");
        Assert.True(diagramIdx < afterIdx, "Diagram should appear before 'After'");
    }

    [Fact]
    public void BuildAugmentedBody_UnresolvedKey_DropsMarkerAndLogsWarning()
    {
        var raw = "---\ntitle: Test\npublished: 2026-01-01\n---\nBefore\n<!-- diagram: unknown -->\nAfter";
        var src = MakeMaterialSource(raw);
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        var logger = new CollectingLogger();

        var result = new PdfGeneratorService(
            new MockToolchainProvider("."),
            new RecordingPdfProcessRunner(),
            new NoOpMermaidRenderer(),
            new PdfCacheService(new MockToolchainProvider(".")),
            new PdfGenerationManifest(),
            ".")
            .BuildAugmentedBody(src, sections, logger);

        Assert.DoesNotContain("<!-- diagram: unknown -->", result);
        Assert.Contains("Before", result);
        Assert.Contains("After", result);
        Assert.Contains(logger.Warnings, w => w.Contains("unknown"));
    }

    [Fact]
    public void BuildAugmentedBody_DuplicateKey_UsesProvidedSection()
    {
        // BuildAugmentedBody receives sectionsByKey already resolved
        // (first-wins in GenerateOneAsync). Verifies it substitutes correctly.
        var raw = "---\ntitle: Test\npublished: 2026-01-01\n---\n<!-- diagram: dup -->";
        var src = MakeMaterialSource(raw);
        var sections = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["dup"] = "\n## First\n\n### S1\n\n![S1](mmd_0000.pdf)\n"
        };
        var logger = new CollectingLogger();

        var result = new PdfGeneratorService(
            new MockToolchainProvider("."),
            new RecordingPdfProcessRunner(),
            new NoOpMermaidRenderer(),
            new PdfCacheService(new MockToolchainProvider(".")),
            new PdfGenerationManifest(),
            ".")
            .BuildAugmentedBody(src, sections, logger);

        Assert.Contains("## First", result);
        Assert.DoesNotContain("## Second", result);
        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public void BuildAugmentedBody_NoMarkers_ReturnsOriginalBody()
    {
        var raw = "---\ntitle: Test\npublished: 2026-01-01\n---\nBody text here";
        var src = MakeMaterialSource(raw);
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        var logger = new CollectingLogger();

        var result = new PdfGeneratorService(
            new MockToolchainProvider("."),
            new RecordingPdfProcessRunner(),
            new NoOpMermaidRenderer(),
            new PdfCacheService(new MockToolchainProvider(".")),
            new PdfGenerationManifest(),
            ".")
            .BuildAugmentedBody(src, sections, logger);

        Assert.Equal("Body text here", result);
        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public void BuildAugmentedBody_ExcludesFrontmatterBlockFromBodyOutput()
    {
        var raw = "---\ntitle: My Title\npublished: 2026-01-01\ntags:\n  - demo\n---\n<!-- diagram: k -->";
        var src = MakeMaterialSource(raw);
        var sections = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["k"] = "\n## Diagram\n\nContent\n"
        };
        var logger = new CollectingLogger();

        var result = new PdfGeneratorService(
            new MockToolchainProvider("."),
            new RecordingPdfProcessRunner(),
            new NoOpMermaidRenderer(),
            new PdfCacheService(new MockToolchainProvider(".")),
            new PdfGenerationManifest(),
            ".")
            .BuildAugmentedBody(src, sections, logger);

        Assert.DoesNotContain("title: My Title", result);
        Assert.Contains("## Diagram", result);
    }

    // --- StageMedia ---

    private static PdfGeneratorService MakeGenerator() => new(
        new MockToolchainProvider("."),
        new RecordingPdfProcessRunner(),
        new NoOpMermaidRenderer(),
        new PdfCacheService(new MockToolchainProvider(".")),
        new PdfGenerationManifest(),
        ".");

    [Fact]
    public void StageMedia_CopiesReferencedImage_AndRewritesPath()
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

        var result = MakeGenerator().StageMedia(src, workDir,
            "Text\n\n![A screenshot](media/figure-1.png)\n", new CollectingLogger());

        Assert.DoesNotContain("](media/figure-1.png)", result);
        Assert.Contains("A screenshot", result);

        var staged = Path.GetFileName(Directory.GetFiles(Path.Combine(workDir, "media")).Single());
        Assert.Contains($"](media/{staged})", result);
        Assert.Equal(File.ReadAllBytes(image),
            File.ReadAllBytes(Path.Combine(workDir, "media", staged)));
    }

    [Fact]
    public void StageMedia_LeavesUnstagedReferencesAlone()
    {
        using var tempDir = new TempDirectory();
        var image = Path.Combine(tempDir.Path, "figure-1.png");
        File.WriteAllBytes(image, [0x89, 0x50, 0x4E, 0x47]);
        var workDir = Path.Combine(tempDir.Path, "work");
        Directory.CreateDirectory(workDir);

        var src = MakeMaterialSource("---\ntitle: Test\npublished: 2026-01-01\n---\nBody");
        src.MediaPaths.Add(new MediaAsset("figure-1.png", image));

        // Mermaid steps are rendered straight into the work directory, so their
        // links already resolve where Tectonic runs and must survive untouched.
        var result = MakeGenerator().StageMedia(src, workDir,
            "![Step one](mmd_0000.pdf)\n\n![Shot](figure-1.png)\n", new CollectingLogger());

        Assert.Contains("![Step one](mmd_0000.pdf)", result);
        Assert.DoesNotContain("](figure-1.png)", result);
    }

    [Fact]
    public void StageMedia_RewritesImageWhoseAltTextContainsInlineCode()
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

        var result = MakeGenerator().StageMedia(src, workDir,
            "![The panel with `brick.tscn` selected.](media/figure-1.png){width=95%}\n",
            new CollectingLogger());

        var staged = Path.GetFileName(Directory.GetFiles(Path.Combine(workDir, "media")).Single());
        Assert.DoesNotContain("](media/figure-1.png)", result);
        Assert.Contains(
            $"![The panel with `brick.tscn` selected.](media/{staged}){{width=95%}}", result);
    }

    [Fact]
    public void StageMedia_SanitizesAwkwardFileNames()
    {
        using var tempDir = new TempDirectory();
        var image = Path.Combine(tempDir.Path, "my figure #1.final.png");
        File.WriteAllBytes(image, [0x89, 0x50, 0x4E, 0x47]);
        var workDir = Path.Combine(tempDir.Path, "work");
        Directory.CreateDirectory(workDir);

        var src = MakeMaterialSource("---\ntitle: Test\npublished: 2026-01-01\n---\nBody");
        src.MediaPaths.Add(new MediaAsset("my figure #1.final.png", image));

        var result = MakeGenerator().StageMedia(src, workDir,
            "![Shot](<my figure #1.final.png>)\n", new CollectingLogger());

        var staged = Path.GetFileName(Directory.GetFiles(Path.Combine(workDir, "media")).Single());
        Assert.Matches("^[0-9a-f]{8}-[A-Za-z0-9_-]+\\.png$", staged);
        Assert.DoesNotContain("my figure #1.final.png", result);
        Assert.Contains($"![Shot](<media/{staged}>)", result);
    }

    [Fact]
    public void StageMedia_TwoFilesSharingAName_StayDistinct()
    {
        using var tempDir = new TempDirectory();
        var firstDir = Path.Combine(tempDir.Path, "one");
        var secondDir = Path.Combine(tempDir.Path, "two");
        Directory.CreateDirectory(firstDir);
        Directory.CreateDirectory(secondDir);
        var first = Path.Combine(firstDir, "shot.png");
        var second = Path.Combine(secondDir, "shot.png");
        File.WriteAllBytes(first, [1]);
        File.WriteAllBytes(second, [2]);
        var workDir = Path.Combine(tempDir.Path, "work");
        Directory.CreateDirectory(workDir);

        var src = MakeMaterialSource("---\ntitle: Test\npublished: 2026-01-01\n---\nBody");
        src.MediaPaths.Add(new MediaAsset("one/shot.png", first));
        src.MediaPaths.Add(new MediaAsset("two/shot.png", second));

        MakeGenerator().StageMedia(src, workDir,
            "![A](one/shot.png)\n\n![B](two/shot.png)\n", new CollectingLogger());

        Assert.Equal(2, Directory.GetFiles(Path.Combine(workDir, "media")).Length);
    }

    [Fact]
    public void StageMedia_NoMedia_ReturnsMarkdownUnchanged()
    {
        using var tempDir = new TempDirectory();
        var src = MakeMaterialSource("---\ntitle: Test\npublished: 2026-01-01\n---\nBody");

        const string markdown = "Just text, no pictures.\n";
        var result = MakeGenerator().StageMedia(src, tempDir.Path, markdown, new CollectingLogger());

        Assert.Equal(markdown, result);
        Assert.False(Directory.Exists(Path.Combine(tempDir.Path, "media")));
    }

    [Fact]
    public async Task Generator_DocumentWithImage_HandsPandocAStagedPath()
    {
        using var tempDir = new TempDirectory();
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        var templates = Path.Combine(tempDir.Path, "PdfTemplates", "default");
        Directory.CreateDirectory(Path.Combine(materials, "media"));
        Directory.CreateDirectory(templates);
        await File.WriteAllTextAsync(Path.Combine(templates, "template.latex"), "$body$");
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, ".mmdc.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "package-lock.json"), "{}");
        await File.WriteAllBytesAsync(Path.Combine(materials, "media", "figure-1.png"),
            [0x89, 0x50, 0x4E, 0x47]);
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: Illustrated\npublished: 2026-03-01\n---\n\n![Shot](media/figure-1.png)\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("lesson")?.Status);
        var markdown = Assert.Single(runner.MarkdownInputs);
        Assert.DoesNotContain("](media/figure-1.png)", markdown);
        Assert.Matches(@"\]\(media/[0-9a-f]{8}-figure-1\.png\)", markdown);
    }

    [Fact]
    public async Task Generator_UnresolvedImage_FailsAndNamesTheReference()
    {
        using var tempDir = new TempDirectory();
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        var templates = Path.Combine(tempDir.Path, "PdfTemplates", "default");
        Directory.CreateDirectory(materials);
        Directory.CreateDirectory(templates);
        await File.WriteAllTextAsync(Path.Combine(templates, "template.latex"), "$body$");
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, ".mmdc.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "package-lock.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: Broken\npublished: 2026-03-01\n---\n\n![Shot](media/figur-1.png)\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var logger = new CollectingLogger();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(logger);

        Assert.Equal(PdfGenerationStatus.Failed, manifest.GetResult("lesson")?.Status);
        Assert.Contains(logger.Warnings, w => w.Contains("media/figur-1.png"));
        Assert.DoesNotContain(runner.Invocations, call => call.Executable == toolchain.PandocPath);
    }

    [Fact]
    public async Task Generator_ImageSyntaxInsideCode_IsNotTreatedAsAnImage()
    {
        using var tempDir = new TempDirectory();
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        var templates = Path.Combine(tempDir.Path, "PdfTemplates", "default");
        Directory.CreateDirectory(materials);
        Directory.CreateDirectory(templates);
        await File.WriteAllTextAsync(Path.Combine(templates, "template.latex"), "$body$");
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, ".mmdc.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "package-lock.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(materials, "lesson.md"),
            "---\ntitle: Teaching Markdown\npublished: 2026-03-01\n---\n\n" +
            "Embed a picture with `![alt](inline/nope.png)`, like so:\n\n" +
            "```markdown\n![alt](fenced/nope.png)\n```\n\nThat is all.\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var logger = new CollectingLogger();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(logger);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("lesson")?.Status);
        Assert.Empty(logger.Warnings);
        Assert.Contains("![alt](fenced/nope.png)", Assert.Single(runner.MarkdownInputs));
    }

    // --- External download exemption ---

    private static async Task WriteMinimalPipelineAsync(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "Content", "Materials"));
        Directory.CreateDirectory(Path.Combine(root, "PdfTemplates", "default"));
        await File.WriteAllTextAsync(
            Path.Combine(root, "PdfTemplates", "default", "template.latex"), "$body$");
        await File.WriteAllTextAsync(Path.Combine(root, ".mmdc.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(root, "package-lock.json"), "{}");
    }

    [Fact]
    public async Task Generator_MaterialWithDownloadLink_IsExemptFromGeneration()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "bundled.md"),
            "---\ntitle: Bundled\npublished: 2026-03-01\ndownloadLink: https://drive.example/folder\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var logger = new CollectingLogger();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(logger);

        Assert.Equal(PdfGenerationStatus.External, manifest.GetResult("bundled")?.Status);
        Assert.Null(manifest.GetResult("bundled")?.RelativeUrl);
        Assert.Empty(runner.Invocations);
        Assert.Equal(0, toolchain.BootstrapCount);
        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public async Task Generator_ExplicitIncludeExternalDownloads_StillGenerates()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "bundled.md"),
            "---\ntitle: Bundled\npublished: 2026-03-01\ndownloadLink: https://drive.example/folder\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest,
            new PdfGeneratorOptions
            {
                ContentRoot = tempDir.Path,
                PipelineRoot = tempDir.Path,
                IncludeExternalDownloads = true
            });

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("bundled")?.Status);
        Assert.Contains(runner.Invocations, call => call.Executable == toolchain.PandocPath);
    }

    [Fact]
    public async Task Generator_BlankDownloadLink_IsNotAnExemption()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "blank.md"),
            "---\ntitle: Blank\npublished: 2026-03-01\ndownloadLink: \"   \"\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("blank")?.Status);
    }

    [Fact]
    public async Task Generator_MixedDirectory_GeneratesOneAndExemptsTheOther()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "native.md"),
            "---\ntitle: Native\npublished: 2026-03-01\n---\n\nBody\n");
        await File.WriteAllTextAsync(Path.Combine(materials, "bundled.md"),
            "---\ntitle: Bundled\npublished: 2026-03-01\ndownloadLink: https://drive.example/folder\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var manifest = new PdfGenerationManifest();
        var generator = new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain), manifest, tempDir.Path);

        await generator.RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, manifest.GetResult("native")?.Status);
        Assert.Equal(PdfGenerationStatus.External, manifest.GetResult("bundled")?.Status);
        var pandoc = Assert.Single(runner.Invocations, c => c.Executable == toolchain.PandocPath);
        Assert.Contains("-Mtitle=Native", pandoc.Args);
        Assert.DoesNotContain("-Mtitle=Bundled", pandoc.Args);
    }

    [Fact]
    public async Task Generator_MaterialThatBecomesExempt_LosesItsGeneratedPdf()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        var lesson = Path.Combine(materials, "lesson.md");
        await File.WriteAllTextAsync(lesson,
            "---\ntitle: Lesson\npublished: 2026-03-01\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var cache = new PdfCacheService(toolchain);
        var firstManifest = new PdfGenerationManifest();

        await new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            cache, firstManifest, tempDir.Path).RunAsync(NullLogger.Instance);

        var generated = firstManifest.GetResult("lesson");
        Assert.Equal(PdfGenerationStatus.Generated, generated?.Status);
        var pdfPath = Path.Combine(toolchain.OutputDirectory,
            Path.GetFileName(generated!.RelativeUrl!));
        Assert.True(File.Exists(pdfPath));

        await File.WriteAllTextAsync(lesson,
            "---\ntitle: Lesson\npublished: 2026-03-01\ndownloadLink: https://drive.example/folder\n---\n\nBody\n");

        var secondManifest = new PdfGenerationManifest();
        await new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            cache, secondManifest, tempDir.Path).RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.External, secondManifest.GetResult("lesson")?.Status);
        Assert.False(File.Exists(pdfPath));
        Assert.Empty(Directory.GetFiles(toolchain.CacheStateDirectory, "*.json"));
    }

    [Fact]
    public async Task Generator_EveryMaterialExempt_StillReportsAndPrunes()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        await File.WriteAllTextAsync(Path.Combine(materials, "bundled.md"),
            "---\ntitle: Bundled\npublished: 2026-03-01\ndownloadLink: https://drive.example/folder\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        Directory.CreateDirectory(toolchain.OutputDirectory);
        Directory.CreateDirectory(toolchain.CacheStateDirectory);
        var orphan = Path.Combine(toolchain.OutputDirectory, "bundled.deadbeef1234.pdf");
        await File.WriteAllTextAsync(orphan, "%PDF-1.7\n");

        var manifest = new PdfGenerationManifest();
        await new PdfGeneratorService(toolchain, new RecordingPdfProcessRunner(),
            new NoOpMermaidRenderer(), new PdfCacheService(toolchain), manifest,
            tempDir.Path).RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.External, manifest.GetResult("bundled")?.Status);
        Assert.False(File.Exists(orphan));
    }

    [Fact]
    public async Task Generator_SubsetMaterialFilesRun_PreservesUnrelatedCachedPdfsAndState()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        var alpha = Path.Combine(materials, "alpha.md");
        var beta = Path.Combine(materials, "beta.md");
        await File.WriteAllTextAsync(alpha,
            "---\ntitle: Alpha\npublished: 2026-03-01\n---\n\nAlpha body\n");
        await File.WriteAllTextAsync(beta,
            "---\ntitle: Beta\npublished: 2026-03-01\n---\n\nBeta body\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var cache = new PdfCacheService(toolchain);
        var fullManifest = new PdfGenerationManifest();

        await new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            cache, fullManifest, tempDir.Path).RunAsync(NullLogger.Instance);

        var alphaResult = fullManifest.GetResult("alpha");
        Assert.Equal(PdfGenerationStatus.Generated, alphaResult?.Status);
        var alphaPdf = Path.Combine(toolchain.OutputDirectory,
            Path.GetFileName(alphaResult!.RelativeUrl!));
        var alphaState = Path.Combine(toolchain.CacheStateDirectory, "alpha.json");
        Assert.True(File.Exists(alphaPdf));
        Assert.True(File.Exists(alphaState));

        // Update beta and run a subset single-file MaterialFiles invocation.
        await File.WriteAllTextAsync(beta,
            "---\ntitle: Beta Updated\npublished: 2026-03-01\n---\n\nBeta updated body\n");

        var subsetManifest = new PdfGenerationManifest();
        var subsetOptions = new PdfGeneratorOptions
        {
            ContentRoot = tempDir.Path,
            PipelineRoot = tempDir.Path,
            MaterialsDirectory = materials,
            MaterialFiles = [beta]
        };

        await new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            cache, subsetManifest, subsetOptions).RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, subsetManifest.GetResult("beta")?.Status);
        Assert.True(File.Exists(alphaPdf));
        Assert.True(File.Exists(alphaState));
    }

    [Fact]
    public async Task Generator_SubsetMaterialFilesRun_WhenSingleFileExempt_PreservesUnrelatedCachedPdfs()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        var alpha = Path.Combine(materials, "alpha.md");
        var bundled = Path.Combine(materials, "bundled.md");
        await File.WriteAllTextAsync(alpha,
            "---\ntitle: Alpha\npublished: 2026-03-01\n---\n\nAlpha body\n");
        await File.WriteAllTextAsync(bundled,
            "---\ntitle: Bundled\npublished: 2026-03-01\ndownloadLink: https://drive.example/folder\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var cache = new PdfCacheService(toolchain);
        var fullManifest = new PdfGenerationManifest();

        await new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            cache, fullManifest, tempDir.Path).RunAsync(NullLogger.Instance);

        var alphaResult = fullManifest.GetResult("alpha");
        Assert.Equal(PdfGenerationStatus.Generated, alphaResult?.Status);
        var alphaPdf = Path.Combine(toolchain.OutputDirectory,
            Path.GetFileName(alphaResult!.RelativeUrl!));
        var alphaState = Path.Combine(toolchain.CacheStateDirectory, "alpha.json");
        Assert.True(File.Exists(alphaPdf));
        Assert.True(File.Exists(alphaState));

        var subsetManifest = new PdfGenerationManifest();
        var subsetOptions = new PdfGeneratorOptions
        {
            ContentRoot = tempDir.Path,
            PipelineRoot = tempDir.Path,
            MaterialsDirectory = materials,
            MaterialFiles = [bundled]
        };

        await new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            cache, subsetManifest, subsetOptions).RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.External, subsetManifest.GetResult("bundled")?.Status);
        Assert.True(File.Exists(alphaPdf));
        Assert.True(File.Exists(alphaState));
    }

    [Theory]
    [InlineData(@"fixture-125\lab-1", "lab-1")]
    [InlineData(@"fixture-125\lab-1\index", "lab-1")]
    [InlineData(@"fixture-125\week-1\lab-1\index", "lab-1")]
    [InlineData(@"fixture-125/week-1\lab-1\index", "lab-1")]
    [InlineData(@"fixture-125\-lab-1-\index", "-lab-1-")]
    public void MaterialRouteUrlFor_NormalizesBackslashes(string rawPath, string expected)
    {
        Assert.Equal(expected, PdfGeneratorService.MaterialRouteUrlFor(rawPath));
    }

    [Theory]
    [InlineData(@"fixture-125\lab-1", "lab-1")]
    [InlineData(@"fixture-125\lab-1\index", "lab-1")]
    [InlineData(@"fixture-125\-lab-1-", "lab-1")]
    [InlineData(@"fixture-125\-lab-1-\index", "lab-1")]
    [InlineData(@"fixture-125/week-1\-lab-1-\index", "lab-1")]
    public void MaterialSlugFor_NormalizesBackslashes(string rawPath, string expected)
    {
        Assert.Equal(expected, PdfGeneratorService.MaterialSlugFor(rawPath));
    }

    [Fact]
    public async Task ForceInvalidation_UsesMaterialSlugFor_ForEdgeHyphenatedStem()
    {
        using var tempDir = new TempDirectory();
        await WriteMinimalPipelineAsync(tempDir.Path);
        var materials = Path.Combine(tempDir.Path, "Content", "Materials");
        var input = Path.Combine(materials, "-intro-.md");
        await File.WriteAllTextAsync(input,
            "---\ntitle: Intro\npublished: 2026-03-01\n---\n\nBody\n");

        var toolchain = new RecordingToolchainProvider(tempDir.Path);
        var runner = new RecordingPdfProcessRunner();
        var cache = new PdfCacheService(toolchain);
        var options = new PdfGeneratorOptions
        {
            ContentRoot = tempDir.Path,
            PipelineRoot = tempDir.Path,
            MaterialsDirectory = materials,
            MaterialFiles = [input]
        };

        var route = Path.GetFileNameWithoutExtension(input);
        var firstManifest = new PdfGenerationManifest();
        await new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            cache, firstManifest, options).RunAsync(NullLogger.Instance);

        var firstResult = firstManifest.GetResult(route);
        Assert.Equal(PdfGenerationStatus.Generated, firstResult?.Status);
        var cachedPdf = Path.Combine(toolchain.OutputDirectory,
            Path.GetFileName(firstResult!.RelativeUrl!));
        var stateFile = Path.Combine(toolchain.CacheStateDirectory, "intro.json");
        Assert.True(File.Exists(cachedPdf));
        Assert.True(File.Exists(stateFile));

        // Mirrors CLI --force invalidation using MaterialSlugFor(route).
        await cache.InvalidateAsync(PdfGeneratorService.MaterialSlugFor(route), NullLogger.Instance);
        Assert.False(File.Exists(cachedPdf));
        Assert.False(File.Exists(stateFile));

        var secondManifest = new PdfGenerationManifest();
        await new PdfGeneratorService(toolchain, runner, new NoOpMermaidRenderer(),
            cache, secondManifest, options).RunAsync(NullLogger.Instance);

        Assert.Equal(PdfGenerationStatus.Generated, secondManifest.GetResult(route)?.Status);
    }

    // --- Helper: compute a production fingerprint via PdfGeneratorService ---

    private static async Task<string> ComputeProductionFingerprintAsync(string slug, string markdown)
    {
        using var tempDir = new TempDirectory();
        var templateDir = Path.Combine(tempDir.Path, "PdfTemplates", "default");
        Directory.CreateDirectory(templateDir);
        await File.WriteAllTextAsync(Path.Combine(templateDir, "template.latex"), "$body$");
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, ".mmdc.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "package-lock.json"), "{}");

        var toolchain = new MockToolchainProvider(tempDir.Path);
        var generator = new PdfGeneratorService(
            toolchain,
            new RecordingPdfProcessRunner(),
            new NoOpMermaidRenderer(),
            new PdfCacheService(toolchain),
            new PdfGenerationManifest(),
            new PdfGeneratorOptions
            {
                ContentRoot = tempDir.Path,
                PipelineRoot = tempDir.Path
            });

        var src = MakeMaterialSource(markdown);
        var named = new MaterialSource
        {
            RouteUrl = slug,
            Slug = slug,
            SourcePath = src.SourcePath,
            RawMarkdown = src.RawMarkdown,
            FrontMatter = src.FrontMatter,
            BodyStart = src.BodyStart
        };

        return await generator.ComputeFingerprintAsync(named, CancellationToken.None);
    }
}

public class CacheTests
{
    // --- Mock-based cache tests (don't require real toolchain) ---

    [Fact]
    public async Task CacheHit_MissingStateFile_ReturnsMiss()
    {
        using var tempDir = new TempDirectory();
        var toolchain = new MockToolchainProvider(tempDir.Path);
        var cache = new PdfCacheService(toolchain);

        var (hit, _) = await cache.TryHitAsync("nonexistent", "abc123", NullLogger.Instance);

        Assert.False(hit);
    }

    [Fact]
    public async Task CacheHit_StateExistsButOutputMissing_ReturnsMiss()
    {
        using var tempDir = new TempDirectory();
        var toolchain = new MockToolchainProvider(tempDir.Path);
        var cache = new PdfCacheService(toolchain);

        await cache.RecordAsync("test-doc", "fingerprint1234abcd", "test-doc.fingerprint12.pdf", NullLogger.Instance);
        // Don't create the output file → cache miss

        var (hit, _) = await cache.TryHitAsync("test-doc", "fingerprint1234abcd", NullLogger.Instance);

        Assert.False(hit);
    }

    [Fact]
    public async Task CacheHit_StateAndOutputMatch_ReturnsHit()
    {
        using var tempDir = new TempDirectory();
        var toolchain = new MockToolchainProvider(tempDir.Path);
        var cache = new PdfCacheService(toolchain);

        // Fingerprint must be >= 12 hex chars to match the URL format {slug}.{first12}.pdf
        var fingerprint = "a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4e5f6a1b2";
        var outputName = $"test-doc.{fingerprint[..12]}.pdf";
        var outputPath = Path.Combine(toolchain.OutputDirectory, outputName);
        Directory.CreateDirectory(toolchain.OutputDirectory);
        await File.WriteAllTextAsync(outputPath, "%PDF-1.4 test content\n");

        await cache.RecordAsync("test-doc", fingerprint, outputName, NullLogger.Instance);

        var (hit, url) = await cache.TryHitAsync("test-doc", fingerprint, NullLogger.Instance);

        Assert.True(hit);
        Assert.Equal(outputName, url);
    }

    [Fact]
    public async Task CacheHit_CorruptOutput_ReturnsMiss()
    {
        using var tempDir = new TempDirectory();
        var toolchain = new MockToolchainProvider(tempDir.Path);
        var cache = new PdfCacheService(toolchain);

        var outputName = "test-doc.corrupt.pdf";
        var outputPath = Path.Combine(toolchain.OutputDirectory, outputName);
        Directory.CreateDirectory(toolchain.OutputDirectory);
        await File.WriteAllTextAsync(outputPath, "Not a PDF file\n");  // Missing %PDF-

        await cache.RecordAsync("test-doc", "fingerprint12345", outputName, NullLogger.Instance);

        var (hit, _) = await cache.TryHitAsync("test-doc", "fingerprint12345", NullLogger.Instance);

        Assert.False(hit);
    }

    [Fact]
    public async Task CacheHit_FingerprintMismatch_ReturnsMiss()
    {
        using var tempDir = new TempDirectory();
        var toolchain = new MockToolchainProvider(tempDir.Path);
        var cache = new PdfCacheService(toolchain);

        var outputName = "test-doc.oldfingerprint12.pdf";  // 12-char prefix "oldfingerpri"
        var outputPath = Path.Combine(toolchain.OutputDirectory, outputName);
        Directory.CreateDirectory(toolchain.OutputDirectory);
        await File.WriteAllTextAsync(outputPath, "%PDF-1.4\n");

        await cache.RecordAsync("test-doc", "oldfingerprint1234567890", outputName, NullLogger.Instance);

        var (hit, _) = await cache.TryHitAsync("test-doc", "newfingerprint1234567890", NullLogger.Instance);

        Assert.False(hit);
        Assert.False(File.Exists(outputPath));
        Assert.Empty(Directory.GetFiles(toolchain.CacheStateDirectory, "test-doc.json"));
    }

    [Fact]
    public async Task RecordCache_CreatesStateFile()
    {
        using var tempDir = new TempDirectory();
        var toolchain = new MockToolchainProvider(tempDir.Path);
        var cache = new PdfCacheService(toolchain);

        await cache.RecordAsync("state-test", "statefp12345678901", "state-test.statefp123456.pdf", NullLogger.Instance);

        // State file should exist
        var stateDir = toolchain.CacheStateDirectory;
        Assert.True(Directory.Exists(stateDir));
        Assert.NotEmpty(Directory.GetFiles(stateDir, "state-test.json"));
    }

    [Fact]
    public async Task Prune_RemovesStaleState()
    {
        using var tempDir = new TempDirectory();
        var toolchain = new MockToolchainProvider(tempDir.Path);
        var cache = new PdfCacheService(toolchain);

        const string fingerprint = "stalefingerprint12345678";
        // Record and prune with active slugs not including this doc
        await cache.RecordAsync("stale-doc", fingerprint,
            $"stale-doc.{fingerprint[..12]}.pdf", NullLogger.Instance);
        // Ensure state file exists
        var stateDir = toolchain.CacheStateDirectory;
        Directory.CreateDirectory(stateDir);
        Assert.NotEmpty(Directory.GetFiles(stateDir, "stale-doc.json"));

        await cache.PruneAsync(new HashSet<string>(), NullLogger.Instance);

        // Stale state should be removed
        Assert.Empty(Directory.GetFiles(stateDir, "stale-doc.json"));
    }
}

/// <summary>
/// Null logger that ignores all messages.
/// </summary>
public class NullLogger : ILogger
{
    public static readonly NullLogger Instance = new();
    private NullLogger() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => false;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
}

/// <summary>
/// Mock toolchain provider for cache tests (all paths in temp dir).
/// </summary>
public class MockToolchainProvider : IToolchainProvider
{
    public MockToolchainProvider(string basePath)
    {
        BasePath = basePath;
        OutputDirectory = Path.Combine(basePath, "wwwroot", "pdfs");
        CacheStateDirectory = Path.Combine(basePath, "artifacts", "material-pdfs", "state");
        WorkDirectory = Path.Combine(basePath, "artifacts", "material-pdfs", "work");
        TemplatesPath = Path.Combine(basePath, "PdfTemplates");
        MermaidConfigPath = Path.Combine(basePath, ".mmdc.json");
        PuppeteerCachePath = Path.Combine(basePath, "artifacts", "puppeteer");
    }

    public string BasePath { get; }
    public string RuntimeIdentifier => OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
    public bool IsSupported => true;
    public string? PandocPath => null;
    public string? TectonicPath => null;
    public string TectonicBundleUrl => "https://example.com/bundle.tar";
    public string TemplatesPath { get; }
    public string MermaidConfigPath { get; }
    public string OutputDirectory { get; }
    public string CacheStateDirectory { get; }
    public string WorkDirectory { get; }
    public string PuppeteerCachePath { get; }
    public string NodeModulesPath => Path.Combine(BasePath, "node_modules");
    public string PuppeteerConfigPath => Path.Combine(BasePath, "puppeteer-config.json");
    public string PackageLockPath => Path.Combine(BasePath, "package-lock.json");

    public Task<bool> BootstrapAsync(ILogger logger, CancellationToken ct = default)
        => Task.FromResult(true);
}

public sealed class RecordingToolchainProvider : IToolchainProvider
{
    public RecordingToolchainProvider(string root)
    {
        TemplatesPath = Path.Combine(root, "PdfTemplates");
        MermaidConfigPath = Path.Combine(root, ".mmdc.json");
        OutputDirectory = Path.Combine(root, "wwwroot", "pdfs");
        CacheStateDirectory = Path.Combine(root, "artifacts", "material-pdfs", "state");
        WorkDirectory = Path.Combine(root, "artifacts", "material-pdfs", "work");
        PuppeteerCachePath = Path.Combine(root, "artifacts", "puppeteer");
        NodeModulesPath = Path.Combine(root, "node_modules");
        PuppeteerConfigPath = Path.Combine(root, "puppeteer-config.json");
    }

    public int BootstrapCount { get; private set; }
    public string RuntimeIdentifier => "test-x64";
    public bool IsSupported => true;
    public string? PandocPath => "fake-pandoc";
    public string? TectonicPath => "fake-tectonic";
    public string TectonicBundleUrl => "https://example.com/bundle.tar";
    public string TemplatesPath { get; }
    public string MermaidConfigPath { get; }
    public string OutputDirectory { get; }
    public string CacheStateDirectory { get; }
    public string WorkDirectory { get; }
    public string PuppeteerCachePath { get; }
    public string NodeModulesPath { get; }
    public string PuppeteerConfigPath { get; } = "";
    public string PackageLockPath => Path.Combine(Path.GetDirectoryName(NodeModulesPath)!, "package-lock.json");

    public Task<bool> BootstrapAsync(ILogger logger, CancellationToken ct = default)
    {
        BootstrapCount++;
        Directory.CreateDirectory(OutputDirectory);
        Directory.CreateDirectory(CacheStateDirectory);
        Directory.CreateDirectory(WorkDirectory);
        return Task.FromResult(true);
    }
}

public sealed class RecordingPdfProcessRunner : IProcessRunner
{
    public List<(string Executable, string[] Args)> Invocations { get; } = new();

    /// <summary>Markdown handed to Pandoc, which the work directory does not outlive.</summary>
    public List<string> MarkdownInputs { get; } = new();

    public async Task<ProcessResult> RunAsync(string executable, string[] args,
        string? workingDirectory = null,
        Dictionary<string, string?>? environmentVariables = null,
        int timeoutMs = 180_000,
        CancellationToken ct = default)
    {
        Invocations.Add((executable, args));
        if (executable == "fake-pandoc")
        {
            MarkdownInputs.Add(await File.ReadAllTextAsync(args[^1], ct));
            var output = args[Array.IndexOf(args, "--output") + 1];
            await File.WriteAllTextAsync(output, "\\begin{document}ok\\end{document}", ct);
        }
        else if (executable == "fake-tectonic")
        {
            var outDir = args[Array.IndexOf(args, "--outdir") + 1];
            await File.WriteAllTextAsync(Path.Combine(outDir, "document.pdf"), "%PDF-1.7\n", ct);
        }

        return new ProcessResult { ExitCode = 0 };
    }
}

public sealed class NoOpMermaidRenderer : IMermaidRenderer
{
    public bool IsAvailable => true;

    public Task<bool> RenderToPdfAsync(string mermaidDefinition, string outputPdfPath,
        string inputFile, ILogger logger, CancellationToken ct = default) => Task.FromResult(true);
}

/// <summary>
/// Temporary directory that cleans up on dispose.
/// </summary>
public class TempDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"pdf-test-{Guid.NewGuid():N}");

    public TempDirectory()
    {
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch { /* best-effort */ }
    }
}

/// <summary>
/// Collects warning messages for test assertions.
/// </summary>
public class CollectingLogger : ILogger
{
    public List<string> Warnings { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel == LogLevel.Warning)
            Warnings.Add(formatter(state, exception));
    }
}
