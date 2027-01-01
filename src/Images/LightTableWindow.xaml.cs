using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Images.Controls;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images;

/// <summary>
/// Shows 2 to 8 photos side by side with zoom and pan linked, for picking the best of a burst.
/// </summary>
public partial class LightTableWindow : Window
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(LightTableWindow));

    private readonly Dictionary<string, Tile> _tiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly LightTableSet _set;
    private readonly Func<string, ImageSource?> _load;
    private readonly PhotoFlagService _flags;
    // V140-358: the tiles follow "Don't enlarge small pictures" like the main canvas.
    private readonly bool _dontEnlargeSmallPictures;
    private bool _syncing;

    public LightTableWindow(IReadOnlyList<string> folderFiles, int currentIndex, bool dontEnlargeSmallPictures = false)
        : this(folderFiles, currentIndex, LoadFrozen, dontEnlargeSmallPictures: dontEnlargeSmallPictures)
    {
    }

    internal LightTableWindow(
        IReadOnlyList<string> folderFiles,
        int currentIndex,
        Func<string, ImageSource?> load,
        PhotoFlagService? flags = null,
        bool dontEnlargeSmallPictures = false)
    {
        InitializeComponent();
        _load = load;
        _flags = flags ?? new PhotoFlagService();
        _dontEnlargeSmallPictures = dontEnlargeSmallPictures;
        _set = new LightTableSet(folderFiles, currentIndex);
        foreach (var path in _set.Paths)
            AddTile(path);
        RefreshLayout();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };
    }

    internal IReadOnlyList<string> Paths => _set.Paths;

    internal IReadOnlyList<ZoomPanImage> Canvases => _set.Paths.Select(path => _tiles[path].Canvas).ToArray();

    internal ContextMenu TileMenu(string path) => _tiles[path].Root.ContextMenu;

    internal string TileFlagsText(string path) => _tiles[path].Flags.Text;

    private sealed record Tile(Border Root, ZoomPanImage Canvas, TextBlock Status, Button Remove, TextBlock Flags);

    private void AddTile(string path)
    {
        var fileName = Path.GetFileName(path);
        var canvas = new ZoomPanImage { DontEnlargeSmallPictures = _dontEnlargeSmallPictures };
        AutomationProperties.SetName(canvas, fileName);
        canvas.ViewChanged += Canvas_ViewChanged;

        var status = new TextBlock
        {
            Text = Strings.LightTableLoading,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)FindResource("Text.Caption"),
        };

        var viewport = new Grid { ClipToBounds = true };
        viewport.SetResourceReference(Panel.BackgroundProperty, "ViewportBrush");
        viewport.Children.Add(canvas);
        viewport.Children.Add(status);

        var name = new TextBlock
        {
            Text = fileName,
            ToolTip = path,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var remove = new Button
        {
            Content = new TextBlock { Text = Strings.LightTableRemove },
            Style = (Style)FindResource("ChromeButton"),
            Margin = new Thickness(8, 0, 0, 0),
            Tag = path,
        };
        AutomationProperties.SetName(remove, Strings.Format(nameof(Strings.LightTableRemoveFormat), fileName));
        remove.Click += RemoveButton_Click;

        var flags = new TextBlock
        {
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)FindResource("Text.Caption"),
        };

        var bar = new DockPanel { Margin = new Thickness(8, 6, 8, 2) };
        DockPanel.SetDock(remove, Dock.Right);
        DockPanel.SetDock(flags, Dock.Right);
        bar.Children.Add(remove);
        bar.Children.Add(flags);
        bar.Children.Add(name);
        // The canvas pans on a drag, so the name is where a tile is dragged out (V140-185).
        FileDragOut.AttachSingle(name, path);

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(bar, 1);
        layout.Children.Add(viewport);
        layout.Children.Add(bar);

        var root = new Border
        {
            Style = (Style)FindResource("Card"),
            Margin = new Thickness(4),
            Child = layout,
            ContextMenu = BuildTileMenu(path),
        };

        var tile = new Tile(root, canvas, status, remove, flags);
        _tiles[path] = tile;
        RenderFlags(tile, _flags.Read(path));
        TileGrid.Children.Add(root);
        _ = LoadAsync(path);
    }

    private ContextMenu BuildTileMenu(string path)
    {
        var rating = new MenuItem { Header = Strings.LightTableRating };
        rating.Items.Add(MenuItemFor(Strings.CommandPalette_ClearRating, () => ApplyFlags(path, flags => flags.SetRating(path, 0))));
        for (var stars = 1; stars <= 5; stars++)
        {
            var value = stars;
            rating.Items.Add(MenuItemFor(Strings.Format(nameof(Strings.CommandPalette_RateFormat), value), () => ApplyFlags(path, flags => flags.SetRating(path, value))));
        }

        var label = new MenuItem { Header = Strings.LightTableColorLabel };
        label.Items.Add(MenuItemFor(Strings.CommandPalette_ClearLabel, () => ApplyFlags(path, flags => flags.SetLabel(path, null))));
        foreach (var name in PhotoFlagSidecar.Labels)
            label.Items.Add(MenuItemFor(PhotoFlagText.LabelName(name), () => ApplyFlags(path, flags => flags.SetLabel(path, name))));

        var menu = new ContextMenu();
        menu.Items.Add(rating);
        menu.Items.Add(label);
        menu.Items.Add(MenuItemFor(Strings.CommandPalette_TogglePick, () => ApplyFlags(path, flags => flags.TogglePick(path))));
        menu.Items.Add(MenuItemFor(Strings.CommandPalette_ToggleReject, () => ApplyFlags(path, flags => flags.ToggleReject(path))));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItemFor(Strings.LightTableRotateLeft, () => RotateTile(path, -90)));
        menu.Items.Add(MenuItemFor(Strings.LightTableRotateRight, () => RotateTile(path, 90)));
        return menu;
    }

    private static MenuItem MenuItemFor(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private void ApplyFlags(string path, Func<PhotoFlagService, PhotoFlags> change)
    {
        if (!_tiles.TryGetValue(path, out var tile))
            return;

        try
        {
            RenderFlags(tile, change(_flags));
        }
        catch (Exception ex) when (PhotoFlagService.IsSidecarFailure(ex))
        {
            Log.LogWarning(ex, "Light Table could not save culling marks for a {Extension} file", Path.GetExtension(path));
            StatusText.Text = Strings.Format(nameof(Strings.MainToastFlagWriteFailedFormat), ex.Message);
        }
    }

    private static void RenderFlags(Tile tile, PhotoFlags flags)
    {
        var text = PhotoFlagText.Summary(flags);
        tile.Flags.Text = text;
        tile.Flags.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RotateTile(string path, double degrees)
    {
        if (!_tiles.TryGetValue(path, out var tile))
            return;

        tile.Canvas.Rotation += degrees;
        // The rotate animation reports its change a frame later; line the others up now.
        Canvas_ViewChanged(tile.Canvas, EventArgs.Empty);
    }

    private async Task LoadAsync(string path)
    {
        ImageSource? image = null;
        try
        {
            image = await Task.Run(() => _load(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or
                                       InvalidOperationException or NotSupportedException or ArgumentException or
                                       System.Runtime.InteropServices.ExternalException or ImageMagick.MagickException)
        {
            Log.LogWarning(ex, "Light Table could not open a {Extension} file", Path.GetExtension(path));
        }

        if (!_tiles.TryGetValue(path, out var tile))
            return;

        if (image is null)
        {
            tile.Status.Text = Strings.LightTableCouldNotOpen;
            return;
        }

        tile.Canvas.Source = image;
        tile.Status.Visibility = Visibility.Collapsed;
    }

    private static ImageSource? LoadFrozen(string path)
    {
        var image = ImageLoader.Load(path).Image;
        if (image.CanFreeze && !image.IsFrozen)
            image.Freeze();
        return image;
    }

    private void Canvas_ViewChanged(object? sender, EventArgs e)
    {
        if (_syncing || LinkCheckBox.IsChecked != true || sender is not ZoomPanImage source)
            return;

        _syncing = true;
        try
        {
            var state = source.GetViewState();
            foreach (var tile in _tiles.Values)
            {
                if (!ReferenceEquals(tile.Canvas, source))
                    tile.Canvas.SetViewState(state, includeRotation: true);
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private void LinkCheckBox_Checked(object sender, RoutedEventArgs e)
    {
        // Relinking lines every tile up with the first one. The box is checked while the window
        // is still being built, before any tile exists.
        if (_tiles.Count > 0)
            Canvas_ViewChanged(Canvases[0], EventArgs.Empty);
    }

    private void FitAllButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var tile in _tiles.Values)
            tile.Canvas.ResetView();
    }

    private void AddNextButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_set.AddNext())
            return;

        var path = _set.Paths[^1];
        AddTile(path);
        if (LinkCheckBox.IsChecked == true && _set.Paths.Count > 1)
            _tiles[path].Canvas.SetViewState(_tiles[_set.Paths[0]].Canvas.GetViewState(), includeRotation: true);
        RefreshLayout();
    }

    private void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path } ||
            !_set.Remove(path) ||
            !_tiles.Remove(path, out var tile))
        {
            return;
        }

        tile.Canvas.ViewChanged -= Canvas_ViewChanged;
        tile.Canvas.Source = null;
        TileGrid.Children.Remove(tile.Root);
        RefreshLayout();
    }

    private void RefreshLayout()
    {
        var count = _set.Paths.Count;
        var columns = LightTableSet.ColumnsFor(count);
        TileGrid.Columns = columns;
        TileGrid.Rows = (count + columns - 1) / columns;
        AddNextButton.IsEnabled = _set.CanAdd;
        foreach (var tile in _tiles.Values)
            tile.Remove.IsEnabled = _set.CanRemove;
        StatusText.Text = Strings.Format(nameof(Strings.LightTableStatusFormat), count);
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }
}
