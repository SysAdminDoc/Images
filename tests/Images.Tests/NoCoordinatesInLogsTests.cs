using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Images.Tests;

/// <summary>V140-289: logs go into support bundles, so no log call writes down where a photo was taken.</summary>
public sealed class NoCoordinatesInLogsTests
{
    // A call on a logger: Log.LogWarning(, _log.LogError(, logger.Log(.
    private static readonly Regex LogCall = new(
        @"\.Log(?:Trace|Debug|Information|Warning|Error|Critical)?\(",
        RegexOptions.CultureInvariant);

    // A placeholder or an argument that reads as a place on the map. The plain words of a message
    // ("Could not strip GPS metadata") are not checked, only placeholder names and code.
    private static readonly Regex Coordinate = new(
        @"latitude|longitude|gps|\blat\b|\blon\b|\blng\b|coordinate",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Placeholder = new(@"(?<!\{)\{([^{}]+)\}", RegexOptions.CultureInvariant);

    [Fact]
    public void TheCheck_FlagsACoordinateInATemplateOrAnArgument()
    {
        Assert.Single(Offenders("Log.LogWarning(ex, \"Could not query catalog assets near {Latitude}, {Longitude}\", latitude, longitude);"));
        Assert.Single(Offenders("_log.LogDebug($\"Map at {point.Lat:F5}\");"));
        Assert.Single(Offenders("_log.LogInformation(\"Moved {File}\",\n    file, gpsLon);"));
        Assert.Empty(Offenders("Log.LogWarning(ex, \"Could not strip GPS metadata from imported file {Path}\", destinationPath);"));
    }

    [Fact]
    public void Source_LogsNoCoordinates()
    {
        var root = Path.Combine(RepositoryRoot(), "src");
        var offenders = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .SelectMany(path => Offenders(File.ReadAllText(path)).Select(found => $"{Path.GetRelativePath(root, path)}:{found}"))
            .ToArray();

        Assert.Empty(offenders);
    }

    private static IEnumerable<string> Offenders(string text)
    {
        foreach (Match call in LogCall.Matches(text))
        {
            var checkedText = CheckedText(text, call.Index + call.Length);
            if (Coordinate.IsMatch(checkedText))
                yield return $"{text.AsSpan(0, call.Index).Count('\n') + 1}: {checkedText.Trim()}";
        }
    }

    // A call's code up to its closing parenthesis, with each string literal reduced to its placeholder
    // names and interpolation holes.
    private static string CheckedText(string text, int i)
    {
        var result = new StringBuilder();
        var depth = 1;
        while (i < text.Length && depth > 0)
        {
            var c = text[i];
            if (c == '\'')
            {
                i = i + 1 < text.Length && text[i + 1] == '\\' ? text.IndexOf('\'', i + 3) + 1 : i + 3;
            }
            else if (c == '"')
            {
                var start = i;
                while (start > 0 && text[start - 1] is '$' or '@')
                    start--;
                var (end, kept) = ReadString(text, i, text[start..i]);
                result.Append(' ').Append(kept).Append(' ');
                i = end;
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                i = text.IndexOf('\n', i);
                if (i < 0)
                    break;
            }
            else
            {
                if (c == '(')
                    depth++;
                else if (c == ')')
                    depth--;
                result.Append(c);
                i++;
            }
        }

        return result.ToString();
    }

    private static (int End, string Kept) ReadString(string text, int quote, string prefix)
    {
        var interpolated = prefix.Contains('$');
        var verbatim = prefix.Contains('@');
        var body = new StringBuilder();
        var holes = new StringBuilder();
        var i = quote + 1;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '"' && verbatim && i + 1 < text.Length && text[i + 1] == '"')
            {
                i += 2;
            }
            else if (c == '"')
            {
                i++;
                break;
            }
            else if (c == '\\' && !verbatim)
            {
                i += 2;
            }
            else if (interpolated && (c is '{' or '}') && i + 1 < text.Length && text[i + 1] == c)
            {
                i += 2;
            }
            else if (interpolated && c == '{')
            {
                var end = SkipHole(text, i + 1);
                holes.Append(' ').Append(text, i + 1, end - i - 2);
                i = end;
            }
            else
            {
                body.Append(c);
                i++;
            }
        }

        var names = Placeholder.Matches(body.ToString()).Select(match => match.Groups[1].Value);
        return (i, string.Join(' ', names) + holes);
    }

    // Past the brace that closes an interpolation hole, stepping over nested strings and braces.
    private static int SkipHole(string text, int i)
    {
        var depth = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '"')
            {
                var start = i;
                while (start > 0 && text[start - 1] is '$' or '@')
                    start--;
                i = ReadString(text, i, text[start..i]).End;
                continue;
            }

            if (c == '{')
                depth++;
            else if (c == '}' && depth-- == 0)
                return i + 1;
            i++;
        }

        return i;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;

        return directory?.FullName
               ?? throw new DirectoryNotFoundException("Could not locate the Images repository root.");
    }
}
