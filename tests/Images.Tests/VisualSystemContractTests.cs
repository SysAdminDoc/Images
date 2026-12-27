using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Images.Tests;

public sealed partial class VisualSystemContractTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void SharedThemeUsesReadableFlatHierarchy()
    {
        var theme = XDocument.Load(Path.Combine(RepositoryRoot(), "src", "Images", "Themes", "DarkTheme.xaml"));

        AssertSetter(theme, "ChromeButton", "Background", "Transparent");
        AssertSetter(theme, "ChromeButton", "BorderThickness", "0");
        AssertSetter(theme, "ChromeButton", "FontSize", "15");
        AssertSetter(theme, "Card", "Background", "Transparent");
        AssertSetter(theme, "Card", "BorderThickness", "0");
        AssertSetter(theme, "Badge", "BorderThickness", "0");
        AssertSetter(theme, "ToolbarGroup", "BorderThickness", "0");
        AssertSetter(theme, "InspectorFactTile", "BorderThickness", "0");
        AssertSetter(theme, "Text.Body", "FontSize", "15");
        AssertSetter(theme, "Text.Caption", "FontSize", "13.5");
        AssertSetter(theme, "SectionLabel", "FontSize", "13");
        AssertSetter(theme, "Text.Hint", "FontSize", "13");
        AssertSetter(theme, "StatusCard", "BorderThickness", "2,0,0,0");
        AssertSetter(theme, "ToolWindowHeader", "Padding", "16,8");
        AssertSetter(theme, "ToolWindowHeader", "MinHeight", "48");
        AssertSetter(theme, "ImageContextBar", "MinHeight", "42");

        var sectionLabel = FindStyle(theme, "SectionLabel");
        Assert.DoesNotContain(
            sectionLabel.Elements(Presentation + "Setter"),
            setter => (string?)setter.Attribute("Property") == "Typography.Capitals");

        var tabStyle = theme.Descendants(Presentation + "Style")
            .Single(style => (string?)style.Attribute("TargetType") == "TabItem" && style.Attribute(Xaml + "Key") is null);
        Assert.Equal("0,0,0,2", SetterValue(tabStyle, "BorderThickness"));
        Assert.Equal("15", SetterValue(tabStyle, "FontSize"));
    }

    [Fact]
    public void LiteralTextNeverDropsBelowReadableCaptionSize()
    {
        var sourceRoot = Path.Combine(RepositoryRoot(), "src", "Images");
        var failures = new List<string>();

        foreach (var path in Directory.GetFiles(sourceRoot, "*.xaml", SearchOption.AllDirectories))
        {
            var document = XDocument.Load(path, LoadOptions.SetLineInfo);
            foreach (var textBlock in document.Descendants(Presentation + "TextBlock"))
            {
                var rawSize = (string?)textBlock.Attribute("FontSize");
                if (!double.TryParse(rawSize, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var size) || size >= 13)
                    continue;

                var fontFamily = (string?)textBlock.Attribute("FontFamily") ?? "";
                if (fontFamily.Contains("IconFontFamily", StringComparison.Ordinal) ||
                    fontFamily.Contains("Segoe MDL2", StringComparison.Ordinal))
                    continue;

                var line = ((IXmlLineInfo)textBlock).LineNumber;
                failures.Add($"{Path.GetFileName(path)}:{line} uses {size:0.#}pt text.");
            }
        }

        Assert.Empty(failures);
    }

    [Fact]
    public void NoTextOrGlyphIsSmallerThanTwelvePixels()
    {
        var sourceRoot = Path.Combine(RepositoryRoot(), "src", "Images");
        var failures = new List<string>();
        var sizes = 0;

        foreach (var path in SourceFiles(sourceRoot, "*.xaml"))
        {
            foreach (var element in XDocument.Load(path, LoadOptions.SetLineInfo).Descendants())
            {
                var value = ((string?)element.Attribute("Property"))?.EndsWith("FontSize", StringComparison.Ordinal) == true
                    ? (string?)element.Attribute("Value")
                    : element.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName.EndsWith("FontSize", StringComparison.Ordinal))?.Value;
                Check(value, path, ((IXmlLineInfo)element).LineNumber);
            }
        }

        foreach (var path in SourceFiles(sourceRoot, "*.cs"))
        {
            var lines = File.ReadAllLines(path);
            for (var index = 0; index < lines.Length; index++)
                Check(FontSizeInCode().Match(lines[index]).Groups[1].Value, path, index + 1);
        }

        Assert.True(sizes > 100, $"Only {sizes} font sizes found.");
        Assert.Empty(failures);

        void Check(string? value, string path, int line)
        {
            if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var size))
                return;

            sizes++;
            if (size < 12)
                failures.Add($"{Path.GetFileName(path)}:{line} uses {size:0.#} px.");
        }
    }

    [Fact]
    public void EveryStatusDotShowsErrorsByShapeToo()
    {
        var windows = SourceFiles(Path.Combine(RepositoryRoot(), "src", "Images"), "*.xaml.cs")
            .Select(path => (Name: Path.GetFileName(path), Code: File.ReadAllText(path)))
            .Where(window => window.Code.Contains("StatusDot.", StringComparison.Ordinal))
            .ToArray();

        Assert.True(windows.Length >= 10, $"Only {windows.Length} windows with a status dot found.");
        Assert.All(windows, window =>
        {
            Assert.Contains("StatusDot.ShowStatus(", window.Code, StringComparison.Ordinal);
            Assert.DoesNotContain("StatusDot.SetResourceReference(", window.Code, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void EverySecondaryToolWindowUsesCompactSharedHeader()
    {
        var sourceRoot = Path.Combine(RepositoryRoot(), "src", "Images");
        var exceptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AboutWindow.xaml",
            "MainWindow.xaml",
            "SettingsWindow.xaml"
        };

        var windows = Directory.GetFiles(sourceRoot, "*Window.xaml")
            .Where(path => !exceptions.Contains(Path.GetFileName(path)))
            .ToArray();

        Assert.NotEmpty(windows);
        foreach (var window in windows)
        {
            var xaml = File.ReadAllText(window);
            Assert.Contains(
                "Style=\"{StaticResource ToolWindowHeader}\"",
                xaml,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SettingsGoesFromItsPagesToTheCloseButton()
    {
        var settings = XDocument.Load(Path.Combine(RepositoryRoot(), "src", "Images", "SettingsWindow.xaml"));
        var pages = settings.Descendants(Presentation + "TabControl").Single();
        var close = settings.Descendants(Presentation + "Button").Single(button => (string?)button.Attribute("IsCancel") == "True");
        var footer = close.Ancestors().Single(element => element.Parent == pages.Parent);

        Assert.Equal("1", (string?)pages.Attribute("KeyboardNavigation.TabIndex"));
        Assert.Equal("2", (string?)footer.Attribute("KeyboardNavigation.TabIndex"));
        Assert.All(new[] { pages, footer }, group => Assert.Equal("Local", (string?)group.Attribute("KeyboardNavigation.TabNavigation")));
    }

    /// <summary>WCAG 2.2, 2.5.8: a target is at least 24 by 24 pixels.</summary>
    [Fact]
    public void NothingYouPressIsSmallerThan24Pixels()
    {
        string[] pressable = ["Button", "ToggleButton", "RepeatButton", "CheckBox", "RadioButton", "ComboBox", "ComboBoxItem", "TabItem", "Slider", "TextBox"];
        string[] sizes = ["Width", "Height", "MaxWidth", "MaxHeight"];
        var sourceRoot = Path.Combine(RepositoryRoot(), "src", "Images");
        var failures = new List<string>();

        foreach (var path in SourceFiles(sourceRoot, "*.xaml"))
        {
            var document = XDocument.Load(path, LoadOptions.SetLineInfo);
            var literal = document.Descendants()
                .Where(element => pressable.Contains(element.Name.LocalName))
                .SelectMany(element => element.Attributes().Where(attribute => sizes.Contains(attribute.Name.LocalName)).Select(attribute => (element, attribute.Value)));
            var styled = document.Descendants(Presentation + "Style")
                .Where(style => pressable.Contains((string?)style.Attribute("TargetType")))
                .SelectMany(style => style.Elements(Presentation + "Setter").Where(setter => sizes.Contains((string?)setter.Attribute("Property"))))
                .Select(setter => (setter, (string?)setter.Attribute("Value") ?? ""));
            failures.AddRange(literal.Concat(styled)
                .Where(size => double.TryParse(size.Item2, NumberStyles.Float, CultureInfo.InvariantCulture, out var pixels) && pixels < 24)
                .Select(size => $"{Path.GetFileName(path)}:{((IXmlLineInfo)size.Item1).LineNumber} is {size.Item2} pixels."));
        }

        Assert.Empty(failures);
    }

    /// <summary>A custom template loses the system focus rectangle unless its style names another.</summary>
    [Fact]
    public void EveryRestyledControlShowsTheKeyboardFocus()
    {
        string[] focusable = ["Button", "ToggleButton", "CheckBox", "RadioButton", "ComboBox", "ComboBoxItem", "TabItem", "TextBox", "PasswordBox", "Slider", "ListBoxItem", "DataGridCell"];
        var theme = XDocument.Load(Path.Combine(RepositoryRoot(), "src", "Images", "Themes", "DarkTheme.xaml"));

        Assert.All(
            theme.Descendants(Presentation + "Style").Where(style => focusable.Contains((string?)style.Attribute("TargetType"))),
            style => Assert.Equal("{StaticResource FocusVisual}", FocusVisual(style)));
        Assert.All(
            SourceFiles(Path.Combine(RepositoryRoot(), "src", "Images"), "*.xaml"),
            path => Assert.DoesNotMatch(@"FocusVisualStyle\W.{0,9}\{x:Null", File.ReadAllText(path)));

        string? FocusVisual(XElement style)
            => style.Elements(Presentation + "Setter").SingleOrDefault(setter => (string?)setter.Attribute("Property") == "FocusVisualStyle") is { } setter
                ? (string?)setter.Attribute("Value")
                : (string?)style.Attribute("BasedOn") is { } parent
                    ? FocusVisual(FindStyle(theme, parent["{StaticResource ".Length..^1]))
                    : null;
    }

    [Fact]
    public void MainViewerTracksTheGeneratedPremiumMockupStructure()
    {
        var root = RepositoryRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src", "Images", "MainWindow.xaml"));
        var mockup = new FileInfo(Path.Combine(root, "assets", "mockups", "premium-viewer-v0.3.2-concept.png"));

        Assert.Contains("x:Name=\"WorkflowRail\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ImageContextBar\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RightSidePanel\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Width=\"316\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"InspectorOverview\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource MetaLabel}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource ToolbarGroup}\"", xaml, StringComparison.Ordinal);
        Assert.True(mockup.Exists);
        Assert.True(mockup.Length > 100_000, "The generated implementation reference should be a real high-fidelity raster mockup.");
    }

    // V140-278: a key no theme defines leaves the brush empty. Latte and High Contrast sit on top
    // of the dark theme, so each must re-colour every brush and colour the dark theme has.
    [Fact]
    public void EveryResourceKeyResolvesInEveryTheme()
    {
        var sourceRoot = Path.Combine(RepositoryRoot(), "src", "Images");
        var themes = Path.Combine(sourceRoot, "Themes");
        var dark = DefinedKeys(Path.Combine(themes, "DarkTheme.xaml"));
        var shared = dark.Union(DefinedKeys(Path.Combine(sourceRoot, "App.xaml"))).ToHashSet(StringComparer.Ordinal);
        var failures = new List<string>();
        var uses = 0;

        foreach (var path in SourceFiles(sourceRoot, "*.xaml"))
            Check(path, ResourceInXaml(), DefinedKeys(path));
        foreach (var path in SourceFiles(sourceRoot, "*.cs"))
        {
            var partner = path.EndsWith(".xaml.cs", StringComparison.Ordinal) ? path[..^3] : null;
            Check(path, ResourceInCode(), partner is not null && File.Exists(partner) ? DefinedKeys(partner) : new HashSet<string>());
        }

        foreach (var overlay in new[] { "LatteTheme.xaml", "HighContrastTheme.xaml" })
        {
            var keys = DefinedKeys(Path.Combine(themes, overlay));
            foreach (var key in dark.Where(key => key.EndsWith("Brush", StringComparison.Ordinal) || key.EndsWith("Color", StringComparison.Ordinal)))
            {
                if (!keys.Contains(key))
                    failures.Add($"{overlay} doesn't define {key}.");
            }
        }

        Assert.True(uses > 1000, $"Only {uses} resource uses found.");
        Assert.Empty(failures);

        void Check(string path, Regex use, HashSet<string> own)
        {
            var lines = File.ReadAllLines(path);
            for (var index = 0; index < lines.Length; index++)
            {
                foreach (Match match in use.Matches(lines[index]))
                {
                    uses++;
                    var key = match.Groups[1].Value;
                    if (!shared.Contains(key) && !own.Contains(key))
                        failures.Add($"{Path.GetFileName(path)}:{index + 1} uses {key}, which no theme defines.");
                }
            }
        }
    }

    [Fact]
    public void FaceReviewSemanticSearchAndTheViewerTakeTheirColoursFromTheTheme()
    {
        var sourceRoot = Path.Combine(RepositoryRoot(), "src", "Images");
        var faceReview = File.ReadAllText(Path.Combine(sourceRoot, "FaceReviewWindow.xaml"));
        Assert.DoesNotMatch(@"=""#[0-9A-Fa-f]{6,8}""", faceReview);
        var faceReviewCode = File.ReadAllText(Path.Combine(sourceRoot, "FaceReviewWindow.xaml.cs"));
        Assert.DoesNotContain("Color.From", faceReviewCode, StringComparison.Ordinal);
        Assert.DoesNotContain("SolidColorBrush", faceReviewCode, StringComparison.Ordinal);

        // A brush copied out of the resources keeps the old theme's colour after a switch.
        var semanticSearch = File.ReadAllText(Path.Combine(sourceRoot, "SemanticSearchWindow.xaml.cs"));
        Assert.DoesNotContain("(Brush)FindResource(", semanticSearch, StringComparison.Ordinal);

        var viewer = File.ReadAllText(Path.Combine(sourceRoot, "Controls", "ZoomPanImage.cs"));
        Assert.DoesNotContain("new SolidColorBrush(Color.From", viewer, StringComparison.Ordinal);
    }

    // V140-280: the 13 pt floor holds for text built in code too, BadgeFontSize and the like included.
    [Fact]
    public void TextBuiltInCodeIsNeverSmallerThanThirteenPoints()
    {
        Assert.Matches(AnyFontSizeInCode(), "    private const double BadgeFontSize = 12;");
        Assert.Matches(AnyFontSizeInCode(), "            FontSize = 12,");

        var sourceRoot = Path.Combine(RepositoryRoot(), "src", "Images");
        var failures = new List<string>();
        var sizes = 0;
        foreach (var path in SourceFiles(sourceRoot, "*.cs"))
        {
            var lines = File.ReadAllLines(path);
            for (var index = 0; index < lines.Length; index++)
            {
                foreach (Match match in AnyFontSizeInCode().Matches(lines[index]))
                {
                    if (!double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var size))
                        continue;

                    sizes++;
                    if (size < 13 && !lines[index].Contains("IconFontFamily", StringComparison.Ordinal))
                        failures.Add($"{Path.GetFileName(path)}:{index + 1} uses {size:0.#} pt text.");
                }
            }
        }

        Assert.True(sizes > 3, $"Only {sizes} font sizes found in code.");
        Assert.Empty(failures);
    }

    // V140-280: Narrator reads a picture by its name, and a button by its name when its label is
    // only filled in at run time. The logo sits beside the app's name, and a picture inside a
    // button is named by the button.
    [Fact]
    public void EveryContentImageAndRuntimeLabelledButtonHasAName()
    {
        var sourceRoot = Path.Combine(RepositoryRoot(), "src", "Images");
        var failures = new List<string>();
        var images = 0;
        foreach (var path in SourceFiles(sourceRoot, "*.xaml"))
        {
            var document = XDocument.Load(path, LoadOptions.SetLineInfo);
            foreach (var image in document.Descendants(Presentation + "Image"))
            {
                images++;
                if (HasName(image) || image.Ancestors(Presentation + "Button").Any() ||
                    (string?)image.Attribute("Source") == "Resources/logo.png")
                    continue;
                failures.Add($"{Path.GetFileName(path)}:{((IXmlLineInfo)image).LineNumber} shows a picture with no name.");
            }

            foreach (var button in document.Descendants(Presentation + "Button"))
            {
                if (HasName(button) || button.Attribute("Content") is not null)
                    continue;
                var content = button.Elements().Where(element => !element.Name.LocalName.Contains('.', StringComparison.Ordinal)).ToList();
                if (content.Count == 0 ||
                    (content.Count == 1 && content[0].Name == Presentation + "TextBlock" && content[0].Attribute("Text") is null))
                    failures.Add($"{Path.GetFileName(path)}:{((IXmlLineInfo)button).LineNumber} is a button labelled at run time with no name.");
            }
        }

        Assert.True(images > 10, $"Only {images} pictures found.");
        Assert.Empty(failures);

        static bool HasName(XElement element) => element.Attribute("AutomationProperties.Name") is not null;
    }

    [Fact]
    public void RenameResultsAreAnnounced()
    {
        var document = XDocument.Load(Path.Combine(RepositoryRoot(), "src", "Images", "MainWindow.xaml"));
        var status = Assert.Single(document.Descendants(Presentation + "TextBlock"),
            element => (string?)element.Attribute("Text") == "{Binding RenameStatusText}");
        Assert.Equal("Polite", (string?)status.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("True", (string?)status.Attributes().SingleOrDefault(attribute => attribute.Name.LocalName == "LiveRegionBehavior.AnnounceChanges")?.Value);
    }

    private static HashSet<string> DefinedKeys(string path)
        => DefinedKey().Matches(File.ReadAllText(path)).Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// V140-268: every mark on a gallery tile has a name a screen reader can say, and its colors
    /// are theme brushes that all three themes define.
    /// </summary>
    [Fact]
    public void GalleryTileMarksHaveNamesAndTakeTheirColorsFromEveryTheme()
    {
        var root = RepositoryRoot();
        var window = XDocument.Load(Path.Combine(root, "src", "Images", "MainWindow.xaml"));
        var marks = window.Descendants().Single(element => (string?)element.Attribute(Xaml + "Name") == "GalleryTileMarks");
        var markElements = marks.Descendants().Where(element => element.Name.LocalName is "TextBlock" or "Ellipse").ToArray();

        Assert.Equal(4, markElements.Length);
        Assert.All(markElements, element => Assert.False(string.IsNullOrWhiteSpace((string?)element.Attribute("AutomationProperties.Name"))));

        var dot = FindStyle(window, "PhotoLabelDot");
        var keys = markElements
            .Select(element => (string?)element.Attribute("Foreground"))
            .Concat(dot.Descendants(Presentation + "Setter").Select(setter => (string?)setter.Attribute("Value")))
            .Concat(FindStyle(window, "GalleryTileMarks").Elements(Presentation + "Setter").Select(setter => (string?)setter.Attribute("Value")))
            .Select(value => DynamicResourceKey().Match(value ?? "") is { Success: true } match ? match.Groups[1].Value : null)
            .OfType<string>()
            .Distinct()
            .ToArray();

        foreach (var label in new[] { "Red", "Yellow", "Green", "Blue", "Purple" })
            Assert.Contains($"PhotoLabel{label}Brush", keys);
        Assert.Contains("PhotoMarkStarBrush", keys);
        Assert.Contains("PhotoMarkRejectBrush", keys);
        foreach (var theme in new[] { "DarkTheme.xaml", "LatteTheme.xaml", "HighContrastTheme.xaml" })
        {
            var defined = XDocument.Load(Path.Combine(root, "src", "Images", "Themes", theme)).Root!.Elements()
                .Select(element => (string?)element.Attribute(Xaml + "Key"))
                .ToHashSet(StringComparer.Ordinal);
            Assert.All(keys.Where(key => key.StartsWith("Photo", StringComparison.Ordinal)), key => Assert.Contains(key, defined));
        }

        Assert.All(
            markElements.Where(element => element.Attribute("Foreground") is not null),
            element => Assert.StartsWith("{DynamicResource ", (string?)element.Attribute("Foreground"), StringComparison.Ordinal));
    }

    [Fact]
    public void GalleryStackBadgeOpensTheStackAndTheTileMenuReachesEveryStackAction()
    {
        var window = XDocument.Load(Path.Combine(RepositoryRoot(), "src", "Images", "MainWindow.xaml"));
        var badge = window.Descendants().Single(element => (string?)element.Attribute(Xaml + "Name") == "GalleryStackBadge");

        // Not a button inside the tile's button: each tile stays one stop for the keyboard and one
        // button for screen readers, which hear the stack in the tile's status.
        Assert.Equal("Border", badge.Name.LocalName);
        Assert.Equal("{Binding StackToggleText}", (string?)badge.Attribute("ToolTip"));
        var click = Assert.Single(badge.Descendants(Presentation + "MouseBinding"));
        Assert.Equal("LeftClick", (string?)click.Attribute("Gesture"));
        Assert.Contains("ToggleGalleryStackCommand", (string?)click.Attribute("Command"), StringComparison.Ordinal);
        Assert.Contains(
            FindStyle(window, "GalleryStackBadge").Elements(Presentation + "Setter"),
            setter => (string?)setter.Attribute("Property") == "Visibility" &&
                      ((string?)setter.Attribute("Value"))?.Contains("ShowStackBadge", StringComparison.Ordinal) == true);

        // The keyboard reaches both stack actions through the tile's menu.
        var menuCommands = window.Descendants(Presentation + "MenuItem")
            .Select(item => (string?)item.Attribute("Command") ?? "")
            .ToArray();
        Assert.Contains(menuCommands, command => command.Contains("ToggleGalleryStackCommand", StringComparison.Ordinal));
        Assert.Contains(menuCommands, command => command.Contains("UseAsStackCoverCommand", StringComparison.Ordinal));
    }

    [GeneratedRegex(@"^\{DynamicResource (\w+)\}$")]
    private static partial Regex DynamicResourceKey();

    private static void AssertSetter(XDocument theme, string key, string property, string expected)
        => Assert.Equal(expected, SetterValue(FindStyle(theme, key), property));

    private static XElement FindStyle(XDocument theme, string key)
        => theme.Descendants(Presentation + "Style")
            .Single(style => (string?)style.Attribute(Xaml + "Key") == key);

    private static string SetterValue(XElement style, string property)
        => style.Elements(Presentation + "Setter")
            .Single(setter => (string?)setter.Attribute("Property") == property)
            .Attribute("Value")?.Value
           ?? throw new InvalidDataException($"{property} does not have a literal value.");

    private static IEnumerable<string> SourceFiles(string root, string pattern)
        => Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)[0].Equals("obj", StringComparison.OrdinalIgnoreCase) &&
                           !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)[0].Equals("bin", StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"\bFontSize\s*=\s*([0-9.]+)")]
    private static partial Regex FontSizeInCode();

    [GeneratedRegex(@"\w*FontSize\s*=\s*([0-9.]+)")]
    private static partial Regex AnyFontSizeInCode();

    [GeneratedRegex(@"x:Key=""([^""]+)""")]
    private static partial Regex DefinedKey();

    [GeneratedRegex(@"\{(?:Dynamic|Static)Resource\s+([A-Za-z0-9_.]+)\s*\}")]
    private static partial Regex ResourceInXaml();

    // A whole key in quotes, as the last argument: "SmartRule" + name is built at run time.
    [GeneratedRegex(@"(?:FindResource|TryFindResource|SetResourceReference)\([^;""]*?""([A-Za-z0-9_.]+)""\s*\)")]
    private static partial Regex ResourceInCode();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;

        return directory?.FullName
               ?? throw new DirectoryNotFoundException("Could not locate the Images repository root.");
    }
}
