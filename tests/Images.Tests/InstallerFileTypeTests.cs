using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Images.Services;

namespace Images.Tests;

public sealed class InstallerFileTypeTests
{
    private const string Classes = @"Software\Classes\";
    private const string Capabilities = @"Software\Images\Capabilities\FileAssociations";

    // ZIP, RAR and 7z open as books, but Images has no business offering to be their type.
    private static readonly string[] GeneralArchives = [".zip", ".rar", ".7z"];

    private static readonly InstallerScript Script = InstallerScript.Load();

    public static TheoryData<string, string[]> Families => new()
    {
        { "Images.JPEG", [".jpg", ".jpeg", ".jfif", ".jpe", ".jif"] },
        { "Images.PNG", [".png", ".apng"] },
        { "Images.GIF", [".gif"] },
        { "Images.WebP", [".webp"] },
        { "Images.HEIC", [".heic", ".heif", ".hif"] },
        { "Images.AVIF", [".avif"] },
        { "Images.JPEGXL", [".jxl"] },
        { "Images.TIFF", [".tif", ".tiff"] },
        { "Images.RAW", SupportedImageFormats.RawExtensions },
        { "Images.Photoshop", [".psd", ".psb"] },
        { "Images.SVG", [".svg", ".svgz"] },
        { "Images.Comic", [".cbz", ".cbr", ".cb7"] },
        { "Images.Document", SupportedImageFormats.DocumentPreviewExtensions },
    };

    [Theory]
    [MemberData(nameof(Families))]
    public void Family_HasItsOwnTypeNameIconAndExtensions(string progId, string[] extensions)
    {
        var type = Assert.Single(Script.FileTypes, type => type.ProgId == progId);
        Assert.Equal(extensions.Order(), type.Extensions.Order());

        var typeName = Assert.Single(Script.RegistryEntries, entry => entry.Subkey == Classes + progId && entry.ValueName == "");
        Assert.NotEmpty(typeName.ValueData);
        Assert.Single(Script.FileTypes, other => other.TypeName == typeName.ValueData);

        var icon = Assert.Single(Script.RegistryEntries, entry => entry.Subkey == Classes + progId + @"\DefaultIcon").ValueData;
        Assert.StartsWith(@"{app}\FileTypes\", icon);
        Assert.Single(Script.FileTypes, other => other.Icon == icon);

        var command = Assert.Single(Script.RegistryEntries, entry => entry.Subkey == Classes + progId + @"\shell\open\command");
        Assert.Equal("\"{app}\\Images.exe\" \"%1\"", command.ValueData);
    }

    [Theory]
    [MemberData(nameof(Families))]
    public void FamilyIcon_HasEveryExplorerSizeWithRealAlpha(string progId, string[] _)
    {
        var icon = Path.GetFileName(Assert.Single(Script.FileTypes, type => type.ProgId == progId).Icon);
        var source = Path.Combine(InstallerScript.RepositoryRoot(), "src", "Images", "Resources", "FileTypes", icon);
        using var stream = File.OpenRead(source);
        var frames = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames;

        Assert.Equal([16, 20, 24, 32, 40, 48, 64, 256], frames.Select(frame => frame.PixelWidth).Order());
        foreach (var frame in frames)
        {
            Assert.Equal(frame.PixelWidth, frame.PixelHeight);
            Assert.Equal(0, Alpha(frame, 0, 0));
            Assert.Equal(255, Alpha(frame, frame.PixelWidth / 2, frame.PixelHeight / 2));
        }

        // Setup copies the publish folder, so an icon the build leaves behind is a blank icon in Explorer.
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "FileTypes", icon)), $"{icon} isn't copied to the build output.");
    }

    [Fact]
    public void EveryExtension_IsRegisteredOnceUnderOneType()
    {
        var extensions = Script.FileTypes.SelectMany(type => type.Extensions).ToArray();
        Assert.Equal(extensions.Distinct().Order(), extensions.Order());

        var capabilities = Script.RegistryEntries.Where(entry => entry.Subkey == Capabilities).ToArray();
        Assert.Equal(extensions.Order(), capabilities.Select(entry => entry.ValueName).Order());

        foreach (var type in Script.FileTypes)
        {
            foreach (var extension in type.Extensions)
            {
                Assert.Equal(type.ProgId, Assert.Single(capabilities, entry => entry.ValueName == extension).ValueData);
                Assert.Equal(type.ProgId, Assert.Single(OpenWithEntries(extension), entry => entry.WritesValue).ValueName);
            }
        }
    }

    [Fact]
    public void RegisteredExtensions_AreTheOnesTheAppOpens()
    {
        var registered = Script.FileTypes.SelectMany(type => type.Extensions);

        Assert.Equal(SupportedImageFormats.Extensions.Except(GeneralArchives).Order(), registered.Order());
    }

    [Fact]
    public void GenericType_StaysRegisteredSoAnExistingDefaultKeepsWorking()
    {
        // Windows keeps a user's choice as the ProgID, and 0.2.32 only had this one.
        Assert.Equal("Images.File", Script.GenericProgId);
        Assert.Equal("Images.File", Script.FileTypes[0].ProgId);
        Assert.Contains(Script.RegistryEntries, entry => entry.Subkey == Classes + @"Images.File\shell\open\command" && entry.WritesValue);
        Assert.Equal(
            @"{app}\Images.exe,0",
            Assert.Single(Script.RegistryEntries, entry => entry.Subkey == Classes + @"Images.File\DefaultIcon").ValueData);
    }

    [Fact]
    public void ExtensionsThatLeftTheGenericType_LoseItsOpenWithEntry()
    {
        var moved = Script.FileTypes.Skip(1).SelectMany(type => type.Extensions).Concat(Script.RetiredExtensions).ToArray();
        Assert.Superset(new HashSet<string> { ".mng", ".mvg", ".msvg", ".tim" }, moved.ToHashSet());
        foreach (var extension in moved)
        {
            var stale = Assert.Single(OpenWithEntries(extension), entry => entry.HasFlag("deletevalue"));
            Assert.Equal(Script.GenericProgId, stale.ValueName);
            Assert.False(stale.WritesValue);
        }

        Assert.DoesNotContain(
            Script.FileTypes[0].Extensions.SelectMany(OpenWithEntries),
            entry => entry.HasFlag("deletevalue"));
        Assert.Contains(
            @"RegDeleteValue(HKCU, 'Software\Classes\{#FirstWord(Rest)}\OpenWithProgids', '{#MyAppProgID}');",
            Script.Routine("RemovePerUserInstallShadow"));
    }

    [Fact]
    public void Upgrade_InstallsOverTheOldVersion_AndRemovesNothingBeforeTheFilesInUsePage()
    {
        // Setup calls PrepareToInstall before its files-in-use page, where the user can still cancel.
        // It only ends the thumbnail surrogates holding the old handler, so the upgrade can replace
        // it now; nothing is removed or uninstalled there.
        var prepare = Script.Routine("PrepareToInstall");
        Assert.Contains(@"/FI ""MODULES eq Images.ThumbnailProvider.dll""", prepare);
        Assert.DoesNotMatch(@"(?i)RemoveOldCopies|Uninstall|DelTree|DeleteFile|RegDelete", prepare);
        var step = Script.Routine("CurStepChanged");
        Assert.Matches(@"CurStep = ssInstall then\s+begin\s+RemoveOldCopies;", step);

        // The old uninstaller runs only for a copy in another folder; in the same folder it would
        // queue the in-use thumbnail handler for deletion where the new one lands.
        var remove = Script.Routine("RemoveOldCopies");
        Assert.Matches(@"CompareText\(RemoveBackslashUnlessRoot\(PreviousDir\), RemoveBackslashUnlessRoot\(ExpandConstant\('\{app\}'\)\)\) <> 0\) then\s+begin\s+if not RunMachineUninstallerFromKey", remove);
    }

    [Fact]
    public void Upgrade_CarriesAssociationsOverForEveryType()
    {
        var progIdCheck = Script.Routine("IsImagesProgId");
        Assert.Contains("CompareText(ProgId, '{#Field(FileTypes[Row], 0)}') = 0", progIdCheck);
        Assert.Contains("#for {Row = 0; Row < DimOf(FileTypes); Row++}", progIdCheck);
        Assert.Contains("IsImagesProgId(", Script.Routine("IsImagesDefaultFor"));
        Assert.Contains("IsImagesProgId(", Script.Routine("HasImagesOpenWithEntry"));

        var associated = Script.Routine("IsImagesAssociatedInRoot");
        Assert.Contains("IsImagesDefaultFor(RootKey, '.jpg')", associated);
        Assert.Contains("IsImagesDefaultFor(RootKey, '.png')", associated);
        Assert.Contains("HasImagesOpenWithEntry(RootKey, '.jpg')", associated);
    }

    [Fact]
    public void Uninstall_RemovesWhatSetupWroteAndNothingElse()
    {
        var ownedKeys = Script.RegistryEntries.Where(entry => entry.HasFlag("uninsdeletekey")).Select(entry => entry.Subkey).ToArray();
        foreach (var type in Script.FileTypes)
            Assert.Contains(Classes + type.ProgId, ownedKeys);

        // Deleting a whole key is only safe where the key carries the app's own name.
        Assert.All(ownedKeys, key => Assert.Matches(@"^Software\\(Classes\\(Applications\\)?)?Images\b", key));

        bool IsOwned(string key) => ownedKeys.Any(owned => key == owned || key.StartsWith(owned + @"\", StringComparison.Ordinal));
        Assert.All(
            Script.RegistryEntries.Where(entry => entry.WritesValue && !IsOwned(entry.Subkey)),
            entry => Assert.True(entry.HasFlag("uninsdeletevalue"), $"Stays behind after uninstall: {entry}"));

        // Setup creates these keys when they are missing, and must not delete them while someone else uses them.
        var shared = Script.FileTypes
            .SelectMany(type => type.Extensions)
            .SelectMany(extension => new[] { Classes + extension, Classes + extension + @"\OpenWithProgids" })
            .Append(@"Software\Images");
        foreach (var key in shared)
        {
            var writers = Script.RegistryEntries.Where(entry => entry.Subkey == key && !entry.HasFlag("deletevalue")).ToArray();
            Assert.True(writers.Length > 0 && writers.All(entry => entry.HasFlag("uninsdeletekeyifempty")), $"An empty {key} stays behind after uninstall.");
        }
    }

    [Fact]
    public void Explorer_IsToldAboutTheNewTypes()
        => Assert.Matches(@"(?m)^ChangesAssociations=yes$", Script.Text);

    private static IEnumerable<InstallerScript.Entry> OpenWithEntries(string extension)
        => Script.RegistryEntries.Where(entry => entry.Subkey == Classes + extension + @"\OpenWithProgids");

    private static byte Alpha(BitmapSource frame, int x, int y)
    {
        var pixel = new byte[4];
        new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0).CopyPixels(new System.Windows.Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return pixel[3];
    }
}
