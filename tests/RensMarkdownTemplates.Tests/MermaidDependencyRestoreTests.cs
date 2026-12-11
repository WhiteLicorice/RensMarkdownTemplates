namespace RensMarkdownTemplates.Tests;

/// <summary>
/// Guards the MSBuild npm restore target so user-level omit=dev settings never
/// strip the Mermaid CLI and Puppeteer devDependencies required for PDF builds.
/// </summary>
public class MermaidDependencyRestoreTests
{
    [Fact]
    public void ProjectFile_RunsNpmCiWithIncludeDev()
    {
        var csprojPath = Path.Combine(
            RepositoryRoot(), "src", "RensMarkdownTemplates", "RensMarkdownTemplates.csproj");
        var content = File.ReadAllText(csprojPath);

        Assert.Contains("Command=\"npm ci --include=dev\"", content, StringComparison.Ordinal);
        Assert.DoesNotContain("Command=\"npm ci\"", content, StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "RensMarkdownTemplates.sln")) ||
                Directory.Exists(Path.Combine(directory.FullName, "templates")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("the repository root was not found above the test binary");
    }
}
