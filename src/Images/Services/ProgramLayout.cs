using System.IO;
using System.Text.Json;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Images' own files and folders in the folder a sandboxed program runs from (V140-336), read from
/// the .deps.json beside each of its programs: the programs themselves, their runtime, native and
/// resource files, and the folders Images ships. Anything else in the folder, such as the rest of
/// Downloads when a portable copy was unpacked there, isn't Images' and is never opened to a sandbox.
/// </summary>
internal sealed record ProgramLayout(IReadOnlySet<string> Files, IReadOnlySet<string> Folders)
{
    private const string DepsSuffix = ".deps.json";

    // The data and runtimes Images copies beside its programs.
    private static readonly string[] ShippedFolders = ["Codecs"];

    // The .NET programs Images ships, each with its .deps.json.
    private static readonly string[] OwnPrograms = ["Images", "Images.DecodeHost", "Images.ScriptHost"];

    // A build that isn't for one runtime lists its natives (ImageMagick's among them) under runtimeTargets.
    private static readonly string[] AssetKinds = ["runtime", "native", "runtimeTargets", "resources"];

    /// <exception cref="IOException">
    /// <paramref name="programStem"/> has no .deps.json, so its files can't be told from others, or one can't be read.
    /// </exception>
    public static ProgramLayout Read(string directory, string programStem)
    {
        if (!File.Exists(Path.Combine(directory, programStem + DepsSuffix)))
            throw new IOException(Strings.Format(nameof(Strings.ProgramLayoutMissingDependenciesFormat), programStem, DepsSuffix, directory));

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(ShippedFolders, StringComparer.OrdinalIgnoreCase);
        // Another program's .deps.json beside a portable copy names its own folders, which aren't Images'.
        foreach (var stem in OwnPrograms.Append(programStem).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var name = stem + DepsSuffix;
            var deps = Path.Combine(directory, name);
            if (!File.Exists(deps))
                continue;

            files.UnionWith([name, stem + ".runtimeconfig.json", stem + ".exe", stem + ".dll"]);
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(deps));
                AddAssets(document.RootElement, directory, files, folders);
            }
            catch (JsonException ex)
            {
                throw new IOException(Strings.Format(nameof(Strings.ProgramLayoutUnreadableFormat), name, ex.Message), ex);
            }
        }

        return new ProgramLayout(files, folders);
    }

    private static void AddAssets(JsonElement root, string directory, HashSet<string> files, HashSet<string> folders)
    {
        if (!root.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
            return;

        foreach (var target in targets.EnumerateObject())
        {
            if (target.Value.ValueKind != JsonValueKind.Object)
                continue;

            foreach (var library in target.Value.EnumerateObject())
            {
                if (library.Value.ValueKind != JsonValueKind.Object)
                    continue;

                foreach (var kind in AssetKinds)
                {
                    if (!library.Value.TryGetProperty(kind, out var assets) || assets.ValueKind != JsonValueKind.Object)
                        continue;

                    foreach (var asset in assets.EnumerateObject())
                        AddAsset(asset, kind, directory, files, folders);
                }
            }
        }
    }

    // A published program has its runtime and native files beside it under their own names, and a
    // build keeps natives in a runtimes folder; a resource goes in its culture's folder either way.
    private static void AddAsset(JsonProperty asset, string kind, string directory, HashSet<string> files, HashSet<string> folders)
    {
        var path = asset.Name.Replace('\\', '/');
        var fileName = path[(path.LastIndexOf('/') + 1)..];
        if (fileName.Length == 0 || fileName is "." or "..")
            return;

        if (kind == "resources")
        {
            if (asset.Value.ValueKind == JsonValueKind.Object &&
                asset.Value.TryGetProperty("locale", out var locale) &&
                locale.GetString() is { Length: > 0 } culture &&
                culture.IndexOfAny(['/', '\\', '.']) < 0)
                folders.Add(culture);
            return;
        }

        files.Add(fileName);
        var slash = path.IndexOf('/');
        if (slash > 0 && path[..slash] is var top && top is not ("." or "..") &&
            !File.Exists(Path.Combine(directory, fileName)) && Directory.Exists(Path.Combine(directory, top)))
            folders.Add(top);
    }
}
