using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Images.Services;

/// <summary>A town, its first-level region and its country.</summary>
public sealed record PlaceName(string City, string Region, string Country)
{
    public string Display => string.Join(
        ", ",
        new[] { City, Region, Country }
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .Distinct(StringComparer.OrdinalIgnoreCase));
}

/// <summary>
/// Names the town nearest a GPS position from the GeoNames table bundled under
/// Codecs\GeoNames (CC BY 4.0, refreshed by scripts/Prepare-GeoNamesBundle.ps1). Lookups read
/// only that file and never touch the network.
/// </summary>
public sealed class ReverseGeocodeService
{
    /// <summary>Beyond this (about 93 miles) a photo is far from every town in the table.</summary>
    public const double MaxDistanceKm = 150;

    private const double EarthRadiusKm = 6371.0088;
    private const double SearchDegrees = MaxDistanceKm / 111.0;

    public static string DefaultIndexPath { get; } =
        Path.Combine(AppContext.BaseDirectory, "Codecs", "GeoNames", "cities.tsv.gz");

    public static ReverseGeocodeService Shared { get; } = new(DefaultIndexPath);

    private readonly string _indexPath;
    private readonly Lazy<PlaceIndex?> _index;

    public ReverseGeocodeService(string indexPath)
    {
        _indexPath = indexPath;
        _index = new Lazy<PlaceIndex?>(() => PlaceIndex.Load(indexPath), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string IndexPath => _indexPath;
    public bool IsAvailable => File.Exists(_indexPath);
    public int PlaceCount => _index.Value?.Count ?? 0;

    public PlaceName? Lookup(double latitude, double longitude)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude) ||
            latitude is < -90 or > 90 || longitude is < -180 or > 180 ||
            _index.Value is not { } index)
        {
            return null;
        }

        return index.Nearest(latitude, longitude);
    }

    private sealed class PlaceIndex
    {
        private readonly float[] _latitudes;
        private readonly float[] _longitudes;
        private readonly PlaceName[] _places;
        private readonly Dictionary<int, List<int>> _cells = new();

        private PlaceIndex(List<(float Lat, float Lon, PlaceName Place)> rows)
        {
            _latitudes = new float[rows.Count];
            _longitudes = new float[rows.Count];
            _places = new PlaceName[rows.Count];
            for (var i = 0; i < rows.Count; i++)
            {
                (_latitudes[i], _longitudes[i], _places[i]) = rows[i];
                var key = CellKey((int)Math.Floor(rows[i].Lat), (int)Math.Floor(rows[i].Lon));
                if (!_cells.TryGetValue(key, out var list))
                    _cells[key] = list = new List<int>();
                list.Add(i);
            }
        }

        public int Count => _places.Length;

        public static PlaceIndex? Load(string path)
        {
            if (!File.Exists(path))
                return null;

            var rows = new List<(float, float, PlaceName)>();
            var strings = new Dictionary<string, string>(StringComparer.Ordinal);
            string Intern(string value) => strings.TryGetValue(value, out var known) ? known : strings[value] = value;

            using var file = File.OpenRead(path);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                var parts = line.Split('\t');
                if (parts.Length != 5 ||
                    !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ||
                    !float.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon))
                {
                    continue;
                }

                rows.Add((lat, lon, new PlaceName(parts[0], Intern(parts[1]), Intern(parts[2]))));
            }

            return new PlaceIndex(rows);
        }

        public PlaceName? Nearest(double latitude, double longitude)
        {
            // Longitude degrees shrink toward the poles, so widen the column span there.
            var lonSpan = Math.Min(180, SearchDegrees / Math.Max(Math.Cos(latitude * Math.PI / 180), 0.05));
            var best = -1;
            var bestKm = MaxDistanceKm;
            for (var cellLat = (int)Math.Floor(latitude - SearchDegrees); cellLat <= (int)Math.Floor(latitude + SearchDegrees); cellLat++)
            {
                if (cellLat is < -90 or > 89)
                    continue;

                for (var step = (int)Math.Floor(longitude - lonSpan); step <= (int)Math.Floor(longitude + lonSpan); step++)
                {
                    var cellLon = ((step + 180) % 360 + 360) % 360 - 180;
                    if (!_cells.TryGetValue(CellKey(cellLat, cellLon), out var members))
                        continue;

                    foreach (var i in members)
                    {
                        var km = DistanceKm(latitude, longitude, _latitudes[i], _longitudes[i]);
                        if (km <= bestKm)
                        {
                            bestKm = km;
                            best = i;
                        }
                    }
                }
            }

            return best < 0 ? null : _places[best];
        }

        private static int CellKey(int lat, int lon) => (lat + 90) * 360 + (lon + 180);

        private static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
        {
            static double Radians(double degrees) => degrees * Math.PI / 180;
            var dLat = Radians(lat2 - lat1);
            var dLon = Radians(lon2 - lon1);
            var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                    Math.Cos(Radians(lat1)) * Math.Cos(Radians(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            return 2 * EarthRadiusKm * Math.Asin(Math.Min(1, Math.Sqrt(a)));
        }
    }
}
