using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Images.Services;

/// <summary>A program the user picked for Open with: the name shown in the menu and its full path.</summary>
public sealed record ExternalProgram(string Name, string Path);

/// <summary>
/// V140-230: the short list of programs behind Open with, kept in settings.db, and the launch that
/// hands them the selected photos. The paths go as separate arguments with no shell in between, so
/// a file name can't be read as a command or split at a space.
/// </summary>
public static class ExternalProgramService
{
    public const int MaxPrograms = 8;
    public const int MaxPhotos = 25;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<ExternalProgram> Load(SettingsService settings)
    {
        var json = settings.GetString(Keys.OpenWithPrograms);
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return (JsonSerializer.Deserialize<List<ExternalProgram>>(json, Json) ?? [])
                .Where(program => !string.IsNullOrWhiteSpace(program.Name) && System.IO.Path.IsPathFullyQualified(program.Path ?? ""))
                .Take(MaxPrograms)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Puts the program first in the list, once, and drops the oldest past <see cref="MaxPrograms"/>.</summary>
    public static ExternalProgram Add(SettingsService settings, string programPath)
    {
        var fullPath = System.IO.Path.GetFullPath(programPath);
        var program = new ExternalProgram(NameFor(fullPath), fullPath);
        Save(settings, Load(settings)
            .Where(existing => !existing.Path.Equals(fullPath, StringComparison.OrdinalIgnoreCase))
            .Prepend(program)
            .Take(MaxPrograms)
            .ToList());
        return program;
    }

    public static void Remove(SettingsService settings, string programPath)
        => Save(settings, Load(settings)
            .Where(existing => !existing.Path.Equals(programPath, StringComparison.OrdinalIgnoreCase))
            .ToList());

    /// <summary>V140-285: puts a removed program back at <paramref name="index"/>, as Undo does.</summary>
    public static void Restore(SettingsService settings, ExternalProgram program, int index)
    {
        var programs = Load(settings)
            .Where(existing => !existing.Path.Equals(program.Path, StringComparison.OrdinalIgnoreCase))
            .ToList();
        programs.Insert(Math.Clamp(index, 0, programs.Count), program);
        Save(settings, programs.Take(MaxPrograms).ToList());
    }

    /// <summary>One launch with up to <see cref="MaxPhotos"/> photos, each its own argument.</summary>
    public static ProcessStartInfo BuildStartInfo(ExternalProgram program, IReadOnlyList<string> photos)
    {
        var start = new ProcessStartInfo(program.Path)
        {
            UseShellExecute = false,
            WorkingDirectory = photos.Count > 0 ? System.IO.Path.GetDirectoryName(photos[0]) ?? "" : "",
        };
        foreach (var photo in photos.Take(MaxPhotos))
            start.ArgumentList.Add(System.IO.Path.GetFullPath(photo));
        return start;
    }

    internal static string NameFor(string programPath)
    {
        try
        {
            var description = FileVersionInfo.GetVersionInfo(programPath).FileDescription;
            if (!string.IsNullOrWhiteSpace(description))
                return description.Trim();
        }
        catch (FileNotFoundException)
        {
        }

        return System.IO.Path.GetFileNameWithoutExtension(programPath);
    }

    private static void Save(SettingsService settings, IReadOnlyList<ExternalProgram> programs)
        => settings.SetString(Keys.OpenWithPrograms, JsonSerializer.Serialize(programs, Json));
}
