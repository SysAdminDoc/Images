using System.IO;
using System.IO.Compression;
using System.Text;
using Images.Services;

namespace Images.Tests;

public sealed class ReverseGeocodeServiceTests
{
    [Fact]
    public void Lookup_NamesTheNearestTownAndNothingFarFromEveryTown()
    {
        using var temp = TestDirectory.Create();
        var index = Path.Combine(temp.Path, "cities.tsv.gz");
        using (var gzip = new GZipStream(File.Create(index), CompressionLevel.Fastest))
        using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
        {
            writer.Write("Venice\tFlorida\tUnited States\t27.0998\t-82.4543\n");
            writer.Write("North Port\tFlorida\tUnited States\t27.0442\t-82.2359\n");
            writer.Write("Waiyevo\tNorthern\tFiji\t-16.79\t179.98\n");
            writer.Write("broken line\n");
        }

        var places = new ReverseGeocodeService(index);

        Assert.Equal(3, places.PlaceCount);
        Assert.Equal("Venice, Florida, United States", places.Lookup(27.10, -82.43)?.Display);
        Assert.Equal("North Port", places.Lookup(27.05, -82.20)?.City);
        // Across the date line from Waiyevo, about 8 miles away.
        Assert.Equal("Waiyevo", places.Lookup(-16.8, -179.9)?.City);
        // The middle of the Gulf of Mexico is more than 150 km from both towns.
        Assert.Null(places.Lookup(25.0, -90.0));
        Assert.Null(new ReverseGeocodeService(Path.Combine(temp.Path, "missing.gz")).Lookup(27.1, -82.4));
    }

    [Fact]
    public void BundledTable_NamesVeniceFlorida()
    {
        var places = ReverseGeocodeService.Shared;

        Assert.True(places.IsAvailable, places.IndexPath);
        Assert.True(places.PlaceCount > 50_000);
        Assert.Equal("Venice, Florida, United States", places.Lookup(27.0998, -82.4543)?.Display);
        Assert.Equal("Venice, Veneto, Italy", places.Lookup(45.4371, 12.3327)?.Display);
    }
}
