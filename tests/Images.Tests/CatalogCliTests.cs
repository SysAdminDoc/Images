using System.IO;
using ImageMagick;
using Images.Services;
using System.Text.Json;

namespace Images.Tests;

public sealed class CatalogCliTests
{
    [Fact]
    public void TryParse_Search_RequiresExactTermsArgument()
    {
        Assert.True(CatalogCli.TryParse(["--catalog-search", "sunset beach"], out var request, out var error));
        Assert.Null(error);
        Assert.Equal(CatalogCliMode.Search, request!.Mode);
        Assert.Equal("sunset beach", request.SearchTerms);

        Assert.True(CatalogCli.TryParse(["--catalog-search"], out request, out error));
        Assert.Null(request);
        Assert.Contains("Usage:", error);
    }

    [Fact]
    public void TryParse_Near_UsesInvariantCoordinatesAndValidatesRanges()
    {
        Assert.True(CatalogCli.TryParse(["--catalog-near", "48.8583", "2.2945", "5"], out var request, out var error));
        Assert.Null(error);
        Assert.Equal(CatalogCliMode.Near, request!.Mode);
        Assert.Equal(5, request.RadiusKm);

        Assert.True(CatalogCli.TryParse(["--catalog-near", "91", "2", "5"], out request, out error));
        Assert.Null(request);
        Assert.Contains("Usage:", error);
    }

    [Fact]
    public void TryParse_RootLifecycleCommands_RequireExactArguments()
    {
        Assert.True(CatalogCli.TryParse(["--catalog-root-add", @"C:\Photos"], out var add, out var error));
        Assert.Null(error);
        Assert.Equal(CatalogCliMode.RootAdd, add!.Mode);
        Assert.Equal(@"C:\Photos", add.RootPath);

        Assert.True(CatalogCli.TryParse(["--catalog-root-list"], out var list, out error));
        Assert.Null(error);
        Assert.Equal(CatalogCliMode.RootList, list!.Mode);

        Assert.True(CatalogCli.TryParse(["--catalog-rescan", "extra"], out var invalid, out error));
        Assert.Null(invalid);
        Assert.Contains("Usage:", error);
    }

    [Fact]
    public void TryParse_Stacks_AcceptsDefaultsOrValidatedThresholds()
    {
        Assert.True(CatalogCli.TryParse(["--catalog-stacks"], out var defaults, out var error));
        Assert.Null(error);
        Assert.Equal(CatalogCliMode.Stacks, defaults!.Mode);
        Assert.Equal(6, defaults.MaxHashDistance);

        Assert.True(CatalogCli.TryParse(["--catalog-stacks", "4", "30", "100"], out var custom, out error));
        Assert.Null(error);
        Assert.Equal(4, custom!.MaxHashDistance);
        Assert.Equal(30, custom.MaxCaptureSeconds);
        Assert.Equal(100, custom.MaxGeoDistanceMeters);

        Assert.True(CatalogCli.TryParse(["--catalog-stacks", "65", "30", "100"], out var invalid, out error));
        Assert.Null(invalid);
        Assert.Contains("Usage:", error);
    }

    [Fact]
    public void TryParse_Trips_AcceptsDefaultsOrValidatedThresholds()
    {
        Assert.True(CatalogCli.TryParse(["--catalog-trips", "48.8566", "2.3522"], out var defaults, out var error));
        Assert.Null(error);
        Assert.Equal(CatalogCliMode.Trips, defaults!.Mode);
        Assert.Equal(50, defaults.MinTripDistanceKm);
        Assert.Equal(1, defaults.MaxTripGapDays);

        Assert.True(CatalogCli.TryParse(["--catalog-trips", "48.8566", "2.3522", "100", "3"], out var custom, out error));
        Assert.Null(error);
        Assert.Equal(100, custom!.MinTripDistanceKm);
        Assert.Equal(3, custom.MaxTripGapDays);

        Assert.True(CatalogCli.TryParse(["--catalog-trips", "91", "2"], out var invalid, out error));
        Assert.Null(invalid);
        Assert.Contains("Usage:", error);
    }

    [Fact]
    public void TryParse_Events_AcceptsDefaultOrValidatedGap()
    {
        Assert.True(CatalogCli.TryParse(["--catalog-events"], out var defaults, out var error));
        Assert.Null(error);
        Assert.Equal(CatalogCliMode.Events, defaults!.Mode);
        Assert.Equal(6, defaults.MaxEventGapHours);

        Assert.True(CatalogCli.TryParse(["--catalog-events", "12.5"], out var custom, out error));
        Assert.Null(error);
        Assert.Equal(12.5, custom!.MaxEventGapHours);

        Assert.True(CatalogCli.TryParse(["--catalog-events", "745"], out var invalid, out error));
        Assert.Null(invalid);
        Assert.Contains("Usage:", error);
    }

    [Fact]
    public void Execute_Search_PrintsOneMatchingPathPerLine()
    {
        using var temp = TestDirectory.Create();
        var expected = WriteImage(temp.Path, "sunset.png");
        WriteImage(temp.Path, "portrait.png");
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        catalog.Rebuild([temp.Path]);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = CatalogCli.Execute(
            new CatalogCliRequest(CatalogCliMode.Search, SearchTerms: "sunset"),
            output,
            error,
            catalog);

        Assert.Equal(0, exitCode);
        Assert.Equal(expected, output.ToString().Trim());
        Assert.Contains("Matched 1 catalog assets.", error.ToString());
    }

    [Fact]
    public void Execute_RootLifecycle_AddsListsRescansAndRemovesWithoutWindows()
    {
        using var temp = TestDirectory.Create();
        var image = WriteImage(temp.Path, "watched.png");
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(0, CatalogCli.Execute(new CatalogCliRequest(CatalogCliMode.RootAdd, RootPath: temp.Path), output, error, catalog));
        Assert.NotNull(catalog.GetByPath(image));

        output.GetStringBuilder().Clear();
        error.GetStringBuilder().Clear();
        Assert.Equal(0, CatalogCli.Execute(new CatalogCliRequest(CatalogCliMode.RootList), output, error, catalog));
        Assert.Equal(temp.Path, output.ToString().Trim());

        Assert.Equal(0, CatalogCli.Execute(new CatalogCliRequest(CatalogCliMode.Rescan), output, error, catalog));
        Assert.Equal(0, CatalogCli.Execute(new CatalogCliRequest(CatalogCliMode.RootRemove, RootPath: temp.Path), output, error, catalog));
        Assert.Empty(catalog.GetRoots());
        Assert.Null(catalog.GetByPath(image));
    }

    [Fact]
    public void Execute_RootRelink_MovesTheSearchIndexRowsToo_AndExitsNonZeroForAFolderOfOtherFiles()
    {
        using var temp = TestDirectory.Create();
        var oldRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "usb-photos")).FullName;
        WriteImage(oldRoot, "sunset-over-water.png");
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        var indexPath = Path.Combine(temp.Path, "semantic-index.db");
        using (var search = new SemanticSearchService(indexPath, catalog))
            search.Rebuild([oldRoot]);
        var newRoot = Path.Combine(temp.Path, "new-drive-photos");
        Directory.Move(oldRoot, newRoot);
        var empty = Directory.CreateDirectory(Path.Combine(temp.Path, "empty")).FullName;
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(2, CatalogCli.Execute(new CatalogCliRequest(CatalogCliMode.RootRelink, RootPath: oldRoot, NewRootPath: empty), output, error, catalog, semanticIndexPath: indexPath));
        Assert.Equal(oldRoot, Assert.Single(catalog.GetRoots()).RootPath);

        Assert.Equal(0, CatalogCli.Execute(new CatalogCliRequest(CatalogCliMode.RootRelink, RootPath: oldRoot, NewRootPath: newRoot), output, error, catalog, semanticIndexPath: indexPath));
        Assert.Equal(newRoot, Assert.Single(catalog.GetRoots()).RootPath);
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={indexPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT source_path FROM semantic_assets UNION ALL SELECT root_path FROM semantic_roots;";
        using var reader = cmd.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read())
            paths.Add(reader.GetString(0));
        Assert.Equal([Path.Combine(newRoot, "sunset-over-water.png"), newRoot], paths);

        Assert.True(CatalogCli.TryParse(["--catalog-root-relink", @"E:\Photos"], out var invalid, out var usage));
        Assert.Null(invalid);
        Assert.Contains("Usage:", usage);
    }

    [Fact]
    public void Execute_Stacks_PrintsOneJsonObjectPerNearDuplicateGroup()
    {
        using var temp = TestDirectory.Create();
        var first = WriteImage(temp.Path, "burst-a.png", MagickColors.Red);
        var second = WriteImage(temp.Path, "burst-b.png", MagickColors.Blue);
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        catalog.Rebuild([temp.Path]);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = CatalogCli.Execute(
            new CatalogCliRequest(CatalogCliMode.Stacks),
            output,
            error,
            catalog);

        Assert.Equal(0, exitCode);
        using var document = JsonDocument.Parse(output.ToString().Trim());
        var assets = document.RootElement.GetProperty("assets").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Contains(first, assets);
        Assert.Contains(second, assets);
        Assert.Contains("Found 1 near-duplicate stacks.", error.ToString());
    }

    [Fact]
    public void Execute_Trips_PrintsCatalogBackedJsonObject()
    {
        using var temp = TestDirectory.Create();
        var away = WriteImageWithExif(temp.Path, "paris.jpg");
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        catalog.Rebuild([temp.Path]);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = CatalogCli.Execute(
            new CatalogCliRequest(CatalogCliMode.Trips, HomeLatitude: 40.7128, HomeLongitude: -74.0060),
            output,
            error,
            catalog);

        Assert.Equal(0, exitCode);
        using var document = JsonDocument.Parse(output.ToString().Trim());
        Assert.Equal(away, document.RootElement.GetProperty("cover").GetString());
        Assert.Equal(away, Assert.Single(document.RootElement.GetProperty("assets").EnumerateArray()).GetString());
        Assert.Contains("Found 1 catalog trips.", error.ToString());
    }

    [Fact]
    public void Execute_Events_PrintsCatalogBackedJsonObjectWithKeyPhoto()
    {
        using var temp = TestDirectory.Create();
        var first = WriteImage(temp.Path, "first.png", MagickColors.Red);
        var second = WriteImage(temp.Path, "second.png", MagickColors.Blue);
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        catalog.Rebuild([temp.Path]);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = CatalogCli.Execute(
            new CatalogCliRequest(CatalogCliMode.Events),
            output,
            error,
            catalog);

        Assert.Equal(0, exitCode);
        using var document = JsonDocument.Parse(output.ToString().Trim());
        Assert.Contains(document.RootElement.GetProperty("keyPhoto").GetString(), new[] { first, second });
        var assets = document.RootElement.GetProperty("assets").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Contains(first, assets);
        Assert.Contains(second, assets);
        Assert.Contains("Found 1 catalog events.", error.ToString());
    }

    private static string WriteImage(string folder, string name)
        => WriteImage(folder, name, MagickColors.Red);

    private static string WriteImage(string folder, string name, IMagickColor<float> color)
    {
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(color, 4, 4) { Format = MagickFormat.Png };
        image.Write(path);
        return path;
    }

    private static string WriteImageWithExif(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.Blue, 16, 12) { Format = MagickFormat.Jpeg };
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.GPSLatitude, [new Rational(48, 1), new Rational(51, 1), new Rational(30, 1)]);
        exif.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif.SetValue(ExifTag.GPSLongitude, [new Rational(2, 1), new Rational(17, 1), new Rational(40, 1)]);
        exif.SetValue(ExifTag.GPSLongitudeRef, "E");
        exif.SetValue(ExifTag.DateTimeOriginal, "2026:07:15 14:30:00");
        exif.SetValue(ExifTag.OffsetTimeOriginal, "+00:00");
        image.SetProfile(exif);
        image.Write(path);
        return path;
    }
}
