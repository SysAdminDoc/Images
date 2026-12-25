using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class ExternalProgramServiceTests
{
    [Fact]
    public void BuildStartInfo_HandsEachPhotoOverAsItsOwnArgument_WithNoShell_UpTo25()
    {
        var program = new ExternalProgram("Editor", @"C:\Tools\editor.exe");
        var photos = Enumerable.Range(1, 30).Select(i => $@"C:\My Photos\trip ""{i}"" & more.jpg").ToList();

        var start = ExternalProgramService.BuildStartInfo(program, photos);

        Assert.False(start.UseShellExecute);
        Assert.Equal(@"C:\Tools\editor.exe", start.FileName);
        Assert.Equal(ExternalProgramService.MaxPhotos, start.ArgumentList.Count);
        Assert.Equal(photos.Take(25), start.ArgumentList);
        Assert.Equal(@"C:\My Photos", start.WorkingDirectory);
    }

    [Fact]
    public void Add_KeepsEachProgramOnceNewestFirst_AndRemoveForgetsIt()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

        ExternalProgramService.Add(settings, notepad);
        ExternalProgramService.Add(settings, explorer);
        ExternalProgramService.Add(settings, notepad.ToUpperInvariant());

        var programs = ExternalProgramService.Load(settings);
        Assert.Equal(2, programs.Count);
        Assert.Equal(notepad, programs[0].Path, ignoreCase: true);
        Assert.All(programs, program => Assert.False(string.IsNullOrWhiteSpace(program.Name)));

        ExternalProgramService.Remove(settings, notepad);
        Assert.Equal(explorer, Assert.Single(ExternalProgramService.Load(settings)).Path, ignoreCase: true);
    }
}
