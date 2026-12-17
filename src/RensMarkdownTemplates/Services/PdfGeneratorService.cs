using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using RensMarkdownTemplates;
using RensMarkdownTemplates.Models;
using Microsoft.Extensions.Logging;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace RensMarkdownTemplates.Services;

/// <summary>
/// Internal source record: derived directly from Content/Materials/*.md.
/// Does NOT depend on BlazorStaticContentService.Posts.
/// </summary>
internal class MaterialSource
{
    public string RouteUrl { get; init; } = "";       // "cmsc-131-lab0"
    public string Slug { get; init; } = "";            // "cmsc-131-lab0"
    public string SourcePath { get; init; } = "";      // full path
    public string RawMarkdown { get; init; } = "";
    public MarkdownFrontMatter FrontMatter { get; init; } = new();
    public int BodyStart { get; init; }
    public string BodyMarkdown => BodyStart > 0 ? RawMarkdown[BodyStart..] : RawMarkdown;
    public List<MediaAsset> MediaPaths { get; init; } = new();
    public List<string> UnresolvedMedia { get; init; } = new();
}

/// <summary>
/// An image the body references, paired with the file it resolved to.
/// <paramref name="Reference"/> is the path exactly as written in the Markdown,
/// so it can be found again when the body is rewritten to point at the copy
/// staged inside the work directory.
/// </summary>
/// <param name="Reference">Path as written in the Markdown.</param>
/// <param name="SourcePath">Absolute path of the file it resolved to.</param>
internal sealed record MediaAsset(string Reference, string SourcePath);

public class PdfGeneratorService
{
    private readonly IToolchainProvider _toolchain;
    private readonly IProcessRunner _processRunner;
    private readonly IMermaidRenderer _mermaid;
    private readonly IPdfCacheService _cache;
    private readonly PdfGenerationManifest _manifest;
    private readonly string _contentRoot;
    private readonly string _materialsDirectory;
    private readonly IReadOnlyList<string>? _materialFiles;
    private readonly bool _includeDrafts;
    private readonly bool _includeExternalDownloads;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly bool _onlyCachedTectonic;
    private readonly string? _tectonicCacheDirectory;
    private readonly bool _writeGitHubStepSummary;

    internal const string ExternalDiagnostic = "External download link declared in frontmatter";
    internal const string OnlyCachedEnvironmentVariable = "PDF_TECTONIC_ONLY_CACHED";
    internal const string CacheDirectoryEnvironmentVariable = "PDF_TECTONIC_CACHE_DIR";

    private static readonly Regex ValidTemplate = new(@"^[a-z0-9][a-z0-9_-]*$", RegexOptions.Compiled);
    private static readonly Regex ImgSrc = new(@"<img[^>]+src=""(?<path>[^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MarkdownImage = new(@"!\[[^\]]*\]\((?:<(?<path>[^>\r\n]+)>|(?<path>[^\s)]+))", RegexOptions.Compiled);
    private static readonly Regex FrontMatterBlock = new(
        @"\A(?:\uFEFF)?---\r?\n(?<yaml>.*?)\r?\n---\r?\n",
        RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex WindowsDrivePath = new(@"^[A-Za-z]:[/\\]", RegexOptions.Compiled);

    public PdfGeneratorService(
        IToolchainProvider toolchain,
        IProcessRunner processRunner,
        IMermaidRenderer mermaid,
        IPdfCacheService cache,
        PdfGenerationManifest manifest,
        string contentRoot)
        : this(toolchain, processRunner, mermaid, cache, manifest,
            new PdfGeneratorOptions
            {
                ContentRoot = contentRoot,
                PipelineRoot = contentRoot
            })
    {
    }

    public PdfGeneratorService(
        IToolchainProvider toolchain,
        IProcessRunner processRunner,
        IMermaidRenderer mermaid,
        IPdfCacheService cache,
        PdfGenerationManifest manifest,
        PdfGeneratorOptions options,
        Func<string, string?>? getEnvVar = null)
    {
        _toolchain = toolchain;
        _processRunner = processRunner;
        _mermaid = mermaid;
        _cache = cache;
        _manifest = manifest;
        _getEnvironmentVariable = getEnvVar ?? Environment.GetEnvironmentVariable;
        _contentRoot = Path.GetFullPath(options.ContentRoot);
        _materialsDirectory = options.ResolveMaterialsDirectory();
        _materialFiles = options.MaterialFiles;
        _includeDrafts = options.IncludeDrafts;
        _includeExternalDownloads = options.IncludeExternalDownloads;
        _writeGitHubStepSummary = options.WriteGitHubStepSummary;
        _onlyCachedTectonic = options.OnlyCachedTectonic ||
            IsEnabled(_getEnvironmentVariable(OnlyCachedEnvironmentVariable));
        var configuredCache = string.IsNullOrWhiteSpace(options.TectonicCacheDirectory)
            ? _getEnvironmentVariable(CacheDirectoryEnvironmentVariable)
            : options.TectonicCacheDirectory;
        _tectonicCacheDirectory = string.IsNullOrWhiteSpace(configuredCache)
            ? null
            : configuredCache;
    }

    internal static bool IsValidTemplateName(string? templateName) =>
        !string.IsNullOrEmpty(templateName) && ValidTemplate.IsMatch(templateName);

    internal static bool IsEnabled(string? value) =>
        string.Equals(value, "1", StringComparison.Ordinal) ||
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    public async Task RunAsync(ILogger logger, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var (sources, external) = DiscoverSources(logger);
        var activeSlugs = new HashSet<string>(sources.Select(s => s.Slug), StringComparer.OrdinalIgnoreCase);

        // Publish the exempt documents first, so an all-exempt run still reports them
        // and still prunes the artifacts they no longer own.
        foreach (var src in external)
            _manifest.SetResult(src.RouteUrl, new PdfGenerationResult
            {
                Status = PdfGenerationStatus.External,
                RelativeUrl = null,
                Diagnostic = ExternalDiagnostic
            });

        if (sources.Count == 0)
        {
            logger.LogInformation("No material files need generation. Skipping PDF generation.");
            if (_materialFiles is null)
                await _cache.PruneAsync(activeSlugs, logger, ct);
            sw.Stop();
            LogSummary(logger, external.Count, sw.Elapsed);
            return;
        }

        logger.LogInformation("Discovered {Count} material files", sources.Count);

        // Pre-populate manifest with fallback defaults before any generation
        foreach (var src in sources)
            _manifest.SetResult(src.RouteUrl, new PdfGenerationResult
            {
                Status = PdfGenerationStatus.Failed,
                Diagnostic = "Pending generation"
            });

        try
        {
            // Compute fingerprints independently so one malformed template or asset
            // cannot prevent other materials from generating.
            var fpBySlug = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var src in sources)
            {
                try
                {
                    fpBySlug[src.Slug] = await ComputeFingerprintAsync(src, ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Cannot fingerprint {Url}", src.RouteUrl);
                    await _cache.InvalidateAsync(src.Slug, logger, ct);
                    UpdateFallbackResult(src);
                }
            }

            // Check cache hits (no toolchain needed)
            var needsGeneration = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var src in sources)
            {
                if (!fpBySlug.TryGetValue(src.Slug, out var fp))
                    continue;

                try
                {
                    var (hit, cachedUrl) = await _cache.TryHitAsync(src.Slug, fp, logger);
                    if (hit && cachedUrl is not null)
                    {
                        var url = $"pdfs/{cachedUrl}";
                        _manifest.SetResult(src.RouteUrl, new PdfGenerationResult
                        {
                            Status = PdfGenerationStatus.Cached,
                            RelativeUrl = url
                        });
                        logger.LogDebug("Cache HIT {Url}", src.RouteUrl);
                    }
                    else
                    {
                        needsGeneration.Add(src.Slug);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Cannot read PDF cache for {Url}", src.RouteUrl);
                    await _cache.InvalidateAsync(src.Slug, logger, ct);
                    needsGeneration.Add(src.Slug);
                }
            }

            // Bootstrap toolchain only if needed
            bool toolchainOk = false;
            if (needsGeneration.Count > 0)
                toolchainOk = await _toolchain.BootstrapAsync(logger, ct);
            else
                logger.LogInformation("All documents cached, skipping toolchain bootstrap");

            // Generate misses
            foreach (var src in sources)
            {
                if (ct.IsCancellationRequested) break;
                if (!needsGeneration.Contains(src.Slug)) continue;

                if (!toolchainOk)
                {
                    UpdateFallbackResult(src);
                    continue;
                }

                await GenerateOneAsync(src, fpBySlug[src.Slug], logger, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unexpected PDF generation error");
        }
        finally
        {
            foreach (var src in sources)
            {
                var result = _manifest.GetResult(src.RouteUrl);
                if (result?.Diagnostic == "Pending generation")
                    UpdateFallbackResult(src);
            }

            if (_materialFiles is null)
                await _cache.PruneAsync(activeSlugs, logger, ct);
            sw.Stop();
            LogSummary(logger, sources.Count + external.Count, sw.Elapsed);
        }
    }

    private async Task GenerateOneAsync(MaterialSource src, string fingerprint,
        ILogger logger, CancellationToken ct)
    {
        var slug = src.Slug;
        var fm = src.FrontMatter;

        // Validate template
        var tmplName = fm.Pdf?.Template ?? "default";
        var tmplDir = Path.Combine(_toolchain.TemplatesPath, tmplName);

        if (!ValidTemplate.IsMatch(tmplName) || tmplName.Contains(".."))
        {
            logger.LogWarning("Invalid template '{T}' for {Url}", tmplName, src.RouteUrl);
            UpdateFallbackResult(src);
            return;
        }

        var tmplFile = Path.Combine(tmplDir, "template.latex");
        if (!Directory.Exists(tmplDir) || !File.Exists(tmplFile))
        {
            logger.LogWarning("Template not found: {Dir}", tmplDir);
            UpdateFallbackResult(src);
            return;
        }

        // An image LaTeX cannot open aborts the whole run, so say which one
        // rather than letting Tectonic report it as a bare exit code.
        if (src.UnresolvedMedia.Count > 0)
        {
            foreach (var reference in src.UnresolvedMedia)
                logger.LogWarning("Image reference '{Ref}' in {Url} did not resolve to a file",
                    reference, src.RouteUrl);
            UpdateFallbackResult(src);
            return;
        }

        // Isolated work directory
        var workDir = Path.Combine(_toolchain.WorkDirectory, slug, $"{fingerprint[..12]}-{Guid.NewGuid().ToString("N")[..8]}");
        try { Directory.CreateDirectory(workDir); } catch { }

        try
        {
            // Compute referenced keys from body markers
            var referencedKeys = DiagramMarkers.FindReferencedKeys(src.BodyMarkdown);

            // Build diagram sections by key (first-wins, only referenced diagrams rendered)
            var sectionsByKey = new Dictionary<string, string>(StringComparer.Ordinal);
            var builtKeys = new HashSet<string>(StringComparer.Ordinal);

            if (fm.Diagrams.Count > 0 && referencedKeys.Count > 0)
            {
                int stepIdx = 0;
                foreach (var diagram in fm.Diagrams)
                {
                    var key = diagram.Key;
                    if (string.IsNullOrWhiteSpace(key))
                    {
                        stepIdx += diagram.Steps.Count;
                        continue;
                    }
                    if (!referencedKeys.Contains(key))
                    {
                        stepIdx += diagram.Steps.Count;
                        continue;
                    }
                    if (!builtKeys.Add(key))
                    {
                        logger.LogWarning("Duplicate diagram key '{Key}' in {Url}. First declaration wins.",
                            key, src.RouteUrl);
                        stepIdx += diagram.Steps.Count;
                        continue;
                    }

                    var renderedSteps = new List<(LearningDiagramStep Step, string FigureReference)>();
                    foreach (var step in diagram.Steps)
                    {
                        if (string.IsNullOrWhiteSpace(step.Mermaid))
                        {
                            logger.LogWarning("Empty Mermaid step '{T}' in {Url}. Failing document.",
                                step.Title, src.RouteUrl);
                            goto diagramFailed;
                        }

                        var inputFile = Path.Combine(workDir, $"mmd_{stepIdx:D4}.mmd");
                        var outputPdf = Path.Combine(workDir, $"mmd_{stepIdx:D4}.pdf");

                        var ok = await _mermaid.RenderToPdfAsync(step.Mermaid, outputPdf,
                            inputFile, logger, ct);
                        if (!ok)
                        {
                            logger.LogWarning("Mermaid step {I} '{T}' failed in {Url}",
                                stepIdx, step.Title, src.RouteUrl);
                            goto diagramFailed;
                        }

                        renderedSteps.Add((step, Path.GetFileName(outputPdf).Replace('\\', '/')));
                        stepIdx++;
                    }

                    sectionsByKey[key] = BuildDiagramSection(diagram, renderedSteps);
                }
            }

            // Build augmented body Markdown (frontmatter is supplied only via allowlisted metadata)
            var augmentedMd = BuildAugmentedBody(src, sectionsByKey, logger);
            augmentedMd = StageMedia(src, workDir, augmentedMd, logger);
            var mdPath = Path.Combine(workDir, "document.md");
            await File.WriteAllTextAsync(mdPath, augmentedMd, ct);

            // Pandoc: Markdown → LaTeX
            var texPath = Path.Combine(workDir, "document.tex");
            var pandocOk = await RunPandocAsync(mdPath, texPath, src, tmplDir, tmplName, logger, ct);
            if (!pandocOk)
            {
                UpdateFallbackResult(src);
                return;
            }

            var tectonicError = await RunTectonicAsync(texPath, workDir, logger, ct);
            if (tectonicError is not null)
            {
                UpdateFallbackResult(src, tectonicError);
                return;
            }

            // Tectonic produces {workDir}/{same-basename}.pdf = workDir/document.pdf
            var tectonicOutput = Path.Combine(workDir, "document.pdf");
            if (!File.Exists(tectonicOutput))
            {
                logger.LogWarning("Tectonic produced no PDF for {Url}", src.RouteUrl);
                UpdateFallbackResult(src);
                return;
            }

            // Validate %PDF-
            var head = await ReadHeadAsync(tectonicOutput, 5);
            if (string.IsNullOrEmpty(head) || !head.StartsWith("%PDF-"))
            {
                logger.LogWarning("Output not valid PDF for {Url}", src.RouteUrl);
                UpdateFallbackResult(src);
                return;
            }

            // Atomic rename to content-addressed final path
            var pdfName = $"{slug}.{fingerprint[..12]}.pdf";
            var finalPath = Path.Combine(_toolchain.OutputDirectory, pdfName);
            Directory.CreateDirectory(_toolchain.OutputDirectory);

            var tmpFinal = finalPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                if (File.Exists(tmpFinal)) File.Delete(tmpFinal);
                File.Move(tectonicOutput, tmpFinal);
                File.Move(tmpFinal, finalPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpFinal)) File.Delete(tmpFinal); } catch { }
                throw;
            }

            // Record cache
            var genUrl = $"pdfs/{pdfName}";
            await _cache.RecordAsync(slug, fingerprint, pdfName, logger);

            _manifest.SetResult(src.RouteUrl, new PdfGenerationResult
            {
                Status = PdfGenerationStatus.Generated,
                RelativeUrl = genUrl
            });

            logger.LogInformation("Generated PDF for {Url}: {Name}", src.RouteUrl, pdfName);

            // Clean up work dir
            try { Directory.Delete(workDir, recursive: true); } catch { }

            return;

        diagramFailed:
            UpdateFallbackResult(src);
            return;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Generation failed for {Url}", src.RouteUrl);
            UpdateFallbackResult(src);
        }
        finally
        {
            // Keep work dir for failure diagnostics
        }
    }

    private async Task<bool> RunPandocAsync(string mdPath, string texPath, MaterialSource src,
        string tmplDir, string tmplName, ILogger logger, CancellationToken ct)
    {
        var pandoc = _toolchain.PandocPath;
        if (pandoc is null) return false;

        var tmplFile = Path.Combine(tmplDir, "template.latex");

        var args = new List<string>
        {
            "--from", "markdown-yaml_metadata_block+lists_without_preceding_blankline",
            "--to", "latex",
            "--template", tmplFile,
            "--output", texPath,
            "--standalone"
        };

        var luaFilters = Directory.EnumerateFiles(tmplDir, "*.lua")
            .OrderBy(path => Path.GetFileName(path).Equals(
                "code-block.lua", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(path => path, StringComparer.Ordinal);
        foreach (var luaFilter in luaFilters)
        {
            args.Add("--lua-filter");
            args.Add(luaFilter);
        }

        void AddMeta(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                args.Add($"-M{key}={value}");
        }

        var texDirectory = Path.GetDirectoryName(texPath) ?? ".";
        var templateAssetsDirectory = Path.Combine(texDirectory, "template-assets");
        Directory.CreateDirectory(templateAssetsDirectory);
        foreach (var asset in Directory.EnumerateFiles(tmplDir))
        {
            var extension = Path.GetExtension(asset);
            if (extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".svg", StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(asset, Path.Combine(templateAssetsDirectory, Path.GetFileName(asset)), overwrite: true);
            }
        }
        AddMeta("templateAssets", "template-assets");
        AddMeta("title", src.FrontMatter.Title);
        AddMeta("subtitle", src.FrontMatter.Subtitle);
        AddMeta("published", src.FrontMatter.Published != default ? src.FrontMatter.Published.ToString("yyyy-MM-dd") : null);
        AddMeta("publishedFormatted", src.FrontMatter.Published != default
            ? src.FrontMatter.Published.ToString("MMMM dd, yyyy", System.Globalization.CultureInfo.InvariantCulture)
            : null);
        AddMeta("deadline", src.FrontMatter.Deadline?.ToString("yyyy-MM-dd"));
        AddMeta("deadlineFormatted", src.FrontMatter.Deadline?.ToString("MMMM dd, yyyy", System.Globalization.CultureInfo.InvariantCulture));
        if (src.FrontMatter.NoDeadline)
            args.Add("-Mno-deadline=true");

        // First tag, normalized (uppercase, hyphens to spaces) as the template CourseCode fallback
        if (src.FrontMatter.Tags.Count > 0)
            AddMeta("firstTag", string.Join(" ", src.FrontMatter.Tags[0]
                .Split('-').Select(s => s.ToUpperInvariant())));

        foreach (var a in src.FrontMatter.Authors)
        {
            var name = a.Name ?? "";
            if (!string.IsNullOrEmpty(name))
                args.Add($"-Mauthor={name}");
        }
        foreach (var t in src.FrontMatter.Tags)
            args.Add($"-Mtags={t}");

        var sanitizedPdfMetadata = BuildSanitizedPdfVariablesMetadataYaml(src.RawMarkdown[..src.BodyStart]);
        if (sanitizedPdfMetadata is not null)
        {
            var metadataPath = Path.Combine(texDirectory, "metadata.yaml");
            await File.WriteAllTextAsync(metadataPath, sanitizedPdfMetadata, ct);
            args.Add("--metadata-file");
            args.Add(metadataPath);
        }


        // Resource path: source directory, media directories, work dir
        var srcDir = Path.GetDirectoryName(src.SourcePath) ?? ".";
        args.Add("--resource-path");
        args.Add(string.Join(Path.PathSeparator.ToString(),
            new[] { Path.GetDirectoryName(mdPath), srcDir }
                .Concat(src.MediaPaths.Select(asset => Path.GetDirectoryName(asset.SourcePath)))
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)));

        args.Add(mdPath);

        var argsArray = args.ToArray();
        logger.LogDebug("Pandoc args ({Count}): {Args}",
            argsArray.Length, string.Join(" | ", argsArray.Take(20)));

        var result = await _processRunner.RunAsync(pandoc, argsArray,
            workingDirectory: _toolchain.WorkDirectory, timeoutMs: 180_000, ct: ct);

        if (result.TimedOut)
        {
            logger.LogWarning("Pandoc timed out for {Url}", src.RouteUrl);
            return false;
        }
        if (result.ExitCode != 0)
        {
            logger.LogWarning("Pandoc exit {Code} for {Url}: out='{StdOut}' err='{StdErr}'",
                result.ExitCode, src.RouteUrl,
                Truncate(result.StdOut, 500),
                Truncate(result.StdErr, 500));
            return false;
        }
        if (!File.Exists(texPath))
        {
            logger.LogWarning("Pandoc produced no .tex for {Url}", src.RouteUrl);
            return false;
        }
        return true;
    }

    private async Task<string?> RunTectonicAsync(string texPath, string workDir,
        ILogger logger, CancellationToken ct)
    {
        var tectonic = _toolchain.TectonicPath;
        if (tectonic is null) return "Tectonic is not available.";

        var cacheDir = _tectonicCacheDirectory is { Length: > 0 }
            ? Path.GetFullPath(_tectonicCacheDirectory)
            : Path.Combine(
                Path.GetDirectoryName(_toolchain.PuppeteerCachePath) ?? "artifacts",
                "tectonic-cache");
        Directory.CreateDirectory(cacheDir);

        var env = new Dictionary<string, string?>
        {
            ["TECTONIC_CACHE_DIR"] = cacheDir
        };

        var args = BuildTectonicArguments(
            texPath, workDir, _toolchain.TectonicBundleUrl, _onlyCachedTectonic);

        var result = await _processRunner.RunAsync(tectonic, args,
            workingDirectory: workDir, environmentVariables: env,
            timeoutMs: 180_000, ct: ct);

        if (result.TimedOut)
        {
            logger.LogWarning("Tectonic timed out for {Tex}", texPath);
            return "Tectonic timed out.";
        }
        if (result.ExitCode != 0)
        {
            logger.LogWarning("Tectonic exit {Code}: out='{StdOut}' err='{StdErr}' (log kept in {WorkDir})",
                result.ExitCode,
                Truncate(result.StdOut, 2000),
                Truncate(result.StdErr, 2000),
                workDir);

            var diagnostic = DescribeTectonicFailure(result.StdErr);
            if (diagnostic is not null)
                logger.LogWarning("Tectonic could not read a cached resource: {Error}", diagnostic);
            return diagnostic ?? $"Tectonic exit {result.ExitCode}.";
        }
        return null;
    }

    internal static string[] BuildTectonicArguments(string texPath, string workDir,
        string bundleUrl, bool onlyCached)
    {
        var args = new List<string> { "-X", "compile" };
        if (onlyCached)
            args.Add("--only-cached");
        args.Add("--untrusted");
        args.Add("--keep-logs");
        args.Add("--bundle");
        args.Add(bundleUrl);
        args.Add("--outdir");
        args.Add(workDir);
        args.Add(texPath);
        return args.ToArray();
    }

    internal static string? DescribeTectonicFailure(string stderr)
    {
        var firstError = FirstMatchingLine(stderr,
            line => line.StartsWith("error:", StringComparison.OrdinalIgnoreCase));

        foreach (var token in new[] { ".pfb", ".vf", ".tfm", ".otf", ".ttf", ".index.gz" })
        {
            var resource = FirstMatchingLine(stderr,
                line => line.Contains(token, StringComparison.OrdinalIgnoreCase));
            if (resource is not null && resource != firstError)
                return firstError is null ? resource : $"{resource} ({firstError})";
        }

        return FirstMatchingLine(stderr,
            line => line.Contains("could not open format file", StringComparison.OrdinalIgnoreCase))
            ?? firstError;
    }

    private static string? FirstMatchingLine(string text, Func<string, bool> predicate)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length > 0 && predicate(line))
                return line;
        }
        return null;
    }

    /// <summary>
    /// Markdown for one learning diagram: its heading, its description, and its
    /// steps. The heading and the description sit in a unit of their own
    /// inside the first step's keep-together unit, so the template can measure
    /// the step apart from them. Each entry pairs a step with the figure that
    /// step rendered, so a step can never take another step's figure.
    /// </summary>
    internal static string BuildDiagramSection(LearningDiagram diagram,
        IReadOnlyList<(LearningDiagramStep Step, string FigureReference)> renderedSteps)
    {
        var heading = new StringBuilder();
        heading.AppendLine($"## {diagram.Title}");
        if (!string.IsNullOrWhiteSpace(diagram.Description))
        {
            heading.AppendLine();
            heading.AppendLine(diagram.Description);
        }
        heading.AppendLine();

        var sb = new StringBuilder();
        sb.AppendLine();
        if (renderedSteps.Count == 0)
        {
            sb.Append(heading);
            return sb.ToString();
        }

        for (var index = 0; index < renderedSteps.Count; index++)
        {
            sb.Append(BuildStepMarkdown(renderedSteps[index].Step,
                renderedSteps[index].FigureReference,
                index == 0 ? heading.ToString() : ""));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Markdown for one learning-diagram step: its heading, its description, and
    /// its figure, wrapped in the template's keep-together unit so the three
    /// parts reach the same page. <paramref name="preamble"/> is Markdown that
    /// has to stay with the step, such as the diagram heading above the first
    /// one. The preamble sits in a unit of its own, so the template can
    /// measure the step apart from it.
    /// </summary>
    internal static string BuildStepMarkdown(LearningDiagramStep step, string figureReference,
        string preamble = "")
    {
        var hasPreamble = !string.IsNullOrEmpty(preamble);
        var sb = new StringBuilder();
        sb.AppendLine("```{=latex}");
        sb.AppendLine("\\begin{keepstep}");
        if (hasPreamble)
        {
            sb.AppendLine("\\begin{keephead}");
        }
        sb.AppendLine("```");
        sb.AppendLine();
        if (hasPreamble)
        {
            sb.Append(preamble);
            sb.AppendLine("```{=latex}");
            sb.AppendLine("\\end{keephead}");
            sb.AppendLine("```");
            sb.AppendLine();
        }
        sb.AppendLine($"### {step.Title}");
        if (!string.IsNullOrWhiteSpace(step.Description))
        {
            sb.AppendLine();
            sb.AppendLine(step.Description);
            sb.AppendLine();
        }

        sb.AppendLine($"![{step.Title}]({figureReference})");
        sb.AppendLine();
        sb.AppendLine("```{=latex}");
        sb.AppendLine("\\end{keepstep}");
        sb.AppendLine("```");
        sb.AppendLine();
        return sb.ToString();
    }

    internal string BuildAugmentedBody(MaterialSource src, Dictionary<string, string> sectionsByKey, ILogger logger)
    {
        return DiagramMarkers.Substitute(src.BodyMarkdown, key =>
        {
            if (sectionsByKey.TryGetValue(key, out var section))
                return section;
            logger.LogWarning("Unknown diagram key '{Key}' referenced in {Url}", key, src.RouteUrl);
            return null; // Drop marker line for unknown keys
        });
    }

    /// <summary>
    /// Copies every image the body references into <paramref name="workDir"/> and
    /// rewrites the references to point at those copies.
    /// </summary>
    /// <remarks>
    /// Pandoc writes an image path into the LaTeX verbatim and never moves the file.
    /// Tectonic then runs with its working directory set to <paramref name="workDir"/>,
    /// so a path such as <c>media/figure-1.png</c> resolves against the work directory
    /// rather than against the document, and graphicx cannot find it. Staging the file
    /// under a name that is valid where Tectonic will look for it is what closes that gap.
    ///
    /// Copies land flat in <c>media/</c> instead of mirroring the original tree, so a
    /// reference that climbs out of the document's directory gets handled by the same
    /// code as one that does not, and nothing lands outside the work directory.
    /// </remarks>
    internal string StageMedia(MaterialSource src, string workDir, string markdown, ILogger logger)
    {
        if (src.MediaPaths.Count == 0)
            return markdown;

        var stagedByReference = new Dictionary<string, string>(StringComparer.Ordinal);
        var mediaDir = Path.Combine(workDir, "media");
        Directory.CreateDirectory(mediaDir);

        foreach (var asset in src.MediaPaths)
        {
            var stagedName = StagedMediaName(asset.SourcePath);
            File.Copy(asset.SourcePath, Path.Combine(mediaDir, stagedName), overwrite: true);
            stagedByReference[asset.Reference] = $"media/{stagedName}";
            logger.LogDebug("Staged {Source} as media/{Name} for {Url}",
                asset.SourcePath, stagedName, src.RouteUrl);
        }

        string Rewrite(Match match)
        {
            var group = match.Groups["path"];
            if (!stagedByReference.TryGetValue(group.Value, out var staged))
                return match.Value;

            // Replace only the captured path, leaving alt text, titles and any
            // angle brackets around the path exactly as the author wrote them.
            var start = group.Index - match.Index;
            return match.Value[..start] + staged + match.Value[(start + group.Length)..];
        }

        // Match over the whole document rather than splitting at code spans. An alt
        // text may contain inline code, and splitting would cut the image match in
        // two even though the path itself sits outside the code span. Skip a match
        // only when the match start or its path lies inside code.
        var rewritten = ReplaceImagesOutsideCode(markdown, MarkdownImage, Rewrite);
        return ReplaceImagesOutsideCode(rewritten, ImgSrc, Rewrite);
    }

    private static string ReplaceImagesOutsideCode(string text, Regex pattern, MatchEvaluator rewrite)
    {
        var fenced = DiagramMarkers.GetFencedRanges(text, includeDelimiters: true);
        var excluded = GetCodeRanges(text, fenced);
        if (excluded.Count == 0)
            return pattern.Replace(text, rewrite);

        return pattern.Replace(text, match =>
        {
            var path = match.Groups["path"];
            if (IsInRanges(match.Index, excluded) || IsInRanges(path.Index, excluded))
                return match.Value;
            if (OverlapsAnyRange(match.Index, match.Index + match.Length, fenced))
                return match.Value;
            return rewrite(match);
        });
    }

    private static List<(int start, int end)> GetCodeRanges(
        string markdown, List<(int start, int end)> fenced)
    {
        if (fenced.Count == 0)
            return GetInlineCodeRanges(markdown);

        var ranges = new List<(int start, int end)>(fenced);
        var last = 0;
        foreach (var (start, end) in fenced)
        {
            if (start > last)
            {
                foreach (var inline in GetInlineCodeRanges(markdown[last..start]))
                    ranges.Add((last + inline.start, last + inline.end));
            }
            last = end;
        }
        if (last < markdown.Length)
        {
            foreach (var inline in GetInlineCodeRanges(markdown[last..]))
                ranges.Add((last + inline.start, last + inline.end));
        }
        return ranges;
    }

    private static bool IsInRanges(int position, List<(int start, int end)> ranges)
    {
        foreach (var (start, end) in ranges)
        {
            if (position >= start && position < end)
                return true;
        }
        return false;
    }

    private static bool OverlapsAnyRange(int start, int end, List<(int start, int end)> ranges)
    {
        foreach (var (rangeStart, rangeEnd) in ranges)
        {
            if (start < rangeEnd && rangeStart < end)
                return true;
        }
        return false;
    }

    private static string StripCode(string markdown)
    {
        var sb = new StringBuilder(markdown.Length);
        var fenced = DiagramMarkers.GetFencedRanges(markdown, includeDelimiters: true);
        var last = 0;
        foreach (var (start, end) in fenced)
        {
            if (start > last)
                AppendWithoutInlineCode(sb, markdown[last..start]);
            last = end;
        }
        if (last < markdown.Length)
            AppendWithoutInlineCode(sb, markdown[last..]);
        return sb.ToString();
    }

    private static void AppendWithoutInlineCode(StringBuilder sb, string segment)
    {
        var inline = GetInlineCodeRanges(segment);
        var last = 0;
        foreach (var (start, end) in inline)
        {
            if (start > last)
                sb.Append(segment, last, start - last);
            last = end;
        }
        if (last < segment.Length)
            sb.Append(segment, last, segment.Length - last);
    }

    /// <summary>
    /// CommonMark backtick-run-aware inline code span scanner. Handles multi-backtick
    /// delimiters (e.g. ``code`` or ```code```), ignores backslash-escaped opening
    /// backticks, skips fenced backtick openers (including container-nested ones),
    /// and never crosses blank lines (or any newline when multiline spans are disabled
    /// or the delimiter run has three or more backticks).
    /// </summary>
    internal static List<(int start, int end)> GetInlineCodeRanges(string text, bool allowMultiline = true)
    {
        var ranges = new List<(int, int)>();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '`')
            {
                var backslashes = 0;
                for (var b = i - 1; b >= 0 && text[b] == '\\'; b--)
                    backslashes++;
                if (backslashes % 2 == 1)
                {
                    i++;
                    continue;
                }

                var openStart = i;
                while (i < text.Length && text[i] == '`')
                    i++;
                var tickLen = i - openStart;

                // Fenced code block openers (3+ backticks preceded only by whitespace
                // or container prefixes, with no backticks on the rest of that line)
                // are never inline code spans.
                if (tickLen >= 3 && IsFencedBacktickOpener(text, openStart, i))
                    continue;

                var search = i;
                var closed = false;
                while (search < text.Length)
                {
                    if (text[search] == '`')
                    {
                        var closeStart = search;
                        while (search < text.Length && text[search] == '`')
                            search++;
                        if (search - closeStart == tickLen)
                        {
                            ranges.Add((openStart, search));
                            i = search;
                            closed = true;
                            break;
                        }
                    }
                    else if (text[search] == '\n')
                    {
                        // Never allow 3+ backtick runs to match across newlines (prevents
                        // container-nested fences from masquerading as inline code), and
                        // disallow any newline crossing when multiline spans are disabled.
                        if (!allowMultiline || tickLen >= 3)
                            break;

                        var next = search + 1;
                        while (next < text.Length && (text[next] == ' ' || text[next] == '\t' || text[next] == '>'))
                            next++;
                        if (next < text.Length && text[next] == '\r')
                            next++;
                        if (next < text.Length && text[next] == '\n')
                            break;
                        search++;
                    }
                    else
                    {
                        search++;
                    }
                }

                if (!closed)
                    continue;
            }
            else
            {
                i++;
            }
        }
        return ranges;
    }

    private static bool IsFencedBacktickOpener(string text, int openStart, int afterTicks)
    {
        var lineStart = openStart;
        while (lineStart > 0 && text[lineStart - 1] != '\n')
            lineStart--;

        if (!IsContainerPrefixOnly(text, lineStart, openStart))
            return false;

        for (var k = afterTicks; k < text.Length && text[k] != '\n' && text[k] != '\r'; k++)
        {
            if (text[k] == '`')
                return false;
        }

        return true;
    }

    private static bool IsContainerPrefixOnly(string text, int start, int end)
    {
        var k = start;
        while (k < end)
        {
            while (k < end && (text[k] == ' ' || text[k] == '\t'))
                k++;
            if (k >= end)
                return true;

            // Blockquote marker: '>' (optional trailing whitespace)
            if (text[k] == '>')
            {
                k++;
                continue;
            }

            // Unordered list marker ('-', '+', '*') or Pandoc definition list marker (':')
            // followed by horizontal whitespace.
            if ((text[k] == '-' || text[k] == '+' || text[k] == '*' || text[k] == ':') &&
                k + 1 < end && (text[k + 1] == ' ' || text[k + 1] == '\t'))
            {
                k += 2;
                continue;
            }

            // Ordered list marker: 1-9 ASCII digits (or Pandoc '#' auto-number)
            // followed by '.' or ')' and horizontal whitespace.
            if (text[k] == '#' &&
                k + 2 < end && (text[k + 1] == '.' || text[k + 1] == ')') &&
                (text[k + 2] == ' ' || text[k + 2] == '\t'))
            {
                k += 3;
                continue;
            }

            if (char.IsAsciiDigit(text[k]))
            {
                var digitsStart = k;
                while (k < end && char.IsAsciiDigit(text[k]) && k - digitsStart < 9)
                    k++;
                if (k + 1 < end && (text[k] == '.' || text[k] == ')') &&
                    (text[k + 1] == ' ' || text[k + 1] == '\t'))
                {
                    k += 2;
                    continue;
                }
                return false;
            }

            return false;
        }

        return true;
    }

    private static string ReplaceOutsideRanges(
        string text,
        IReadOnlyList<(int start, int end)> excludedRanges,
        Func<string, string> transform)
    {
        if (excludedRanges.Count == 0)
            return transform(text);

        var sb = new StringBuilder(text.Length);
        var lastIndex = 0;
        foreach (var (start, end) in excludedRanges)
        {
            if (start > lastIndex)
                sb.Append(transform(text[lastIndex..start]));
            sb.Append(text, start, end - start);
            lastIndex = end;
        }
        if (lastIndex < text.Length)
            sb.Append(transform(text[lastIndex..]));
        return sb.ToString();
    }

    private static readonly char[] LatexSpecialChars = ['\\', '{', '}', '&', '%', '$', '#', '_', '~', '^'];

    internal static string EscapeLatex(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\textbackslash{}"); break;
                case '{': sb.Append(@"\{"); break;
                case '}': sb.Append(@"\}"); break;
                case '&': sb.Append(@"\&"); break;
                case '%': sb.Append(@"\%"); break;
                case '$': sb.Append(@"\$"); break;
                case '#': sb.Append(@"\#"); break;
                case '_': sb.Append(@"\_"); break;
                case '~': sb.Append(@"\textasciitilde{}"); break;
                case '^': sb.Append(@"\textasciicircum{}"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    internal static string? BuildSanitizedPdfVariablesMetadataYaml(string fmBlock)
    {
        if (string.IsNullOrEmpty(fmBlock))
            return null;

        var match = FrontMatterBlock.Match(fmBlock);
        if (!match.Success)
            return null;

        var yaml = new YamlStream();
        try
        {
            using var reader = new StringReader(match.Groups["yaml"].Value);
            yaml.Load(reader);
        }
        catch
        {
            return null;
        }

        if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is not YamlMappingNode root)
            return null;

        if (!TryGetMappingChild(root, "pdf", out var pdfNode) || pdfNode is not YamlMappingNode pdfMap)
            return null;

        if (!TryGetMappingChild(pdfMap, "variables", out var varsNode) ||
            varsNode is not YamlMappingNode varsMap ||
            varsMap.Children.Count == 0)
            return null;

        EscapeYamlNode(varsMap);

        var sanitizedRoot = new YamlMappingNode(
            new YamlScalarNode("pdf"),
            new YamlMappingNode(new YamlScalarNode("variables"), varsMap));
        var sanitizedStream = new YamlStream(new YamlDocument(sanitizedRoot));

        using var writer = new StringWriter();
        sanitizedStream.Save(writer, assignAnchors: false);
        var serialized = writer.ToString().Replace("\r\n", "\n");
        if (serialized.EndsWith("...\n", StringComparison.Ordinal))
            serialized = serialized[..^"...\n".Length];
        if (!serialized.EndsWith('\n'))
            serialized += "\n";

        return serialized;
    }

    internal static string EscapeLatexOutsideInlineCode(string value)
    {
        var fenced = DiagramMarkers.GetFencedRanges(value, includeDelimiters: true);
        if (fenced.Count == 0)
            return ReplaceOutsideRanges(value, GetInlineCodeRanges(value, allowMultiline: false), EscapeLatex);

        // Escape fenced code blocks completely so raw LaTeX fences (such as
        // ```{=latex} ... ```) inside YAML literal scalars cannot bypass escaping.
        // Only single-line inline code spans are exempted from LaTeX escaping so
        // container-nested fences and multi-line block breaks can never slip through.
        var sb = new StringBuilder(value.Length);
        var last = 0;
        foreach (var (start, end) in fenced)
        {
            if (start > last)
            {
                var segment = value[last..start];
                sb.Append(ReplaceOutsideRanges(segment, GetInlineCodeRanges(segment, allowMultiline: false), EscapeLatex));
            }
            sb.Append(EscapeLatex(value[start..end]));
            last = end;
        }
        if (last < value.Length)
        {
            var segment = value[last..];
            sb.Append(ReplaceOutsideRanges(segment, GetInlineCodeRanges(segment, allowMultiline: false), EscapeLatex));
        }
        return sb.ToString();
    }

    private static bool EscapeYamlNode(YamlNode node)
    {
        switch (node)
        {
            case YamlScalarNode scalar:
                if (string.IsNullOrEmpty(scalar.Value))
                    return false;

                if (scalar.Style == ScalarStyle.Plain &&
                    (bool.TryParse(scalar.Value, out _) ||
                     string.Equals(scalar.Value, "null", StringComparison.OrdinalIgnoreCase) ||
                     scalar.Value == "~"))
                    return false;

                if (scalar.Value.IndexOfAny(LatexSpecialChars) < 0)
                    return false;

                var escaped = EscapeLatexOutsideInlineCode(scalar.Value);
                if (string.Equals(escaped, scalar.Value, StringComparison.Ordinal))
                    return false;

                scalar.Value = escaped;
                scalar.Style = escaped.IndexOfAny(['\r', '\n']) >= 0
                    ? ScalarStyle.DoubleQuoted
                    : ScalarStyle.SingleQuoted;
                return true;

            case YamlMappingNode mapping:
                var mapChanged = false;
                foreach (var entry in mapping.Children)
                    mapChanged |= EscapeYamlNode(entry.Value);
                return mapChanged;

            case YamlSequenceNode sequence:
                var seqChanged = false;
                foreach (var item in sequence.Children)
                    seqChanged |= EscapeYamlNode(item);
                return seqChanged;

            default:
                return false;
        }
    }

    private static bool TryGetMappingChild(YamlMappingNode mapping, string key, out YamlNode? value)
    {
        foreach (var entry in mapping.Children)
        {
            if (entry.Key is YamlScalarNode scalar &&
                string.Equals(scalar.Value, key, StringComparison.OrdinalIgnoreCase))
            {
                value = entry.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    /// <summary>
    /// Builds the file name a staged copy gets: a short hash of the source path,
    /// which keeps same-named files from different directories apart, followed by
    /// a name stripped of everything LaTeX finds awkward. Interior dots go too,
    /// since graphicx picks an image's format from the last one it sees.
    /// </summary>
    private static string StagedMediaName(string sourcePath)
    {
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(sourcePath))).ToLowerInvariant()[..8];

        var extension = Path.GetExtension(sourcePath);
        var name = new StringBuilder(Path.GetFileNameWithoutExtension(sourcePath));
        for (var i = 0; i < name.Length; i++)
            if (!char.IsAsciiLetterOrDigit(name[i]) && name[i] is not ('_' or '-'))
                name[i] = '-';

        return $"{hash}-{name}{extension}";
    }

    private void UpdateFallbackResult(MaterialSource src, string? detail = null)
    {
        var hasFallback = !string.IsNullOrWhiteSpace(src.FrontMatter.DownloadLink);
        var diagnostic = hasFallback
            ? "Fallback available after generation failure"
            : "No download available after generation failure";
        if (!string.IsNullOrWhiteSpace(detail))
            diagnostic += $": {detail}";

        _manifest.SetResult(src.RouteUrl, new PdfGenerationResult
        {
            Status = PdfGenerationStatus.Failed,
            RelativeUrl = null,
            Diagnostic = diagnostic
        });
    }

    private (List<MediaAsset> Resolved, List<string> Unresolved) ResolveMediaPaths(
        string sourceFile, string body)
    {
        // Code samples that happen to contain image syntax are prose about Markdown,
        // not pictures to stage, and a made-up path inside one would otherwise fail
        // the document. Drop code before looking for references.
        var prose = StripCode(body);

        var references = ImgSrc.Matches(prose).Select(match => match.Groups["path"].Value)
            .Concat(MarkdownImage.Matches(prose).Select(match => match.Groups["path"].Value));
        var resolved = new List<MediaAsset>();
        var seenReferences = new HashSet<string>(StringComparer.Ordinal);
        var unresolved = new List<string>();
        var sourceDirectory = Path.GetDirectoryName(sourceFile)!;
        var canonicalWwwroot = ResolveCanonicalPath(Path.Combine(_contentRoot, "wwwroot"))
            ?? Path.GetFullPath(Path.Combine(_contentRoot, "wwwroot"));
        var canonicalContentRoot = ResolveCanonicalPath(_contentRoot)
            ?? Path.GetFullPath(_contentRoot);
        var wwwrootRoot = EnsureTrailingSeparator(canonicalWwwroot);
        var contentRoot = EnsureTrailingSeparator(canonicalContentRoot);
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (var reference in references)
        {
            if (!seenReferences.Add(reference))
                continue;

            var rawDecoded = Uri.UnescapeDataString(reference).Replace('\\', '/');
            var strippedDecoded = Uri.UnescapeDataString(reference.Split('#', '?')[0]).Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(strippedDecoded))
                continue;

            // Reject UNC / protocol-relative paths (//...) and Windows drive-letter paths (C:/..., C:\...).
            if (strippedDecoded.StartsWith("//", StringComparison.Ordinal) ||
                WindowsDrivePath.IsMatch(strippedDecoded))
            {
                unresolved.Add(reference);
                continue;
            }

            // Remote images are never fetched, so they cannot be staged either.
            // Guard leading '/' so POSIX root-relative paths resolve against wwwroot.
            if (!strippedDecoded.StartsWith('/') &&
                Uri.TryCreate(strippedDecoded, UriKind.Absolute, out var uri) &&
                (!uri.IsFile || strippedDecoded.StartsWith("file:", StringComparison.OrdinalIgnoreCase)))
            {
                unresolved.Add(reference);
                continue;
            }

            IEnumerable<(string FullPath, string AllowedRoot)> CandidatesFor(string path) => path.StartsWith('/')
                ? [(Path.GetFullPath(Path.Combine(_contentRoot, "wwwroot", path.TrimStart('/'))), wwwrootRoot)]
                : [
                    (Path.GetFullPath(Path.Combine(sourceDirectory, path)), contentRoot),
                    (Path.GetFullPath(Path.Combine(_contentRoot, "wwwroot", path)), contentRoot)
                ];

            // Try the full decoded path first (supporting literal '#' in local filenames
            // such as "my figure #1.final.png"), then fall back to stripping query/fragment.
            var candidates = string.Equals(rawDecoded, strippedDecoded, StringComparison.Ordinal)
                ? CandidatesFor(strippedDecoded)
                : CandidatesFor(rawDecoded).Concat(CandidatesFor(strippedDecoded));

            string? match = null;
            foreach (var candidate in candidates)
            {
                var canonicalCandidate = ResolveCanonicalPath(candidate.FullPath);
                if (canonicalCandidate is null)
                    continue;
                if (!canonicalCandidate.StartsWith(candidate.AllowedRoot, pathComparison))
                    continue;
                if (File.Exists(canonicalCandidate))
                {
                    match = canonicalCandidate;
                    break;
                }
            }

            if (match is null)
                unresolved.Add(reference);
            else
                resolved.Add(new MediaAsset(reference, match));
        }

        return (resolved.OrderBy(asset => asset.SourcePath, StringComparer.Ordinal).ToList(),
            unresolved);
    }

    /// <summary>
    /// Resolves symlinks across every existing path component (both ancestor directories
    /// and the leaf entry) so containment checks cannot be bypassed by file or directory symlinks.
    /// Returns null if a symlink loop or I/O error prevents canonicalization.
    /// </summary>
    internal static string? ResolveCanonicalPath(string path)
    {
        const int maxSymlinkHops = 40;
        var current = Path.GetFullPath(path);
        var hops = 0;

        while (true)
        {
            var root = Path.GetPathRoot(current);
            if (string.IsNullOrEmpty(root))
                return current;

            var remainder = current[root.Length..];
            var segments = remainder.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);

            var prefix = root;
            var restarted = false;

            for (var i = 0; i < segments.Length; i++)
            {
                var next = Path.Combine(prefix, segments[i]);
                FileSystemInfo? fsi = null;
                string? linkTarget;
                try
                {
                    if (File.Exists(next))
                    {
                        fsi = new FileInfo(next);
                    }
                    else if (Directory.Exists(next))
                    {
                        fsi = new DirectoryInfo(next);
                    }
                    else
                    {
                        var fi = new FileInfo(next);
                        if (fi.LinkTarget is not null)
                        {
                            fsi = fi;
                        }
                        else
                        {
                            var di = new DirectoryInfo(next);
                            if (di.LinkTarget is not null)
                                fsi = di;
                        }
                    }

                    linkTarget = fsi?.LinkTarget;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return null;
                }

                if (fsi is null)
                {
                    prefix = next;
                    for (var j = i + 1; j < segments.Length; j++)
                        prefix = Path.Combine(prefix, segments[j]);
                    return Path.GetFullPath(prefix);
                }

                if (linkTarget is not null)
                {
                    if (++hops > maxSymlinkHops)
                        return null;

                    string target;
                    try
                    {
                        var resolved = fsi.ResolveLinkTarget(returnFinalTarget: false);
                        target = resolved is not null
                            ? resolved.FullName
                            : Path.IsPathRooted(linkTarget)
                                ? Path.GetFullPath(linkTarget)
                                : Path.GetFullPath(Path.Combine(prefix, linkTarget));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return null;
                    }

                    for (var j = i + 1; j < segments.Length; j++)
                        target = Path.Combine(target, segments[j]);

                    current = Path.GetFullPath(target);
                    restarted = true;
                    break;
                }

                prefix = next;
            }

            if (!restarted)
                return Path.GetFullPath(prefix);
        }
    }

    private static string EnsureTrailingSeparator(string fullPath) =>
        fullPath.EndsWith(Path.DirectorySeparatorChar) || fullPath.EndsWith(Path.AltDirectorySeparatorChar)
            ? fullPath
            : fullPath + Path.DirectorySeparatorChar;

    /// <summary>
    /// Splits the material directory into documents this pipeline generates and documents
    /// a frontmatter <c>downloadLink</c> exempts from generation.
    /// </summary>
    private (List<MaterialSource> Sources, List<MaterialSource> External) DiscoverSources(ILogger logger)
    {
        var sources = new List<MaterialSource>();
        var external = new List<MaterialSource>();
        var dir = _materialsDirectory;
        if (!Directory.Exists(dir))
        {
            logger.LogWarning("Materials directory not found: {Dir}", dir);
            return (sources, external);
        }

        var deser = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();

        var files = _materialFiles ?? Directory.EnumerateFiles(
            dir, "*.md", SearchOption.AllDirectories).ToArray();
        foreach (var file in files.Select(Path.GetFullPath)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            try
            {
                var raw = File.ReadAllText(file);

                // Parse frontmatter
                var (fm, bodyStart) = ParseFrontMatter<MarkdownFrontMatter>(raw, deser);
                if (fm is null)
                {
                    logger.LogWarning("Cannot parse frontmatter from {File}", file);
                    continue;
                }

                if (fm.IsDraft && !_includeDrafts)
                {
                    logger.LogDebug("Skipping draft: {File}", file);
                    continue;
                }

                var relativePath = Path.GetRelativePath(dir, file);
                var relativeWithoutExtension = Path.ChangeExtension(relativePath, null)!
                    .Replace('\\', '/');
                var routeUrl = MaterialRouteUrlFor(relativeWithoutExtension);
                var slug = MaterialSlugFor(relativeWithoutExtension);

                var body = bodyStart > 0 ? raw[bodyStart..] : raw;
                var (media, unresolvedMedia) = ResolveMediaPaths(file, body);

                var source = new MaterialSource
                {
                    RouteUrl = routeUrl,
                    Slug = slug,
                    SourcePath = file,
                    RawMarkdown = raw,
                    FrontMatter = fm,
                    BodyStart = bodyStart,
                    MediaPaths = media,
                    UnresolvedMedia = unresolvedMedia
                };

                // A declared downloadLink overrides the native PDF. That document owns its
                // own download, so this pipeline does not generate an artifact for it.
                if (!_includeExternalDownloads && !string.IsNullOrWhiteSpace(fm.DownloadLink))
                {
                    logger.LogDebug("Exempt from generation, downloadLink declared: {File}", file);
                    external.Add(source);
                    continue;
                }

                sources.Add(source);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to parse {File}", file);
            }
        }

        var duplicate = sources.Concat(external)
            .GroupBy(m => m.Slug, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
        {
            var paths = string.Join(" and ", duplicate.Select(m => m.SourcePath));
            throw new InvalidOperationException(
                $"Two materials share the file name '{duplicate.Key}': {paths}. Rename one of them.");
        }

        logger.LogInformation("Discovered {Count} non-draft materials, {External} exempt",
            sources.Count, external.Count);
        return (sources, external);
    }

    /// <summary>
    /// The article route for a raw material path. The path is relative to the
    /// materials directory and has no extension. One trailing <c>/index</c> is
    /// removed, then the final segment is returned. The site, the feed, and this
    /// pipeline apply the same rule to a raw path.
    /// </summary>
    public static string MaterialRouteUrlFor(string relativePathWithoutExtension) =>
        RouteName(relativePathWithoutExtension);

    /// <summary>
    /// The PDF slug for a raw material path. It is the route with edge hyphens
    /// trimmed. The PDF cache and file name use this value.
    /// </summary>
    public static string MaterialSlugFor(string relativePathWithoutExtension) =>
        Normalize(MaterialRouteUrlFor(relativePathWithoutExtension));

    /// <summary>
    /// Removes one trailing <c>/index</c> and returns the final segment. Use this
    /// only for a raw path. An already parsed post URL needs the last segment
    /// alone, because the library already removed its <c>/index</c>.
    /// </summary>
    private static string RouteName(string relativePathWithoutExtension)
    {
        var route = relativePathWithoutExtension.Replace('\\', '/');
        if (route.EndsWith("/index", StringComparison.Ordinal))
            route = route[..^"/index".Length];
        var slash = route.LastIndexOf('/');
        return slash >= 0 ? route[(slash + 1)..] : route;
    }

    internal async Task<string> ComputeFingerprintAsync(MaterialSource src, CancellationToken ct)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();

        // Hash inputs as sorted, length-framed tuples
        void HashBytes(byte[] data)
        {
            var len = BitConverter.GetBytes(data.Length);
            sha.TransformBlock(len, 0, 4, len, 0);
            sha.TransformBlock(data, 0, data.Length, data, 0);
        }

        void HashString(string s) => HashBytes(Encoding.UTF8.GetBytes(s));

        void HashEntry(string logicalPath, byte[] data)
        {
            HashString(logicalPath.Replace('\\', '/'));
            HashBytes(data);
        }

        HashEntry("generator-schema", Encoding.UTF8.GetBytes(
            ToolchainManifest.GeneratorSchemaVersion.ToString()));
        HashEntry($"source/{src.RouteUrl}.md", Encoding.UTF8.GetBytes(src.RawMarkdown));

        // Template + partials
        var tmplName = src.FrontMatter.Pdf?.Template ?? "default";
        if (!ValidTemplate.IsMatch(tmplName))
            throw new InvalidOperationException($"Invalid PDF template name '{tmplName}'.");

        var baseDir = Path.Combine(_toolchain.TemplatesPath, tmplName);
        if (!Directory.Exists(baseDir) ||
            !File.Exists(Path.Combine(baseDir, "template.latex")))
            throw new DirectoryNotFoundException($"PDF template '{tmplName}' was not found.");

        foreach (var f in Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories)
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(baseDir, f);
            HashEntry($"template/{tmplName}/{rel}", await File.ReadAllBytesAsync(f, ct));
        }

        // Toolchain manifest
        HashEntry("toolchain-manifest", Encoding.UTF8.GetBytes(
            ToolchainManifest.Current.ToFingerprintJson()));

        // package-lock.json
        var lockPath = _toolchain.PackageLockPath;
        if (File.Exists(lockPath))
            HashEntry("package-lock.json", await File.ReadAllBytesAsync(lockPath, ct));

        // Mermaid config and the page CSS that pins the label boxes opaque
        var mmdcPath = _toolchain.MermaidConfigPath;
        if (File.Exists(mmdcPath))
            HashEntry(".mmdc.json", await File.ReadAllBytesAsync(mmdcPath, ct));

        var mermaidCssPath = Path.Combine(Path.GetDirectoryName(mmdcPath)!, "mermaid.css");
        if (File.Exists(mermaidCssPath))
            HashEntry("mermaid.css", await File.ReadAllBytesAsync(mermaidCssPath, ct));

        // Media paths (sorted, one entry per distinct file)
        var mediaPathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        foreach (var m in src.MediaPaths.Select(asset => asset.SourcePath)
                     .Distinct(mediaPathComparer)
                     .OrderBy(x => x, StringComparer.Ordinal))
            HashEntry($"media/{Path.GetRelativePath(_contentRoot, m)}",
                await File.ReadAllBytesAsync(m, ct));

        // Shared assets
        var sharedDir = Path.Combine(_toolchain.TemplatesPath, "_shared");
        if (Directory.Exists(sharedDir))
        {
            foreach (var f in Directory.EnumerateFiles(sharedDir, "*", SearchOption.AllDirectories)
                         .OrderBy(f => f, StringComparer.Ordinal))
            {
                var rel = Path.GetRelativePath(sharedDir, f);
                HashEntry($"shared/{rel}", await File.ReadAllBytesAsync(f, ct));
            }
        }

        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    public static (T? fm, int bodyStart) ParseFrontMatter<T>(string raw, IDeserializer deser) where T : class
    {
        var match = FrontMatterBlock.Match(raw);
        if (!match.Success)
            return (null, 0);

        try
        {
            var fm = deser.Deserialize<T>(match.Groups["yaml"].Value);
            return (fm, match.Length);
        }
        catch
        {
            return (null, 0);
        }
    }

    private static string Normalize(string s) =>
        s.Replace("/", "-").Replace("\\", "-").Trim('-');

    private static async Task<string?> ReadHeadAsync(string path, int n)
    {
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buf = new byte[n];
            var r = await fs.ReadAsync(buf);
            return Encoding.UTF8.GetString(buf, 0, r);
        }
        catch { return null; }
    }

    private static string Truncate(string s, int n) =>
        s.Length <= n ? s : s[..n] + "...";

    private void LogSummary(ILogger logger, int total, TimeSpan elapsed)
    {
        var results = _manifest.AllResults;

        int gen = 0, cached = 0, external = 0, fallback = 0, unavailable = 0;
        foreach (var r in results.Values)
        {
            if (r.Status == PdfGenerationStatus.Generated) gen++;
            else if (r.Status == PdfGenerationStatus.Cached) cached++;
            else if (r.Status == PdfGenerationStatus.External) external++;
            else if (r.Status == PdfGenerationStatus.Failed)
            {
                if (r.Diagnostic?.StartsWith("Fallback available", StringComparison.Ordinal) == true) fallback++;
                else unavailable++;
            }
        }

        logger.LogInformation(
            "PDF gen: {T} docs, {G} gen, {C} cached, {X} external, {F} fallback, {U} unavailable [{E}]",
            total, gen, cached, external, fallback, unavailable, elapsed);

        if (fallback > 0 || unavailable > 0)
        {
            foreach (var (url, r) in results)
                if (r.Status == PdfGenerationStatus.Failed)
                    logger.LogWarning("  {Url}: {Diag}", url, r.Diagnostic);
        }

        // GitHub step summary (opt-in via PdfGeneratorOptions.WriteGitHubStepSummary)
        var stepSum = _writeGitHubStepSummary
            ? _getEnvironmentVariable("GITHUB_STEP_SUMMARY")
            : null;
        if (!string.IsNullOrWhiteSpace(stepSum))
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("## PDF Generation Results");
                sb.AppendLine();
                sb.AppendLine("| Status | Count |");
                sb.AppendLine("|--------|-------|");
                sb.AppendLine($"| ✅ Generated | {gen} |");
                sb.AppendLine($"| 💾 Cached | {cached} |");
                sb.AppendLine($"| 🔗 External | {external} |");
                sb.AppendLine($"| ⚠️ Fallback | {fallback} |");
                sb.AppendLine($"| ❌ Unavailable | {unavailable} |");
                sb.AppendLine();
                if (fallback > 0 || unavailable > 0)
                {
                    sb.AppendLine("### Details");
                    sb.AppendLine("| Post | Status |");
                    sb.AppendLine("|------|--------|");
                    foreach (var (url, r) in results)
                    {
                        if (r.Status == PdfGenerationStatus.Failed)
                        {
                            var diag = (r.Diagnostic ?? "unknown").Replace("|", "\\|");
                            sb.AppendLine($"| {url} | {diag} |");
                        }
                    }
                }
                File.AppendAllText(stepSum, sb.ToString());
            }
            catch { }
        }
    }
}
