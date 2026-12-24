using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images.ViewModels;

public sealed class StackChannelToggle : ObservableObject
{
    private readonly Action _changed;
    private bool _isEnabled = true;

    public StackChannelToggle(int index, StackChannel channel, Action changed)
    {
        Index = index;
        Name = channel.Name;
        Color = channel.Color;
        var swatch = new SolidColorBrush(channel.Color);
        swatch.Freeze();
        Swatch = swatch;
        _changed = changed;
    }

    public int Index { get; }

    public string Name { get; }

    public Color Color { get; }

    public Brush Swatch { get; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (Set(ref _isEnabled, value))
                _changed();
        }
    }
}

public sealed class StackCompositeReadyEventArgs(string path, int? page, BitmapSource image) : EventArgs
{
    public string Path { get; } = path;

    /// <summary>The page the panel moved to, or null when the composite follows a page the viewer opened.</summary>
    public int? Page { get; } = page;

    public BitmapSource Image { get; } = image;
}

/// <summary>
/// Turns a scientific TIFF's flat page list into Z, time and channel controls. Moving a slider,
/// switching a channel or changing the range renders a false-colour composite off the UI thread;
/// the newest request wins and decoded pages are kept for the next one.
/// </summary>
public sealed class StackNavigationController : ObservableObject, IDisposable
{
    private const long MaxCachedValues = 48L * 1024 * 1024;
    private static readonly ILogger _log = Log.Get(nameof(StackNavigationController));

    private readonly Dispatcher _uiDispatcher;
    private readonly Func<bool> _isDisposed;
    private readonly Func<string, int, StackDimensions?> _readDimensions;
    private readonly Func<string, int, StackPlane> _readPlane;
    private readonly object _cacheSync = new();
    private readonly Dictionary<int, StackPlane> _planes = new();
    private readonly LinkedList<int> _planeOrder = new();
    private long _cachedValues;
    private string? _path;
    private string? _tiffPath;
    private StackDimensions? _dimensions;
    private int _generation;
    private bool _rangeMeasured;
    private bool _applying;
    private int _sliceIndex;
    private int _frameIndex;
    private double _rangeMin;
    private double _rangeMax = 255;
    private double _rangeLimit = 255;

    public StackNavigationController(
        Dispatcher uiDispatcher,
        Func<bool> isDisposed,
        Func<string, int, StackDimensions?>? readDimensions = null,
        Func<string, int, StackPlane>? readPlane = null)
    {
        _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        _isDisposed = isDisposed ?? throw new ArgumentNullException(nameof(isDisposed));
        _readDimensions = readDimensions ?? StackDimensionReader.TryRead;
        _readPlane = readPlane ?? StackCompositor.ReadPlane;
    }

    public event EventHandler<StackCompositeReadyEventArgs>? CompositeReady;

    public StackDimensions? Dimensions => _dimensions;

    public bool HasStack => _dimensions is not null;

    public int SliceCount => _dimensions?.Slices ?? 1;

    public int SliceMaximum => SliceCount - 1;

    public bool HasSlices => SliceCount > 1;

    public int FrameCount => _dimensions?.Frames ?? 1;

    public int FrameMaximum => FrameCount - 1;

    public bool HasFrames => FrameCount > 1;

    public ObservableCollection<StackChannelToggle> Channels { get; } = new();

    public bool HasChannels => Channels.Count > 1;

    public int SliceIndex
    {
        get => _sliceIndex;
        set
        {
            if (Set(ref _sliceIndex, Math.Clamp(value, 0, SliceMaximum)))
                Moved();
        }
    }

    public int FrameIndex
    {
        get => _frameIndex;
        set
        {
            if (Set(ref _frameIndex, Math.Clamp(value, 0, FrameMaximum)))
                Moved();
        }
    }

    public double RangeLimit
    {
        get => _rangeLimit;
        private set
        {
            if (Set(ref _rangeLimit, value))
                Raise(nameof(RangeStep));
        }
    }

    /// <summary>How far Page Up and Page Down move a range slider: a twentieth of the scale.</summary>
    public double RangeStep => Math.Max(1, Math.Round(RangeLimit / 20));

    /// <summary>Values at or below this show black.</summary>
    public double RangeMin
    {
        get => _rangeMin;
        set
        {
            if (Set(ref _rangeMin, Math.Clamp(Math.Round(value), 0, Math.Max(0, RangeMax - 1))))
                RangeChanged();
        }
    }

    /// <summary>Values at or above this show at full channel colour.</summary>
    public double RangeMax
    {
        get => _rangeMax;
        set
        {
            if (Set(ref _rangeMax, Math.Clamp(Math.Round(value), Math.Min(RangeLimit, RangeMin + 1), RangeLimit)))
                RangeChanged();
        }
    }

    public string PositionText => HasStack
        ? Strings.Format(nameof(Strings.MainStackPositionFormat), SliceIndex + 1, SliceCount, FrameIndex + 1, FrameCount)
        : "";

    public string RangeText => Strings.Format(
        nameof(Strings.MainStackRangeFormat),
        RangeMin.ToString("N0", CultureInfo.CurrentCulture),
        RangeMax.ToString("N0", CultureInfo.CurrentCulture),
        RangeLimit.ToString("N0", CultureInfo.CurrentCulture));

    /// <summary>Called after each page load. Reads the stack layout once per file, then follows the page.</summary>
    public void Refresh(string path, string tiffPath, int pageIndex, int pageCount)
    {
        if (_dimensions is not null &&
            string.Equals(path, _path, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(tiffPath, _tiffPath, StringComparison.OrdinalIgnoreCase) &&
            pageCount >= _dimensions.PlaneCount)
        {
            FollowPage(pageIndex);
            RequestRender(movedByPanel: false);
            return;
        }

        Clear();
        _path = path;
        _tiffPath = tiffPath;
        var generation = ++_generation;
        Task.Run(() => _readDimensions(tiffPath, pageCount)).ContinueWith(task => _uiDispatcher.BeginInvoke(() =>
        {
            if (generation != _generation || _isDisposed())
                return;
            if (task.IsFaulted)
                _log.LogDebug(task.Exception, "Could not read the stack layout of {Path}", tiffPath);
            if (task.IsCompletedSuccessfully && task.Result is { } dimensions)
                Load(dimensions, pageIndex);
        }), TaskScheduler.Default);
    }

    public void Clear()
    {
        _generation++;
        _path = null;
        _tiffPath = null;
        _dimensions = null;
        _rangeMeasured = false;
        Channels.Clear();
        lock (_cacheSync)
        {
            _planes.Clear();
            _planeOrder.Clear();
            _cachedValues = 0;
        }

        _applying = true;
        _sliceIndex = 0;
        _frameIndex = 0;
        _applying = false;
        RaiseLayout();
    }

    public void Dispose() => Clear();

    private void Load(StackDimensions dimensions, int pageIndex)
    {
        _dimensions = dimensions;
        for (var i = 0; i < dimensions.Channels; i++)
            Channels.Add(new StackChannelToggle(i, dimensions.ChannelInfo[i], ChannelToggled));
        FollowPage(pageIndex);
        RaiseLayout();
        RequestRender(movedByPanel: false);
    }

    private void FollowPage(int pageIndex)
    {
        var (_, slice, frame) = _dimensions!.PositionOf(pageIndex);
        _applying = true;
        SliceIndex = slice;
        FrameIndex = frame;
        _applying = false;
    }

    private void Moved()
    {
        Raise(nameof(PositionText));
        if (!_applying)
            RequestRender(movedByPanel: true);
    }

    private void RangeChanged()
    {
        Raise(nameof(RangeText));
        if (!_applying)
            RequestRender(movedByPanel: false);
    }

    private void ChannelToggled() => RequestRender(movedByPanel: false);

    private void RaiseLayout()
    {
        Raise(nameof(Dimensions));
        Raise(nameof(HasStack));
        Raise(nameof(SliceCount));
        Raise(nameof(SliceMaximum));
        Raise(nameof(HasSlices));
        Raise(nameof(FrameCount));
        Raise(nameof(FrameMaximum));
        Raise(nameof(HasFrames));
        Raise(nameof(HasChannels));
        Raise(nameof(SliceIndex));
        Raise(nameof(FrameIndex));
        Raise(nameof(PositionText));
    }

    private void RequestRender(bool movedByPanel)
    {
        if (_dimensions is not { } dimensions || _tiffPath is not { } tiffPath || _path is not { } path)
            return;

        var generation = ++_generation;
        var slice = SliceIndex;
        var frame = FrameIndex;
        var enabled = Channels.Where(channel => channel.IsEnabled).Select(channel => (channel.Index, channel.Color)).ToList();
        // With every channel off the picture is black, drawn from the first channel's page.
        var layers = enabled.Count > 0 ? enabled : [(0, Colors.Black)];
        var measure = !_rangeMeasured;
        var darkest = RangeMin;
        var brightest = RangeMax;
        int? page = movedByPanel ? dimensions.PageFor(layers[0].Index, slice, frame) : null;

        Task.Run(() =>
        {
            var planes = layers
                .Select(layer => (Plane: Plane(tiffPath, dimensions.PageFor(layer.Index, slice, frame)), layer.Color))
                .ToList();
            (double Min, double Max)? measured = measure ? StackCompositor.MeasureRange(planes.Select(p => p.Plane)) : null;
            var image = StackCompositor.Render(planes, measured?.Min ?? darkest, measured?.Max ?? brightest);
            return (Image: image, Measured: measured, Limit: planes[0].Plane.Limit);
        }).ContinueWith(task => _uiDispatcher.BeginInvoke(() =>
        {
            if (generation != _generation || _isDisposed())
                return;
            if (!task.IsCompletedSuccessfully)
            {
                _log.LogWarning(task.Exception, "Could not draw the stack composite for {Path}", tiffPath);
                return;
            }

            var (image, measured, limit) = task.Result;
            if (measured is { } range)
            {
                _rangeMeasured = true;
                _applying = true;
                RangeLimit = limit;
                _rangeMax = Math.Clamp(Math.Ceiling(range.Max), 1, limit);
                _rangeMin = Math.Clamp(Math.Floor(range.Min), 0, _rangeMax - 1);
                Raise(nameof(RangeMax));
                Raise(nameof(RangeMin));
                Raise(nameof(RangeText));
                _applying = false;
            }

            CompositeReady?.Invoke(this, new StackCompositeReadyEventArgs(path, page, image));
        }), TaskScheduler.Default);
    }

    private StackPlane Plane(string tiffPath, int page)
    {
        lock (_cacheSync)
        {
            if (_planes.TryGetValue(page, out var cached))
            {
                _planeOrder.Remove(page);
                _planeOrder.AddFirst(page);
                return cached;
            }
        }

        var plane = _readPlane(tiffPath, page);
        lock (_cacheSync)
        {
            if (!string.Equals(tiffPath, _tiffPath, StringComparison.OrdinalIgnoreCase) || _planes.ContainsKey(page))
                return plane;

            _planes[page] = plane;
            _planeOrder.AddFirst(page);
            _cachedValues += plane.Values.Length;
            while (_cachedValues > MaxCachedValues && _planeOrder.Count > 1)
            {
                var oldest = _planeOrder.Last!.Value;
                _planeOrder.RemoveLast();
                _cachedValues -= _planes[oldest].Values.Length;
                _planes.Remove(oldest);
            }
        }

        return plane;
    }
}
