using System.IO;
using System.Text.RegularExpressions;

namespace Images.Tests;

/// <summary>Toasts and status lines come from the string resources, so every language can translate them.</summary>
public sealed class NoLiteralStatusTextTests
{
    // A toast or status call whose message, or either branch of a simple condition, is a string literal.
    // An empty literal clears the line and is allowed.
    private static readonly Regex LiteralMessage = new(
        @"\b(?:Toast|ToastWithUndo|ShowToast|SetStatus|ShowUpdateStatus)\(\s*(?:[\w.!]+\s*\?\s*)?(?:\$@|@\$|\$|@)?""(?!"")",
        RegexOptions.CultureInvariant);

    [Fact]
    public void AppSource_PassesNoLiteralTextToToastOrStatusCalls()
    {
        var root = Path.Combine(RepositoryRoot(), "src", "Images");
        var offenders = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"))
            .SelectMany(path =>
            {
                var text = File.ReadAllText(path);
                return LiteralMessage.Matches(text).Select(match =>
                {
                    var line = text.AsSpan(0, match.Index).Count('\n') + 1;
                    var end = text.IndexOf('\n', match.Index);
                    var snippet = (end < 0 ? text[match.Index..] : text[match.Index..end]).Trim();
                    return $"{Path.GetRelativePath(root, path)}:{line}: {snippet}";
                });
            })
            .ToArray();

        Assert.Empty(offenders);
    }

    // V140-105: secondary-status and operation lines and every Recovery Center description come from resources too.
    private static readonly Regex DescribedCall = new(
        @"\b(?:ShowSecondaryStatus|BeginOperationStatus|RecordWriteback|RecordMove|RecordRecycleBin|RecordRename|RecordTransfer)\(",
        RegexOptions.CultureInvariant);

    // A word, a space and another letter: a sentence rather than a glyph, separator or file name.
    private static readonly Regex Sentence = new(@"[A-Za-z]{2,} [A-Za-z]", RegexOptions.CultureInvariant);

    [Fact]
    public void AppSource_PassesNoLiteralSentenceToStatusOrRecoveryCalls()
    {
        Assert.Single(LiteralSentences("_recoveryCenter.RecordRename(path, $\"Renamed {Path.GetFileName(path)} to {next}.\", detail);"));
        Assert.Empty(LiteralSentences("ShowSecondaryStatus(Strings.Title, Strings.Format(nameof(Strings.Detail), name), \"\\uE783\");"));

        var root = Path.Combine(RepositoryRoot(), "src", "Images");
        var offenders = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"))
            .SelectMany(path =>
            {
                var text = File.ReadAllText(path);
                return LiteralSentences(text).Select(literal =>
                    $"{Path.GetRelativePath(root, path)}:{text.AsSpan(0, literal.Index).Count('\n') + 1}: {literal.Text}");
            })
            .ToArray();

        Assert.Empty(offenders);
    }

    private static IEnumerable<(int Index, string Text)> LiteralSentences(string text)
        => DescribedCall.Matches(text)
            .SelectMany(match => LiteralsInCall(text, match.Index + match.Length))
            .Where(literal => Sentence.IsMatch(literal.Text));

    // The string literals between a call's opening parenthesis and its matching close; interpolation holes read as X.
    private static List<(int Index, string Text)> LiteralsInCall(string text, int i)
    {
        var found = new List<(int, string)>();
        var depth = 1;
        while (i < text.Length && depth > 0)
        {
            var c = text[i];
            if (c == '\'')
            {
                i = SkipChar(text, i);
            }
            else if (c == '"')
            {
                var start = PrefixStart(text, i);
                var (end, body) = ReadString(text, i, text[start..i]);
                found.Add((start, body));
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
                i++;
            }
        }

        return found;
    }

    private static int PrefixStart(string text, int quote)
    {
        var start = quote;
        while (start > 0 && text[start - 1] is '$' or '@')
            start--;
        return start;
    }

    private static (int End, string Body) ReadString(string text, int quote, string prefix)
    {
        var interpolated = prefix.Contains('$');
        var verbatim = prefix.Contains('@');
        var body = new System.Text.StringBuilder();
        var i = quote + 1;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '"' && verbatim && i + 1 < text.Length && text[i + 1] == '"')
            {
                body.Append('"');
                i += 2;
            }
            else if (c == '"')
            {
                return (i + 1, body.ToString());
            }
            else if (c == '\\' && !verbatim)
            {
                body.Append(text, i, Math.Min(2, text.Length - i));
                i += 2;
            }
            else if (interpolated && (c is '{' or '}') && i + 1 < text.Length && text[i + 1] == c)
            {
                body.Append(c);
                i += 2;
            }
            else if (interpolated && c == '{')
            {
                i = SkipHole(text, i + 1);
                body.Append('X');
            }
            else
            {
                body.Append(c);
                i++;
            }
        }

        return (i, body.ToString());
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
                i = ReadString(text, i, text[PrefixStart(text, i)..i]).End;
                continue;
            }

            if (c == '\'')
            {
                i = SkipChar(text, i);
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

    private static int SkipChar(string text, int i)
        => i + 1 < text.Length && text[i + 1] == '\\' ? text.IndexOf('\'', i + 3) + 1 : i + 3;

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;

        return directory?.FullName
               ?? throw new DirectoryNotFoundException("Could not locate the Images repository root.");
    }
}
