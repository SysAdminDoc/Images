using System.Windows;

namespace Images.Services;

/// <summary>A catalogued photo and where it was taken.</summary>
public readonly record struct MapPin(string Path, double Latitude, double Longitude);

/// <summary>One dot on the map at one zoom level: a single photo, or a counted group of them.</summary>
/// <param name="World">Where the dot sits, in <see cref="MapProjection"/> world units.</param>
public readonly record struct MapCluster(int Zoom, int Index, Point World, int Count)
{
    public (double Latitude, double Longitude) Location => MapProjection.ToGeo(World);
}

/// <summary>
/// Groups photos by zoom level. Each level is built from the one closer in, so a group always
/// splits into the groups it was made of when the map zooms in. Built once, off the UI thread;
/// panning and zooming then only read it.
/// </summary>
public sealed class MapClusterIndex
{
    public const int MinZoom = 1;
    public const int MaxZoom = 18;

    /// <summary>Dots closer than this on screen, in DIPs, merge into one group.</summary>
    public const double MergeDistance = 40;

    private readonly MapPin[] _pins;
    private readonly Level[] _levels;

    public MapClusterIndex(IEnumerable<MapPin> pins, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pins);

        // A coordinate that isn't a number or is off the globe gives no pin, as it gives no row.
        _pins = [.. pins.Where(pin => PhotoLocation.TryCreate(pin.Latitude, pin.Longitude) is not null)];
        var leaves = new Level(_pins.Length);
        for (var i = 0; i < _pins.Length; i++)
        {
            var world = MapProjection.ToWorld(_pins[i].Latitude, _pins[i].Longitude);
            leaves.X[i] = world.X;
            leaves.Y[i] = world.Y;
            leaves.Count[i] = 1;
        }

        Bounds = _pins.Length == 0
            ? Rect.Empty
            : new Rect(new Point(leaves.X.Min(), leaves.Y.Min()), new Point(leaves.X.Max(), leaves.Y.Max()));

        _levels = new Level[MaxZoom - MinZoom + 1];
        var below = leaves;
        for (var zoom = MaxZoom; zoom >= MinZoom; zoom--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            below = _levels[zoom - MinZoom] = Merge(below, MergeDistance / MapProjection.Scale(zoom));
        }
    }

    public int PinCount => _pins.Length;

    /// <summary>The box around every pin, in world units, or <see cref="Rect.Empty"/>.</summary>
    public Rect Bounds { get; }

    public int CountAt(int zoom) => LevelAt(zoom).Length;

    public MapCluster Get(int zoom, int index)
    {
        var level = LevelAt(zoom);
        return new MapCluster(ClampZoom(zoom), index, new Point(level.X[index], level.Y[index]), level.Count[index]);
    }

    /// <summary>The groups whose dot falls inside <paramref name="world"/>, in drawing order.</summary>
    public IEnumerable<MapCluster> Within(int zoom, Rect world)
    {
        var level = LevelAt(zoom);
        zoom = ClampZoom(zoom);
        for (var i = 0; i < level.Length; i++)
        {
            if (world.Contains(level.X[i], level.Y[i]))
                yield return new MapCluster(zoom, i, new Point(level.X[i], level.Y[i]), level.Count[i]);
        }
    }

    /// <summary>The photos in a group, in the order the pins were given.</summary>
    public IReadOnlyList<string> PathsOf(MapCluster cluster)
    {
        var pins = new List<int>(cluster.Count);
        var pending = new Stack<(int Zoom, int Index)>();
        pending.Push((ClampZoom(cluster.Zoom), cluster.Index));
        while (pending.Count > 0)
        {
            var (zoom, index) = pending.Pop();
            var level = LevelAt(zoom);
            for (var k = level.ChildStart[index]; k < level.ChildStart[index + 1]; k++)
            {
                if (zoom == MaxZoom)
                    pins.Add(level.Children[k]);
                else
                    pending.Push((zoom + 1, level.Children[k]));
            }
        }

        pins.Sort();
        return [.. pins.Select(pin => _pins[pin].Path)];
    }

    public static int ClampZoom(int zoom) => Math.Clamp(zoom, MinZoom, MaxZoom);

    private Level LevelAt(int zoom) => _levels[ClampZoom(zoom) - MinZoom];

    // Each dot not yet taken starts a group and takes every other free dot within the distance;
    // the group sits at the weighted middle of what it took. A grid of cells the size of that
    // distance means only the 3 x 3 cells around a dot need looking at.
    private static Level Merge(Level below, double distance)
    {
        var n = below.Length;
        var keys = new long[n];
        var order = new int[n];
        for (var i = 0; i < n; i++)
        {
            keys[i] = CellKey(Cell(below.X[i], distance), Cell(below.Y[i], distance));
            order[i] = i;
        }

        Array.Sort(keys, order);
        var cellStarts = new Dictionary<long, int>();
        for (var k = 0; k < n; k++)
            cellStarts.TryAdd(keys[k], k);

        var taken = new bool[n];
        var x = new List<double>();
        var y = new List<double>();
        var count = new List<int>();
        var childStart = new List<int> { 0 };
        var children = new List<int>(n);
        var limit = distance * distance;
        for (var i = 0; i < n; i++)
        {
            if (taken[i])
                continue;

            taken[i] = true;
            children.Add(i);
            var weight = below.Count[i];
            var sumX = below.X[i] * weight;
            var sumY = below.Y[i] * weight;
            var cellX = Cell(below.X[i], distance);
            var cellY = Cell(below.Y[i], distance);
            for (var dx = -1; dx <= 1; dx++)
            {
                for (var dy = -1; dy <= 1; dy++)
                {
                    var key = CellKey(cellX + dx, cellY + dy);
                    if (!cellStarts.TryGetValue(key, out var k))
                        continue;

                    for (; k < n && keys[k] == key; k++)
                    {
                        var j = order[k];
                        if (taken[j])
                            continue;

                        var offsetX = below.X[j] - below.X[i];
                        var offsetY = below.Y[j] - below.Y[i];
                        if (offsetX * offsetX + offsetY * offsetY > limit)
                            continue;

                        taken[j] = true;
                        children.Add(j);
                        weight += below.Count[j];
                        sumX += below.X[j] * below.Count[j];
                        sumY += below.Y[j] * below.Count[j];
                    }
                }
            }

            x.Add(sumX / weight);
            y.Add(sumY / weight);
            count.Add(weight);
            childStart.Add(children.Count);
        }

        return new Level([.. x], [.. y], [.. count], [.. childStart], [.. children]);
    }

    private static int Cell(double value, double size) => (int)Math.Floor(value / size);

    private static long CellKey(int x, int y) => ((long)x << 32) | (uint)y;

    private sealed class Level
    {
        public Level(int length)
            : this(new double[length], new double[length], new int[length], new int[length + 1], [])
        {
        }

        public Level(double[] x, double[] y, int[] count, int[] childStart, int[] children)
        {
            X = x;
            Y = y;
            Count = count;
            ChildStart = childStart;
            Children = children;
        }

        public double[] X { get; }
        public double[] Y { get; }
        public int[] Count { get; }

        // Group i is made of Children[ChildStart[i] .. ChildStart[i + 1]) of the level closer in;
        // at the closest level, of pins.
        public int[] ChildStart { get; }
        public int[] Children { get; }

        public int Length => X.Length;
    }
}
