using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Images.Controls;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images;

/// <summary>A dot in the places list: where it is and how many photos it holds.</summary>
public sealed record PhotoMapPlace(MapCluster Cluster, string Name, string CountText)
{
    public string AutomationName => Strings.Format(nameof(Strings.PhotoMapPlaceAutomationFormat), Name, CountText);

    public override string ToString() => AutomationName;
}

/// <summary>
/// V40-31: the library's geotagged photos on a map, in groups that split as the map zooms in.
/// The pins come from the catalog and the land and borders from the optional Natural Earth shapes
/// staged beside the app, so the window makes no network request. Picking a group shows its
/// photos in the gallery.
/// </summary>
public partial class PhotoMapWindow : Window
{
    /// <summary>The list names at most this many places, biggest first, so a refresh stays quick.</summary>
    internal const int MaxListedPlaces = 100;

    private static readonly ILogger Log = Images.Services.Log.Get(nameof(PhotoMapWindow));

    private readonly Func<CancellationToken, IReadOnlyList<MapPin>> _loadPins;
    private readonly Func<CancellationToken, NaturalEarthShapes> _loadShapes;
    private readonly Func<double, double, string?> _namePlace;
    private readonly Func<string, IReadOnlyList<string>, Task> _showPhotos;
    private readonly Dictionary<(int Zoom, int Index), string> _names = [];
    private readonly DispatcherTimer _placesDelay;
    private readonly DispatcherTimer _reloadDelay;

    // Cancelled, never disposed: a load still running when the window closes holds its token.
    private readonly CancellationTokenSource _closing = new();
    private Task? _load;
    private Task _reload = Task.CompletedTask;
    private bool _syncingSelection;

    /// <param name="showPhotos">Shows the named place's photos in the gallery.</param>
    public PhotoMapWindow(Func<string, IReadOnlyList<string>, Task> showPhotos)
        : this(LoadCatalogPins, token => NaturalEarthShapes.Load(NaturalEarthShapes.DefaultFolder, token), NamePlace, showPhotos)
    {
    }

    internal PhotoMapWindow(
        Func<CancellationToken, IReadOnlyList<MapPin>> loadPins,
        Func<CancellationToken, NaturalEarthShapes> loadShapes,
        Func<double, double, string?> namePlace,
        Func<string, IReadOnlyList<string>, Task> showPhotos)
    {
        _loadPins = loadPins;
        _loadShapes = loadShapes;
        _namePlace = namePlace;
        _showPhotos = showPhotos;
        InitializeComponent();

        // Panning moves the view on every mouse move; the list catches up once the map rests.
        _placesDelay = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) =>
        {
            _placesDelay!.Stop();
            RefreshPlaces();
        }, Dispatcher);
        _placesDelay.Stop();

        // V140-242: a location written, stripped or put back while the map is open redraws the
        // pins. A batch writes many in a row, so they are read once it pauses.
        _reloadDelay = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) =>
        {
            _reloadDelay!.Stop();
            _ = ReloadPinsAsync();
        }, Dispatcher);
        _reloadDelay.Stop();
        CatalogService.LocationsChanged += CatalogLocationsChanged;

        SourceInitialized += (_, _) => WindowChrome.ApplyDarkCaption(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        Loaded += async (_, _) => await LoadAsync();
        Closed += (_, _) =>
        {
            CatalogService.LocationsChanged -= CatalogLocationsChanged;
            _placesDelay.Stop();
            _reloadDelay.Stop();
            _closing.Cancel();
        };
    }

    internal IReadOnlyList<PhotoMapPlace> Places => PlacesList.ItemsSource as IReadOnlyList<PhotoMapPlace> ?? [];

    /// <summary>Reads the pins and the shapes off the window's thread, once.</summary>
    internal Task LoadAsync() => _load ??= LoadCoreAsync();

    private async Task LoadCoreAsync()
    {
        SetStatus(Strings.PhotoMapReading, "AccentBrush");
        var token = _closing.Token;
        MapClusterIndex clusters;
        NaturalEarthShapes shapes;
        try
        {
            (clusters, shapes) = await Task.Run(() =>
            {
                var index = new MapClusterIndex(_loadPins(token), token);
                var loaded = _loadShapes(token);
                // Reads the town table here rather than on the window's thread at the first refresh.
                _namePlace(0, 0);
                return (index, loaded);
            }, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Could not load the photo map");
            SetStatus(Strings.Format(nameof(Strings.PhotoMapFailedFormat), ex.Message), "RedBrush");
            return;
        }

        if (token.IsCancellationRequested)
            return;

        Map.Shapes = shapes;
        Map.Clusters = clusters;
        ShowReady(clusters);
    }

    /// <summary>
    /// Reads the pins again and swaps them in where the map is looking, after the first load.
    /// Reloads queue behind each other, so the last one read is the one shown.
    /// </summary>
    internal Task ReloadPinsAsync() => _reload = ReloadAfterAsync(_reload);

    private async Task ReloadAfterAsync(Task previous)
    {
        await previous;
        if (_load is null)
            return;

        await _load;
        var token = _closing.Token;
        MapClusterIndex clusters;
        try
        {
            clusters = await Task.Run(() => new MapClusterIndex(_loadPins(token), token), token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Could not reload the photo map's pins");
            SetStatus(Strings.Format(nameof(Strings.PhotoMapFailedFormat), ex.Message), "RedBrush");
            return;
        }

        if (token.IsCancellationRequested || Map.Clusters is null)
            return;

        _names.Clear();
        Map.ReplaceClusters(clusters);
        ShowReady(clusters);
    }

    private void ShowReady(MapClusterIndex clusters)
    {
        EmptyState.Visibility = clusters.PinCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        var ready = Strings.Format(nameof(Strings.PhotoMapReadyFormat), clusters.PinCount);
        if (Map.Shapes?.IsAvailable == true)
            SetStatus(ready, "GreenBrush");
        else
            SetStatus(ready + " " + Strings.PhotoMapNoShapes, "YellowBrush");
        RefreshPlaces();
    }

    private void CatalogLocationsChanged(object? sender, string catalogPath)
        => Dispatcher.BeginInvoke(() =>
        {
            if (_closing.IsCancellationRequested)
                return;

            _reloadDelay.Stop();
            _reloadDelay.Start();
        });

    /// <summary>Lists the dots in view, biggest first, keeping the selected one selected.</summary>
    internal void RefreshPlaces()
    {
        var visible = Map.VisibleClusters();
        var places = visible.Take(MaxListedPlaces).Select(ToPlace).ToList();
        PlacesSummaryText.Text = visible.Count > MaxListedPlaces
            ? Strings.Format(nameof(Strings.PhotoMapPlacesLargestFormat), MaxListedPlaces, visible.Count)
            : Strings.Format(nameof(Strings.PhotoMapPlacesInViewFormat), visible.Count);

        _syncingSelection = true;
        try
        {
            PlacesList.ItemsSource = places;
            PlacesList.SelectedItem = places.FirstOrDefault(place => place.Cluster == Map.SelectedCluster);
        }
        finally
        {
            _syncingSelection = false;
        }

        ShowPhotosButton.IsEnabled = Map.SelectedCluster is not null;
    }

    /// <summary>Shows a dot's photos in the gallery.</summary>
    internal async Task ShowPlaceAsync(MapCluster cluster)
    {
        if (Map.Clusters is not { } clusters)
            return;

        var place = ToPlace(cluster);
        var paths = clusters.PathsOf(cluster);
        SelectInList(cluster);
        SetStatus(Strings.Format(nameof(Strings.PhotoMapShownFormat), paths.Count, place.Name), "GreenBrush");
        await _showPhotos(place.Name, paths);
    }

    private PhotoMapPlace ToPlace(MapCluster cluster)
    {
        if (!_names.TryGetValue((cluster.Zoom, cluster.Index), out var name))
        {
            var (latitude, longitude) = cluster.Location;
            name = _namePlace(latitude, longitude) ?? PhotoLocation.TryCreate(latitude, longitude)?.Display ?? "";
            _names[(cluster.Zoom, cluster.Index)] = name;
        }

        var count = cluster.Count == 1
            ? Strings.PhotoMapOnePhoto
            : Strings.Format(nameof(Strings.PhotoMapPhotoCountFormat), cluster.Count);
        return new PhotoMapPlace(cluster, name, count);
    }

    private void SelectInList(MapCluster cluster)
    {
        _syncingSelection = true;
        try
        {
            PlacesList.SelectedItem = Places.FirstOrDefault(place => place.Cluster == cluster);
        }
        finally
        {
            _syncingSelection = false;
        }

        ShowPhotosButton.IsEnabled = true;
    }

    private async void Map_ClusterInvoked(object? sender, MapClusterEventArgs e) => await ShowPlaceAsync(e.Cluster);

    private void Map_ViewChanged(object? sender, EventArgs e)
    {
        ShowPhotosButton.IsEnabled = Map.SelectedCluster is not null;
        _placesDelay.Stop();
        _placesDelay.Start();
    }

    // Picking a place from the list marks it on the map; Show photos opens it.
    private void PlacesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection)
            return;

        Map.SelectedCluster = (PlacesList.SelectedItem as PhotoMapPlace)?.Cluster;
        ShowPhotosButton.IsEnabled = Map.SelectedCluster is not null;
    }

    private async void ShowPhotosButton_Click(object sender, RoutedEventArgs e)
    {
        if (Map.SelectedCluster is { } cluster)
            await ShowPlaceAsync(cluster);
    }

    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => Map.ZoomBy(1);

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => Map.ZoomBy(-1);

    private void ShowAllButton_Click(object sender, RoutedEventArgs e) => Map.FitToPins();

    private void SetStatus(string text, string brushKey)
    {
        StatusText.Text = text;
        StatusDot.ShowStatus(brushKey);
    }

    // Never creates a catalog: a PC that never built one has no pins yet.
    private static IReadOnlyList<MapPin> LoadCatalogPins(CancellationToken cancellationToken)
    {
        var path = CatalogService.DefaultCatalogPath;
        return path is not null && File.Exists(path) ? new CatalogService(path).GetLocatedPhotos(cancellationToken) : [];
    }

    private static string? NamePlace(double latitude, double longitude)
        => ReverseGeocodeService.Shared.Lookup(latitude, longitude)?.Display;
}
