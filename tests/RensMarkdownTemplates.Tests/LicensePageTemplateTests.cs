namespace RensMarkdownTemplates.Tests;

/// <summary>
/// Guards the default-on License page at the end of the shared PDF template.
/// </summary>
public class LicensePageTemplateTests
{
    [Fact]
    public void DefaultTemplate_EndsWithLicensePageAndCourseMaterialTerms()
    {
        var template = ReadDefaultTemplate();
        var bodyIndex = template.IndexOf("$body$", StringComparison.Ordinal);
        var licenseIndex = template.IndexOf("\\section*{License}", StringComparison.Ordinal);
        var endDocIndex = template.IndexOf("\\end{document}", StringComparison.Ordinal);

        Assert.True(bodyIndex >= 0, "$body$ placeholder missing");
        Assert.True(licenseIndex > bodyIndex, "License section must appear after $body$");
        Assert.True(endDocIndex > licenseIndex, "License section must appear before \\end{document}");

        var licenseBlock = template[licenseIndex..endDocIndex];
        Assert.Contains("Copyright", licenseBlock);
        Assert.Contains("Rene Andre Bedonia Jocsing", licenseBlock);
        Assert.Contains("Course Materials", licenseBlock);
        Assert.Contains("Download and read the Course Materials.", licenseBlock);
        Assert.Contains("Disclaimer", licenseBlock);
        Assert.Contains("Limitation of Liability", licenseBlock);
    }

    [Fact]
    public void DefaultTemplate_OmitsWebsiteSourceCodeLicenseSections()
    {
        var template = ReadDefaultTemplate();
        var licenseIndex = template.IndexOf("\\section*{License}", StringComparison.Ordinal);
        var licenseBlock = template[licenseIndex..];

        Assert.DoesNotContain("Blazor", licenseBlock);
        Assert.DoesNotContain("Tailwind CSS", licenseBlock);
        Assert.DoesNotContain("PrismJS", licenseBlock);
    }

    [Fact]
    public void DefaultTemplate_AddsLicenseHeadingsToTableOfContents()
    {
        var template = ReadDefaultTemplate();

        Assert.Contains(
            "\\phantomsection\n\\addcontentsline{toc}{section}{License}\n\\section*{License}",
            template);
        Assert.Contains(
            "\\phantomsection\n\\addcontentsline{toc}{subsection}{1. Proprietary Nature}\n\\subsection*{1. Proprietary Nature}",
            template);
        Assert.Contains(
            "\\phantomsection\n\\addcontentsline{toc}{subsection}{2. Course Materials}\n\\subsection*{2. Course Materials}",
            template);
        Assert.Contains(
            "\\phantomsection\n\\addcontentsline{toc}{subsection}{3. Disclaimer}\n\\subsection*{3. Disclaimer}",
            template);
        Assert.Contains(
            "\\phantomsection\n\\addcontentsline{toc}{subsection}{4. Limitation of Liability}\n\\subsection*{4. Limitation of Liability}",
            template);
    }

    [Fact]
    public void DefaultTemplate_SupportsOptOutViaOmitLicenseVariable()
    {
        var template = ReadDefaultTemplate();
        Assert.Contains("$if(pdf.variables.omitLicense)$", template);
        Assert.Contains("\\clearpage", template[template.IndexOf("$if(pdf.variables.omitLicense)$", StringComparison.Ordinal)..]);
    }

    private static string ReadDefaultTemplate()
    {
        var path = Path.Combine(RepositoryRoot(), "templates", "default", "template.latex");
        return File.ReadAllText(path).Replace("\r\n", "\n");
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
