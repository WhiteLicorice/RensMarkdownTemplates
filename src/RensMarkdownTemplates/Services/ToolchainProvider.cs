using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using RensMarkdownTemplates;
using RensMarkdownTemplates.Models;
using Microsoft.Extensions.Logging;

namespace RensMarkdownTemplates.Services;

public interface IToolchainProvider
{
    Task<bool> BootstrapAsync(ILogger logger, CancellationToken ct = default);
    string RuntimeIdentifier { get; }
    bool IsSupported { get; }
    string? PandocPath { get; }
    string? TectonicPath { get; }
    string TectonicBundleUrl { get; }
    string TemplatesPath { get; }
    string MermaidConfigPath { get; }
    string OutputDirectory { get; }
    string CacheStateDirectory { get; }
    string WorkDirectory { get; }
    string PuppeteerCachePath { get; }
    string NodeModulesPath { get; }
    string PuppeteerConfigPath { get; }
    string PackageLockPath { get; }
}

public class ToolchainProvider : IToolchainProvider
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> BootstrapLocks = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static TimeSpan CrossProcessLockTimeout { get; set; } = TimeSpan.FromMinutes(2);

    private readonly string _artifactsDir;
    private readonly string _contentRoot;
    private readonly string _pipelineRoot;
    private readonly string _outputDirectory;
    private readonly Func<HttpClient> _httpClientFactory;

    public ToolchainProvider(string contentRootPath)
        : this(new PdfGeneratorOptions
        {
            ContentRoot = contentRootPath,
            PipelineRoot = contentRootPath
        })
    {
    }

    public ToolchainProvider(PdfGeneratorOptions options)
        : this(options, () => new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
    {
    }

    internal ToolchainProvider(PdfGeneratorOptions options, Func<HttpClient> httpClientFactory)
    {
        _contentRoot = Path.GetFullPath(options.ContentRoot);
        _pipelineRoot = Path.GetFullPath(options.PipelineRoot);
        _artifactsDir = options.ResolveArtifactsDirectory();
        _outputDirectory = options.ResolveOutputDirectory();
        _httpClientFactory = httpClientFactory;
    }

    public string RuntimeIdentifier =>
        OperatingSystem.IsWindows() ? "win-x64" :
        OperatingSystem.IsLinux() ? "linux-x64" :
        "unsupported";

    public bool IsSupported =>
        RuntimeIdentifier != "unsupported" &&
        RuntimeInformation.ProcessArchitecture == Architecture.X64;

    public string? PandocPath { get; private set; }
    public string? TectonicPath { get; private set; }

    public string TectonicBundleUrl => ToolchainManifest.Current.Tectonic.BundleUrl
        ?? throw new InvalidOperationException("The Tectonic bundle URL is not configured.");

    public string TemplatesPath => Path.Combine(_pipelineRoot, "templates");
    public string MermaidConfigPath => Path.Combine(_pipelineRoot, ".mmdc.json");
    public string NodeModulesPath => Path.Combine(_pipelineRoot, "node_modules");
    public string PuppeteerConfigPath => Path.Combine(_pipelineRoot, "puppeteer-config.json");
    public string PackageLockPath => Path.Combine(_pipelineRoot, "package-lock.json");
    public string OutputDirectory => _outputDirectory;
    public string CacheStateDirectory => Path.Combine(_artifactsDir, "material-pdfs", "state");
    public string WorkDirectory => Path.Combine(_artifactsDir, "material-pdfs", "work");
    public string PuppeteerCachePath => Path.Combine(_pipelineRoot, "artifacts", "puppeteer");

    public async Task<bool> BootstrapAsync(ILogger logger, CancellationToken ct = default)
    {
        if (!IsSupported)
        {
            logger.LogWarning("Unsupported platform: {Rid} / {Arch}",
                RuntimeIdentifier, RuntimeInformation.ProcessArchitecture);
            return false;
        }

        var rid = RuntimeIdentifier;

        try
        {
            var pandocOk = await BootstrapToolAsync("pandoc",
                ToolchainManifest.Current.Pandoc, rid, logger, ct);

            var tectonicOk = await BootstrapToolAsync("tectonic",
                ToolchainManifest.Current.Tectonic, rid, logger, ct);

            Directory.CreateDirectory(OutputDirectory);
            Directory.CreateDirectory(CacheStateDirectory);
            Directory.CreateDirectory(WorkDirectory);
            Directory.CreateDirectory(PuppeteerCachePath);

            if (pandocOk && tectonicOk)
                logger.LogInformation("Toolchain ready: Pandoc={P}, Tectonic={T}",
                    PandocPath, TectonicPath);
            else
                logger.LogWarning("Toolchain incomplete: Pandoc={P} Tectonic={T}",
                    pandocOk, tectonicOk);

            return pandocOk && tectonicOk;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Toolchain bootstrap failed");
            return false;
        }
    }

    internal async Task<bool> BootstrapToolAsync(string name, ToolInfo info, string rid,
        ILogger logger, CancellationToken ct)
    {
        if (!info.Archives.TryGetValue(rid, out var archive))
        {
            logger.LogWarning("No archive for {Tool}/{Rid}", name, rid);
            return false;
        }

        var versionDir = Path.GetFullPath(Path.Combine(_artifactsDir, "pdf-toolchain", name, info.Version, rid));
        var exePath = Path.GetFullPath(Path.Combine(versionDir, archive.ExecutablePath));
        var stagingRoot = Path.GetDirectoryName(versionDir)!;

        var toolLock = BootstrapLocks.GetOrAdd(versionDir, _ => new SemaphoreSlim(1, 1));
        await toolLock.WaitAsync(ct);

        FileStream? lockFile = null;
        string? partialPath = null;
        string? archivePath = null;
        string? tempDir = null;
        var moved = false;

        try
        {
            Directory.CreateDirectory(stagingRoot);
            var lockFilePath = GetLockFilePath(_artifactsDir, name, info.Version, rid);
            Directory.CreateDirectory(Path.GetDirectoryName(lockFilePath)!);
            lockFile = await AcquireLockFileAsync(lockFilePath, ct);

            // Check cache (re-checked inside in-process and cross-process locks so concurrent callers reuse completed bootstrap)
            if (IsExecutableReady(exePath))
            {
                EnsureExecutableMode(exePath);
                logger.LogDebug("Found cached {Tool} at {Path}", name, exePath);
                AssignToolPath(name, exePath);
                return true;
            }

            var runId = Guid.NewGuid().ToString("N")[..8];
            var ext = archive.Url.EndsWith(".zip") ? ".zip" : ".tar.gz";
            partialPath = Path.Combine(stagingRoot, $"{rid}.{runId}{ext}.partial");
            archivePath = Path.Combine(stagingRoot, $"{rid}.{runId}{ext}");
            tempDir = Path.Combine(stagingRoot, $"{rid}.tmp.{runId}");

            logger.LogInformation("Downloading {Tool} {Version}...", name, info.Version);

            bool downloaded = false;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var client = _httpClientFactory();
                    using var response = await client.GetAsync(archive.Url,
                        HttpCompletionOption.ResponseHeadersRead, ct);
                    response.EnsureSuccessStatusCode();

                    await using var src = await response.Content.ReadAsStreamAsync(ct);
                    await using var dst = File.Create(partialPath);
                    await src.CopyToAsync(dst, ct);
                    downloaded = true;
                    break;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Download attempt {A} timed out for {Tool}", attempt + 1, name);
                    if (attempt == 0) continue;
                }
                catch (Exception ex) when (attempt == 0)
                {
                    logger.LogWarning(ex, "Download attempt 1 failed for {Tool}, retrying", name);
                }
            }

            if (!downloaded)
            {
                logger.LogWarning("Failed to download {Tool} after retries", name);
                return false;
            }

            // Verify SHA-256
            var hash = await ComputeSha256Async(partialPath, ct);
            if (!string.Equals(hash, archive.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("SHA-256 mismatch for {Tool}: expected {Expected} got {Actual}",
                    name, archive.Sha256, hash);
                return false;
            }

            // Rename partial → archive
            File.Move(partialPath, archivePath, overwrite: true);

            // Extract to temp sibling dir outside versionDir
            Directory.CreateDirectory(tempDir);
            logger.LogInformation("Extracting {Tool}...", name);

            if (ext == ".zip")
                ZipFile.ExtractToDirectory(archivePath, tempDir, overwriteFiles: true);
            else
                await ExtractTarGzAsync(archivePath, tempDir, ct);

            // Validate expected executable exists
            var extractedExe = Path.GetFullPath(Path.Combine(tempDir, archive.ExecutablePath));
            if (!File.Exists(extractedExe) || new FileInfo(extractedExe).Length == 0)
            {
                logger.LogWarning("Extracted {Tool} missing expected executable {Exe}",
                    name, archive.ExecutablePath);
                return false;
            }

            // Set executable bit on Linux
            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(extractedExe,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            // Never delete an already-installed versionDir once exePath is present and non-empty.
            if (IsExecutableReady(exePath))
            {
                EnsureExecutableMode(exePath);
                AssignToolPath(name, exePath);
                return true;
            }

            // Atomically rename temp into final position
            if (Directory.Exists(versionDir))
                Directory.Delete(versionDir, recursive: true);
            Directory.Move(tempDir, versionDir);
            moved = true;

            if (name == "pandoc")
            {
                PandocPath = exePath;
                // For Pandoc, the exe may be at a different relative location
                // within the extracted tree. Re-resolve from versionDir.
                var resolvedExe = Path.GetFullPath(Path.Combine(versionDir, archive.ExecutablePath));
                if (File.Exists(resolvedExe))
                    PandocPath = resolvedExe;
            }
            else
            {
                TectonicPath = Path.GetFullPath(Path.Combine(versionDir, archive.ExecutablePath));
            }

            return true;
        }
        finally
        {
            if (partialPath is not null)
                try { if (File.Exists(partialPath)) File.Delete(partialPath); } catch { }
            if (archivePath is not null)
                try { if (File.Exists(archivePath)) File.Delete(archivePath); } catch { }
            if (!moved && tempDir is not null && Directory.Exists(tempDir))
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            if (lockFile is not null)
                try { lockFile.Dispose(); } catch { }
            toolLock.Release();
        }
    }

    private static bool IsExecutableReady(string exePath) =>
        File.Exists(exePath) && new FileInfo(exePath).Length > 0;

    private static void EnsureExecutableMode(string exePath)
    {
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(exePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    private void AssignToolPath(string name, string exePath)
    {
        if (name == "pandoc") PandocPath = exePath;
        else TectonicPath = exePath;
    }

    internal static string GetLockFilePath(string artifactsDir, string name, string version, string rid) =>
        Path.GetFullPath(Path.Combine(artifactsDir, "pdf-toolchain", ".locks", $"{name}-{version}-{rid}.lock"));

    private static async Task<FileStream> AcquireLockFileAsync(string lockFilePath, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + CrossProcessLockTimeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    lockFilePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, ct);
            }
            catch (UnauthorizedAccessException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, ct);
            }
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var s = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(s, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task ExtractTarGzAsync(string gzPath, string targetDir, CancellationToken ct)
    {
        await using var gz = File.OpenRead(gzPath);
        await using var decompressed = new GZipStream(gz, CompressionMode.Decompress);
        await System.Formats.Tar.TarFile.ExtractToDirectoryAsync(decompressed, targetDir, overwriteFiles: true, ct);
    }

}
