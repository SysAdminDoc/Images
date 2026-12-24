using System.IO;
using System.Text.RegularExpressions;

namespace Images.Tests;

/// <summary>
/// Reads installer/Images.iss and expands its file type table the way the Inno Setup
/// preprocessor does, so tests see the registry entries setup writes and not the templates.
/// </summary>
internal sealed class InstallerScript
{
    private readonly Dictionary<string, string> _defines;

    private InstallerScript(string text)
    {
        // A trailing backslash continues a string on the next line.
        Text = Regex.Replace(text.ReplaceLineEndings("\n"), "\"\\s*\\+\\s*\\\\\\n\\s*\"", "");
        _defines = Regex.Matches(Text, "^\\s*#define (\\w+)\\s+\"([^\"]*)\"$", RegexOptions.Multiline)
            .ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value);
        FileTypes = Regex.Matches(Text, "^#define FileTypes\\[\\d+\\] \"([^\"]*)\"$", RegexOptions.Multiline)
            .Select(match => match.Groups[1].Value.Split('|'))
            .Select(fields => new FileType(fields[0], fields[1], fields[2], fields[3].Split(' ')))
            .ToArray();
        RegistryEntries = ExpandRegistry().ToArray();
    }

    public string Text { get; }

    /// <summary>The table's rows. The first one is the generic type.</summary>
    public IReadOnlyList<FileType> FileTypes { get; }

    public IReadOnlyList<Entry> RegistryEntries { get; }

    public string GenericProgId => _defines["MyAppProgID"];

    public string[] RetiredExtensions => _defines["RetiredExtensions"].Split(' ');

    public static InstallerScript Load()
        => new(File.ReadAllText(Path.Combine(RepositoryRoot(), "installer", "Images.iss")));

    /// <summary>One [Code] function or procedure, from its heading to its closing end.</summary>
    public string Routine(string name)
    {
        var routine = Regex.Match(
            Text,
            $"^(?:function|procedure) {name}\\b.*?^end;",
            RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.True(routine.Success, $"[Code] has no routine called {name}.");
        return routine.Value;
    }

    public static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Images.sln")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate the repository root.");
    }

    private IEnumerable<Entry> ExpandRegistry()
    {
        var section = Regex.Match(
            Text,
            "^\\[Registry\\]\\n(.*?)(?=^\\[\\w+\\]\\n|\\z)",
            RegexOptions.Multiline | RegexOptions.Singleline);
        var templates = new Dictionary<string, List<string>> { [""] = [] };
        var current = "";
        foreach (var line in section.Groups[1].Value.Split('\n').Select(line => line.Trim()))
        {
            if (line.StartsWith("#sub ", StringComparison.Ordinal))
                templates[current = line["#sub ".Length..]] = [];
            else if (line == "#endsub")
                current = "";
            else if (line.StartsWith("Root:", StringComparison.Ordinal))
                templates[current].Add(line);
        }

        IEnumerable<Entry> Expand(string template, Dictionary<string, string> values)
            => templates.GetValueOrDefault(template, []).Select(line => ParseEntry(line, values));

        var entries = Expand("", []).ToList();
        foreach (var type in FileTypes)
        {
            var values = new Dictionary<string, string>
            {
                ["ProgID"] = type.ProgId,
                ["TypeName"] = type.TypeName,
                ["TypeIcon"] = type.Icon,
            };
            entries.AddRange(Expand("RegisterFileType", values));
            foreach (var extension in type.Extensions)
                entries.AddRange(Expand("RegisterExtension", new(values) { ["Ext"] = extension }));
        }

        foreach (var extension in FileTypes.Skip(1).SelectMany(type => type.Extensions).Concat(RetiredExtensions))
            entries.AddRange(Expand("ForgetGenericType", new() { ["Ext"] = extension }));
        return entries;
    }

    private Entry ParseEntry(string line, Dictionary<string, string> values)
    {
        var expanded = Regex.Replace(line, "\\{#(\\w+)\\}", match =>
            values.GetValueOrDefault(match.Groups[1].Value) ?? _defines[match.Groups[1].Value]);
        return new Entry(Regex.Matches(expanded, "(\\w+):\\s*(?:\"((?:[^\"]|\"\")*)\"|([^;\"]*))(?:;|$)")
            .ToDictionary(
                match => match.Groups[1].Value,
                match => match.Groups[2].Success
                    ? match.Groups[2].Value.Replace("\"\"", "\"", StringComparison.Ordinal)
                    : match.Groups[3].Value.Trim()));
    }

    internal sealed record FileType(string ProgId, string TypeName, string Icon, string[] Extensions);

    internal sealed class Entry(Dictionary<string, string> parameters)
    {
        private string this[string parameter] => parameters.GetValueOrDefault(parameter, "");

        public string Subkey => this["Subkey"];

        public string ValueName => this["ValueName"];

        public string ValueData => this["ValueData"];

        public bool WritesValue => this["ValueType"] is not ("" or "none");

        public bool HasFlag(string flag) => this["Flags"].Split(' ').Contains(flag);

        public override string ToString()
            => string.Join("; ", parameters.Select(parameter => $"{parameter.Key}: {parameter.Value}"));
    }
}
