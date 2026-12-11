using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace RensMarkdownTemplates.Services;

/// <summary>
/// Renders Mermaid definitions as PDF vector assets using pinned mermaid-cli.
/// </summary>
public interface IMermaidRenderer
{
    Task<bool> RenderToPdfAsync(string mermaidDefinition, string outputPdfPath,
        string inputFile, ILogger logger, CancellationToken ct = default);
    bool IsAvailable { get; }
}

public class MermaidRenderer : IMermaidRenderer
{
    internal const string NoSandboxEnvironmentVariable = "MERMAID_NO_SANDBOX";
    internal const string CiEnvironmentVariable = "CI";

    private readonly IProcessRunner _processRunner;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly string _mmdcPath;
    private readonly string _configPath;
    private readonly string _cssPath;
    private readonly string _puppeteerConfigPath;
    private readonly string _nodePath;
    private readonly string _puppeteerCache;

    public MermaidRenderer(
        IToolchainProvider toolchain,
        IProcessRunner processRunner,
        Func<string, string?>? getEnvVar = null)
    {
        _processRunner = processRunner;
        _getEnvironmentVariable = getEnvVar ?? Environment.GetEnvironmentVariable;

        // Platform-independent entry point
        _mmdcPath = Path.Combine(toolchain.NodeModulesPath, "@mermaid-js", "mermaid-cli", "src", "cli.js");
        _configPath = toolchain.MermaidConfigPath;
        _cssPath = Path.Combine(Path.GetDirectoryName(_configPath)!, "mermaid.css");
        _puppeteerConfigPath = toolchain.PuppeteerConfigPath;
        _puppeteerCache = toolchain.PuppeteerCachePath;

        _nodePath = FindNode();
    }

    public bool IsAvailable => File.Exists(_nodePath) && File.Exists(_mmdcPath);

    internal static bool ShouldDisableSandbox(Func<string, string?> getEnvVar) =>
        PdfGeneratorService.IsEnabled(getEnvVar(NoSandboxEnvironmentVariable)) ||
        PdfGeneratorService.IsEnabled(getEnvVar(CiEnvironmentVariable));

    public async Task<bool> RenderToPdfAsync(string mermaidDefinition, string outputPdfPath,
        string inputFile, ILogger logger, CancellationToken ct = default)
    {
        if (!IsAvailable)
        {
            logger.LogWarning("Mermaid CLI unavailable. Node={Node} Mmdc={Mmdc}", _nodePath, _mmdcPath);
            return false;
        }

        if (string.IsNullOrWhiteSpace(mermaidDefinition))
        {
            logger.LogWarning("Empty Mermaid definition treated as failure");
            return false;
        }

        string? temporaryPuppeteerConfig = null;
        try
        {
            await File.WriteAllTextAsync(inputFile, mermaidDefinition, ct);

            var args = new List<string>
            {
                _mmdcPath,
                "-i", inputFile,
                "-o", outputPdfPath,
                "-e", "pdf",
                "-c", _configPath,
                "--pdfFit"
            };

            if (ShouldDisableSandbox(_getEnvironmentVariable))
            {
                temporaryPuppeteerConfig = await WriteNoSandboxPuppeteerConfigAsync(
                    Path.GetDirectoryName(inputFile)!, _puppeteerConfigPath, ct);
                args.Add("-p");
                args.Add(temporaryPuppeteerConfig);
            }
            else if (File.Exists(_puppeteerConfigPath))
            {
                args.Add("-p");
                args.Add(_puppeteerConfigPath);
            }

            // The Mermaid CLI appends the page CSS to the end of the SVG. The
            // rule is scoped with the SVG id, so it ties a document's own
            // themeCSS on specificity and wins on source order.
            if (File.Exists(_cssPath))
            {
                args.Add("-C");
                args.Add(_cssPath);
            }
            else
            {
                logger.LogWarning(
                    "mermaid.css is missing at {Path}. Mermaid edge label boxes will be translucent",
                    _cssPath);
            }

            var env = new Dictionary<string, string?>
            {
                ["PUPPETEER_CACHE_DIR"] = _puppeteerCache
            };

            var result = await _processRunner.RunAsync(_nodePath, args.ToArray(),
                workingDirectory: Path.GetDirectoryName(inputFile),
                environmentVariables: env,
                timeoutMs: 60_000,
                ct: ct);

            if (result.TimedOut)
            {
                logger.LogWarning("Mermaid render timed out (60s)");
                return false;
            }

            if (result.ExitCode != 0)
            {
                logger.LogWarning("Mermaid CLI exit {Code}: {Err}",
                    result.ExitCode, Truncate(result.StdErr, 200));
                return false;
            }

            if (!File.Exists(outputPdfPath))
            {
                logger.LogWarning("Mermaid CLI produced no output");
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Mermaid render cancelled");
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Mermaid render failed");
            return false;
        }
        finally
        {
            if (temporaryPuppeteerConfig is not null && File.Exists(temporaryPuppeteerConfig))
            {
                try { File.Delete(temporaryPuppeteerConfig); } catch { }
            }
        }
    }

    private static async Task<string> WriteNoSandboxPuppeteerConfigAsync(
        string workDir, string baseConfigPath, CancellationToken ct)
    {
        JsonObject config;
        if (File.Exists(baseConfigPath))
        {
            var parsed = JsonNode.Parse(await File.ReadAllTextAsync(baseConfigPath, ct)) as JsonObject;
            config = parsed ?? new JsonObject();
        }
        else
        {
            config = new JsonObject();
        }

        var args = config["args"] as JsonArray ?? new JsonArray();
        config["args"] = args;

        foreach (var flag in new[] { "--no-sandbox", "--disable-setuid-sandbox" })
        {
            if (!args.Any(item => string.Equals(item?.GetValue<string>(), flag, StringComparison.Ordinal)))
                args.Add(flag);
        }

        var configPath = Path.Combine(workDir, $"puppeteer-no-sandbox-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(configPath, config.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true
        }), ct);
        return configPath;
    }

    private static string FindNode()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var candidate = Path.Combine(dir, OperatingSystem.IsWindows() ? "node.exe" : "node");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return OperatingSystem.IsWindows() ? "node.exe" : "node";
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "...";
}
