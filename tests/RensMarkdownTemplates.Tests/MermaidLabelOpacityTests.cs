using System.Globalization;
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
            %%{init: {"themeVariables": {"edgeLabelBackground": "#ff00ff", "labelBackgroundColor": "#ff00ff"}}}%%
            flowchart LR
                A[Start] -->|go| B[End]
            """);

        AssertLabelBoxesAreOpaque(pdf);
    }

    [Fact]
    public void StateTransitionLabel_PaintsAnOpaqueBox()
    {
        var pdf = Render("""
            %%{init: {"themeVariables": {"edgeLabelBackground": "#ff00ff", "labelBackgroundColor": "#ff00ff"}}}%%
            stateDiagram-v2
                [*] --> Idle
                Idle --> Busy : start
                Busy --> Idle : stop
            """);

        AssertLabelBoxesAreOpaque(pdf);
    }

    [Fact]
    public void FlowchartEdgeLabel_StaysOpaque_WhenTheDiagramSetsItsOwnThemeCss()
    {
        // A diagram can set the label box rule itself. The page rule has the same
        // specificity, so it has to come last and win.
        var pdf = Render("""
            %%{init: {"themeVariables": {"edgeLabelBackground": "#ff00ff", "labelBackgroundColor": "#ff00ff"}, "themeCSS": ".edgeLabel rect{opacity:.5!important}"}}%%
            flowchart LR
                A[Start] -->|go| B[End]
            """);

        AssertLabelBoxesAreOpaque(pdf);
    }

    [Fact]
    public void TranslucentNode_KeepsTheEdgeLabelOpaque()
    {
        // A diagram may paint a node at partial opacity. Only the label box must
        // stay opaque, so a translucent node must not fail this test.
        var pdf = Render("""
            %%{init: {"themeVariables": {"edgeLabelBackground": "#ff00ff", "labelBackgroundColor": "#ff00ff"}}}%%
            flowchart LR
                A[Start] -->|go| B[End]
                style A opacity:0.3
            """);

        AssertLabelBoxesAreOpaque(pdf);
    }

    [Fact]
    public void ImageNodeLabel_PaintsAnOpaqueBox()
    {
        var pdf = Render("""
            %%{init: {"themeVariables": {"edgeLabelBackground": "#ff00ff", "labelBackgroundColor": "#ff00ff"}}}%%
            flowchart LR
                A[Start] --> B@{ img: "data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHdpZHRoPSI0MCIgaGVpZ2h0PSI0MCI+PHJlY3Qgd2lkdGg9IjQwIiBoZWlnaHQ9IjQwIiBmaWxsPSIjZGJlYWZlIi8+PC9zdmc+", label: "pic", pos: "b", h: 40 }
            """);

        AssertLabelBoxesAreOpaque(pdf);
    }

    // --- Rendering and PDF inspection ---

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("0", "false", false)]
    [InlineData("1", null, true)]
    [InlineData("true", null, true)]
    [InlineData(null, "true", true)]
    [InlineData(null, "1", true)]
    public void ShouldDisableSandbox_OnlyOptsInWhenRequested(
        string? noSandbox, string? ci, bool expected)
    {
        string? Lookup(string name) => name switch
        {
            MermaidRenderer.NoSandboxEnvironmentVariable => noSandbox,
            MermaidRenderer.CiEnvironmentVariable => ci,
            _ => null
        };

        Assert.Equal(expected, MermaidRenderer.ShouldDisableSandbox(Lookup));
    }

    private static byte[] Render(string definition)
    {
        var root = RepositoryRoot();
        using var tempDir = new TempDirectory();
        var workDir = tempDir.Path;

        var toolchain = new ToolchainProvider(new PdfGeneratorOptions
        {
            ContentRoot = root,
            PipelineRoot = root,
            OutputDirectory = Path.Combine(workDir, "pdfs")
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
    /// Reads the fill opacity of every edge label box in the PDF. Mermaid fills a
    /// label box with the theme's label background colour, which the test diagrams
    /// set to magenta so the box is unambiguous. Chrome paints a translucent box
    /// inside a transparency group, so the group opacity multiplies into the fill.
    /// </summary>
    private static List<double> LabelBoxOpacities(byte[] pdf)
    {
        var latin = Encoding.Latin1.GetString(pdf);
        Assert.Contains("/ca", latin, StringComparison.Ordinal);

        var objects = new Dictionary<int, string>();
        foreach (Match match in Regex.Matches(latin, @"(?m)^(\d+) 0 obj\n(.*?)\nendobj",
                     RegexOptions.Singleline))
        {
            objects[int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)] =
                match.Groups[2].Value;
        }

        var opacities = new List<double>();
        foreach (var body in objects.Values)
        {
            if (!Regex.IsMatch(body, @"/Type\s*/Page\b") || body.Contains("/Type /Pages"))
            {
                continue;
            }

            var content = Regex.Match(body, @"/Contents\s+(\d+) 0 R");
            if (!content.Success)
            {
                continue;
            }

            var stream = StreamOf(objects,
                int.Parse(content.Groups[1].Value, CultureInfo.InvariantCulture));
            if (stream is not null)
            {
                Walk(objects, stream, body, 1.0, opacities);
            }
        }

        return opacities;
    }

    private static void Walk(Dictionary<int, string> objects, string content, string body,
        double groupOpacity, List<double> opacities, int depth = 0)
    {
        var states = Resources(body, "ExtGState");
        var xObjects = Resources(body, "XObject");
        var saved = new Stack<(double Opacity, (double R, double G, double B) Colour)>();
        var opacity = groupOpacity;
        (double R, double G, double B) colour = (0, 0, 0);

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line == "q")
            {
                saved.Push((opacity, colour));
                continue;
            }

            if (line == "Q")
            {
                (opacity, colour) = saved.Count > 0 ? saved.Pop() : (groupOpacity, (0, 0, 0));
                continue;
            }

            if (line == "f")
            {
                if (IsLabelBoxColour(colour))
                {
                    opacities.Add(opacity);
                }

                continue;
            }

            var state = Regex.Match(line, @"/(\w+) gs\b");
            if (state.Success)
            {
                if (states.TryGetValue(state.Groups[1].Value, out var number))
                {
                    opacity = groupOpacity * AlphaOf(objects, number);
                }

                continue;
            }

            var fill = Regex.Match(line, @"([0-9.]+) ([0-9.]+) ([0-9.]+) rg\b");
            if (fill.Success)
            {
                colour = (Parse(fill.Groups[1].Value), Parse(fill.Groups[2].Value),
                    Parse(fill.Groups[3].Value));
                continue;
            }

            if (line.EndsWith(" Do", StringComparison.Ordinal))
            {
                var name = line.Split(' ')[0].TrimStart('/');
                if (xObjects.TryGetValue(name, out var number)
                    && objects.TryGetValue(number, out var form)
                    && depth < 8
                    && StreamOf(objects, number) is { } inner)
                {
                    Walk(objects, inner, form, opacity, opacities, depth + 1);
                }
            }
        }
    }

    private static bool IsLabelBoxColour((double R, double G, double B) colour) =>
        Math.Abs(colour.R - 1) < 0.01 && Math.Abs(colour.G) < 0.01 && Math.Abs(colour.B - 1) < 0.01;

    private static double AlphaOf(Dictionary<int, string> objects, int number)
    {
        if (!objects.TryGetValue(number, out var body))
        {
            return 1;
        }

        var alpha = Regex.Match(body, @"/ca\s+([0-9.]+)");
        return alpha.Success ? Parse(alpha.Groups[1].Value) : 1;
    }

    private static Dictionary<string, int> Resources(string body, string key)
    {
        var map = new Dictionary<string, int>();
        var block = Regex.Match(body, $@"/{key}\s*<<(.*?)>>", RegexOptions.Singleline);
        if (!block.Success)
        {
            return map;
        }

        foreach (Match entry in Regex.Matches(block.Groups[1].Value, @"/(\w+)\s+(\d+) 0 R"))
        {
            map[entry.Groups[1].Value] = int.Parse(entry.Groups[2].Value,
                CultureInfo.InvariantCulture);
        }

        return map;
    }

    private static string? StreamOf(Dictionary<int, string> objects, int number)
    {
        if (!objects.TryGetValue(number, out var body))
        {
            return null;
        }

        var stream = Regex.Match(body, @"stream\r?\n(.*?)\r?\nendstream", RegexOptions.Singleline);
        if (!stream.Success)
        {
            return null;
        }

        var head = body[..body.IndexOf("stream", StringComparison.Ordinal)];
        return head.Contains("/FlateDecode")
            ? Inflate(Encoding.Latin1.GetBytes(stream.Groups[1].Value))
            : stream.Groups[1].Value;
    }

    private static double Parse(string value) =>
        double.Parse(value, CultureInfo.InvariantCulture);

    private static void AssertLabelBoxesAreOpaque(byte[] pdf)
    {
        var opacities = LabelBoxOpacities(pdf);
        Assert.NotEmpty(opacities);
        Assert.All(opacities, opacity => Assert.Equal(1.0, opacity));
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
