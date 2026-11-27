using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;

namespace RensMarkdownTemplates.Tests;

/// <summary>
/// An edge label sits on a box that hides the arrow line behind its text. Mermaid
/// paints that box at half opacity, which lets the line show through the text in
/// the PDF. These tests render a real diagram through the renderer and read the
/// graphics state of the label box back from the PDF.
/// </summary>
public class MermaidLabelOpacityTests
{
    [Fact]
    public void FlowchartEdgeLabel_PaintsAnOpaqueBox()
    {
        var pdf = Render("""
            flowchart LR
                A[Start] -->|go| B[End]
            """);

        Assert.Equal(0, HalfOpacityStates(pdf));
    }

    [Fact]
    public void StateTransitionLabel_PaintsAnOpaqueBox()
    {
        var pdf = Render("""
            stateDiagram-v2
                [*] --> Idle
                Idle --> Busy : start
                Busy --> Idle : stop
            """);

        Assert.Equal(0, HalfOpacityStates(pdf));
    }

    [Fact]
    public void FlowchartEdgeLabel_StaysOpaque_WhenTheDiagramSetsItsOwnThemeCss()
    {
        // A document's own init line replaces the pipeline themeCSS. The label
        // box has to stay opaque anyway.
        var pdf = Render("""
            %%{init: {"themeCSS": ".nodeLabel{font-weight:bold}"}}%%
            flowchart LR
                A[Start] -->|go| B[End]
            """);

        Assert.Equal(0, HalfOpacityStates(pdf));
    }

    // --- Rendering and PDF inspection ---

    private static byte[] Render(string definition)
    {
        var root = RepositoryRoot();
        var workDir = Path.Combine(root, "artifacts", "mermaid-label-opacity", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(workDir);

        var toolchain = new ToolchainProvider(new PdfGeneratorOptions
        {
            ContentRoot = root,
            PipelineRoot = root
        });
        var renderer = new MermaidRenderer(toolchain, new SystemProcessRunner());
        Assert.True(renderer.IsAvailable,
            $"the Mermaid CLI is not installed under {toolchain.NodeModulesPath}");

        var outputPath = Path.Combine(workDir, "diagram.pdf");
        var rendered = renderer.RenderToPdfAsync(definition, outputPath,
            Path.Combine(workDir, "diagram.mmd"), NullLogger.Instance).GetAwaiter().GetResult();
        Assert.True(rendered, $"the renderer produced no PDF for:\n{definition}");

        return File.ReadAllBytes(outputPath);
    }

    /// <summary>
    /// Counts the fill states the PDF sets below full opacity. Chrome writes an
    /// alpha of 1 for an opaque box and an alpha below 1 for a translucent one.
    /// </summary>
    private static int HalfOpacityStates(byte[] pdf)
    {
        var text = new StringBuilder(Encoding.Latin1.GetString(pdf));
        foreach (Match stream in Regex.Matches(text.ToString(),
                     @"stream\r?\n(.*?)\r?\nendstream", RegexOptions.Singleline))
        {
            text.AppendLine(Inflate(Encoding.Latin1.GetBytes(stream.Groups[1].Value)));
        }

        var contents = text.ToString();
        Assert.Contains("/ca", contents, StringComparison.Ordinal);
        return Regex.Matches(contents, @"/ca\s+0?\.\d+").Count;
    }

    private static string Inflate(byte[] bytes)
    {
        try
        {
            using var input = new MemoryStream(bytes);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return Encoding.Latin1.GetString(output.ToArray());
        }
        catch (InvalidDataException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "templates")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("the repository root was not found above the test binary");
    }
}
