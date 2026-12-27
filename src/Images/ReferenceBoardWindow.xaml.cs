using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Images.Localization;
using Images.Services;
using Images.ViewModels;
using Microsoft.Win32;

namespace Images;

public partial class ReferenceBoardWindow : Window
{
    private const double MaxImageWidth = 420;
    private const double MaxImageHeight = 320;
    private const double MinGroupWidth = 280;
    private const double MinGroupHeight = 190;

    private FrameworkElement? _dragElement;
    private UIElement? _dragHandle;
    private Point _dragStart;
    private Point _dragOrigin;
    private Border? _selectedBorder;
    // Set by Move: the next click on an empty spot places the picked item there, no drag needed.
    private bool _placingSelected;
    // Set by Resize: the next click on the board puts this group's bottom-right corner there.
    private Border? _resizeTarget;
    private readonly HashSet<Border> _groupFrames = [];
    private int _createdItemCount;
    private int _itemCount;
    private readonly TimedUndo _statusUndo = new();

    public ReferenceBoardWindow()
    {
        InitializeComponent();
        StatusUndoButton.DataContext = _statusUndo;
        Closed += (_, _) => _statusUndo.Expire();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };
    }

    public void AddFiles(IEnumerable<string> paths)
    {
        var added = 0;
        var skipped = 0;

        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path) || !SupportedImageFormats.IsSupported(path))
            {
                skipped++;
                continue;
            }

            try
            {
                AddImageCard(path);
                added++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            {
                skipped++;
            }
        }

        if (added > 0 && skipped > 0)
            SetStatus(Strings.Format(
                nameof(Strings.ReferenceBoardAddedAndSkippedFormat),
                Strings.FormatPlural("ReferenceBoardAddedCountFormat", added),
                Strings.FormatPlural("ReferenceBoardSkippedCountFormat", skipped)));
        else if (added > 0)
            SetStatus(Strings.FormatPlural("ReferenceBoardAddedReferencesFormat", added));
        else if (skipped > 0)
            SetStatus(SupportedImageFormats.DropUnsupportedMessage);

        UpdateEmptyState();
    }

    private void AddImagesButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Strings.ReferenceBoardAddImagesDialogTitle,
            Filter = SupportedImageFormats.OpenDialogFilter,
            Multiselect = true,
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true)
            AddFiles(dialog.FileNames);
    }

    private void AddNoteButton_Click(object sender, RoutedEventArgs e)
    {
        AddNoteCard();
        SetStatus(Strings.ReferenceBoardAddedNote);
        UpdateEmptyState();
    }

    private void AddGroupButton_Click(object sender, RoutedEventArgs e)
    {
        AddGroupFrame();
        SetStatus(Strings.ReferenceBoardAddedGroup);
        UpdateEmptyState();
    }

    internal TimedUndo StatusUndo => _statusUndo;

    private void ClearButton_Click(object sender, RoutedEventArgs e) => ClearBoard();

    /// <summary>Empties the board at once and offers Undo, which puts every item back.</summary>
    internal void ClearBoard()
    {
        if (_itemCount == 0)
        {
            SetStatus(Strings.ReferenceBoardAlreadyEmpty);
            return;
        }

        var removed = BoardCanvas.Children.Cast<UIElement>().ToArray();
        var itemCount = _itemCount;
        var createdItemCount = _createdItemCount;
        BoardCanvas.Children.Clear();
        _itemCount = 0;
        _createdItemCount = 0;
        SelectBorder(null);
        SetStatus(Strings.ReferenceBoardCleared);
        UpdateEmptyState();
        _statusUndo.Offer(() =>
        {
            foreach (var element in removed)
                BoardCanvas.Children.Add(element);
            _itemCount += itemCount;
            _createdItemCount += createdItemCount;
            SetStatus(Strings.ReferenceBoardRestored);
            UpdateEmptyState();
        });
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_itemCount == 0)
        {
            SetStatus(Strings.ReferenceBoardAddBeforeExporting);
            return;
        }

        BoardCanvas.UpdateLayout();
        var bounds = ReferenceBoardLayoutService.CalculateContentBounds(GetBoardItemBounds());
        if (bounds.IsEmpty)
        {
            SetStatus(Strings.ReferenceBoardNoVisibleContent);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = Strings.ReferenceBoardExportDialogTitle,
            Filter = Strings.ReferenceBoardExportDialogFilter,
            FileName = $"reference-board-{DateTime.Now:yyyyMMdd-HHmmss}.png",
            AddExtension = true,
            DefaultExt = ".png",
            OverwritePrompt = true
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            ExportBoard(dialog.FileName, bounds);
            SetStatus(Strings.Format(nameof(Strings.ReferenceBoardExportedFormat), Path.GetFileName(dialog.FileName)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetStatus(Strings.Format(nameof(Strings.ReferenceBoardExportFailedFormat), ex.Message));
        }
    }

    private void ResetViewButton_Click(object sender, RoutedEventArgs e)
    {
        ZoomSlider.Value = 1;
        BoardScroller.ScrollToHorizontalOffset(0);
        BoardScroller.ScrollToVerticalOffset(0);
        SetStatus(Strings.ReferenceBoardViewReset);
    }

    private void PinCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        Topmost = PinCheckBox.IsChecked == true;
        SetStatus(Topmost ? Strings.ReferenceBoardPinned : Strings.ReferenceBoardUnpinned);
    }

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BoardScale is null || ZoomText is null)
            return;

        BoardScale.ScaleX = e.NewValue;
        BoardScale.ScaleY = e.NewValue;
        ZoomText.Text = e.NewValue.ToString("P0", CultureInfo.InvariantCulture);
    }

    private void BoardScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
            return;

        var delta = 0.08 * e.Delta / Mouse.MouseWheelDeltaForOneLine;
        ZoomSlider.Value = Math.Clamp(ZoomSlider.Value + delta, ZoomSlider.Minimum, ZoomSlider.Maximum);
        e.Handled = true;
    }

    private void Board_DragEnter(object sender, DragEventArgs e) => ApplyDragEffects(e);

    private void Board_DragOver(object sender, DragEventArgs e) => ApplyDragEffects(e);

    private void Board_Drop(object sender, DragEventArgs e)
    {
        if (!TryGetDroppedFiles(e, out var files))
        {
            SetStatus(SupportedImageFormats.DropUnsupportedMessage);
            e.Handled = true;
            return;
        }

        AddFiles(files);
        e.Handled = true;
    }

    private void BoardCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Clicks on an item bubble up here too; only an empty spot moves or clears the pick.
        // A resize takes the click wherever it lands, inside the group too, so it can shrink.
        if (_resizeTarget is not null)
        {
            ResizeSelectedTo(e.GetPosition(BoardCanvas));
            e.Handled = true;
            return;
        }

        if (!ReferenceEquals(e.OriginalSource, BoardCanvas))
            return;

        if (_placingSelected && _selectedBorder is not null)
        {
            PlaceSelectedAt(e.GetPosition(BoardCanvas));
            e.Handled = true;
            return;
        }

        SelectBorder(null);
        Keyboard.ClearFocus();
    }

    private void MoveButton_Click(object sender, RoutedEventArgs e)
    {
        _resizeTarget = null;
        if (_selectedBorder is null)
        {
            SetStatus(Strings.ReferenceBoardMoveHelp);
            return;
        }

        _placingSelected = true;
        SetStatus(Strings.ReferenceBoardMoveStatus);
    }

    /// <summary>Centers the picked item on the point, kept on the board.</summary>
    internal void PlaceSelectedAt(Point point)
    {
        _placingSelected = false;
        if (_selectedBorder is not { } element)
            return;

        var width = element.ActualWidth > 0 ? element.ActualWidth : element.Width;
        var height = element.ActualHeight > 0 ? element.ActualHeight : element.Height;
        var clamped = ReferenceBoardLayoutService.ClampPosition(point.X - (width / 2), point.Y - (height / 2), width, height);
        Canvas.SetLeft(element, clamped.X);
        Canvas.SetTop(element, clamped.Y);
        SetStatus(string.Empty);
    }

    internal void StartPlacingSelected() => MoveButton_Click(this, new RoutedEventArgs());

    private void ResizeButton_Click(object sender, RoutedEventArgs e)
    {
        _placingSelected = false;
        if (_selectedBorder is not { } group || !_groupFrames.Contains(group))
        {
            _resizeTarget = null;
            SetStatus(Strings.ReferenceBoardResizeHelp);
            return;
        }

        _resizeTarget = group;
        SetStatus(Strings.ReferenceBoardResizeStatus);
    }

    /// <summary>Puts the group's bottom-right corner at the point, no smaller than a group may be.</summary>
    internal void ResizeSelectedTo(Point corner)
    {
        var group = _resizeTarget;
        _resizeTarget = null;
        if (group is null)
            return;

        group.Width = Math.Max(MinGroupWidth, corner.X - Canvas.GetLeft(group));
        group.Height = Math.Max(MinGroupHeight, corner.Y - Canvas.GetTop(group));
        var clamped = ReferenceBoardLayoutService.ClampPosition(Canvas.GetLeft(group), Canvas.GetTop(group), group.Width, group.Height);
        Canvas.SetLeft(group, clamped.X);
        Canvas.SetTop(group, clamped.Y);
        SelectBorder(group);
        SetStatus(string.Empty);
    }

    internal void StartResizingSelected() => ResizeButton_Click(this, new RoutedEventArgs());

    internal void AddGroup() => AddGroupButton_Click(this, new RoutedEventArgs());

    internal Border? SelectedItem => _selectedBorder;

    private void AddImageCard(string path)
    {
        var dimensions = ImageLoader.QuickDimensions(path);
        var pixelWidth = dimensions.width > 0 ? dimensions.width : (int)MaxImageWidth;
        var pixelHeight = dimensions.height > 0 ? dimensions.height : (int)MaxImageHeight;
        var size = FitWithin(pixelWidth, pixelHeight, MaxImageWidth, MaxImageHeight);
        var fileName = Path.GetFileName(path);
        var family = SupportedImageFormats.FormatFamily(path);

        var image = new Image
        {
            Width = size.Width,
            Height = size.Height,
            Stretch = Stretch.Uniform,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            Tag = path
        };

        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        _ = LoadBoardPreviewAsync(path, image, fileName);

        var caption = new TextBlock
        {
            Text = fileName,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 10, 0, 0)
        };
        SetResource(caption, TextBlock.ForegroundProperty, "TextBrush");

        var detail = new TextBlock
        {
            Text = $"{pixelWidth} x {pixelHeight} - {family}",
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0)
        };
        SetResource(detail, TextBlock.ForegroundProperty, "SubtextBrush");

        var stack = new StackPanel();
        stack.Children.Add(image);
        stack.Children.Add(caption);
        stack.Children.Add(detail);

        var card = CreateBoardBorder(
            width: Math.Max(220, size.Width + 24),
            height: size.Height + 76,
            backgroundResourceKey: "PanelBrush",
            borderResourceKey: "HairlineBrush",
            content: stack);

        card.ToolTip = path;
        AutomationProperties.SetName(card, Strings.Format(nameof(Strings.ReferenceBoardReferenceImageFormat), fileName));
        AddBoardElement(card, draggableHandle: card, zIndex: 20);
    }

    private async Task LoadBoardPreviewAsync(string path, Image image, string fileName)
    {
        try
        {
            var source = await Task.Run(() => ImageLoader.LoadPreviewImage(path));
            if (!string.Equals(image.Tag as string, path, StringComparison.OrdinalIgnoreCase))
                return;

            image.Source = source;
            if (source is BitmapSource sampleSource)
                RegisterImageInspector(image, sampleSource, fileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ImageMagick.MagickException)
        {
            if (string.Equals(image.Tag as string, path, StringComparison.OrdinalIgnoreCase))
                SetStatus(Strings.Format(nameof(Strings.ReferenceBoardPreviewFailedFormat), Path.GetFileName(path), ex.Message));
        }
    }

    private void AddNoteCard()
    {
        var header = CreateCardHeader(Strings.ReferenceBoardNote, Strings.ReferenceBoardNote);
        var editor = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            MinHeight = 110,
            Text = string.Empty
        };

        AutomationProperties.SetName(editor, Strings.ReferenceBoardNote);

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(header);
        Grid.SetRow(editor, 1);
        grid.Children.Add(editor);

        var card = CreateBoardBorder(
            width: 300,
            height: 190,
            backgroundResourceKey: "Surface0Brush",
            borderResourceKey: "HairlineBrush",
            content: grid);

        AutomationProperties.SetName(card, Strings.ReferenceBoardNote);
        AddBoardElement(card, draggableHandle: header, zIndex: 30);
    }

    private void AddGroupFrame()
    {
        var header = CreateCardHeader(Strings.ReferenceBoardGroup, Strings.ReferenceBoardGroup);
        var label = new TextBox
        {
            Text = Strings.ReferenceBoardGroup,
            FontWeight = FontWeights.SemiBold,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Margin = new Thickness(14, 42, 14, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            MinWidth = 160
        };
        SetResource(label, Control.ForegroundProperty, "TextBrush");

        var resizeGrip = new Thumb
        {
            Width = 18,
            Height = 18,
            Cursor = Cursors.SizeNWSE,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 8, 8),
            BorderThickness = new Thickness(1)
        };
        SetResource(resizeGrip, Control.BackgroundProperty, "AccentBrush");
        SetResource(resizeGrip, Control.BorderBrushProperty, "CrustBrush");

        resizeGrip.DragDelta += (_, e) =>
        {
            if (resizeGrip.Tag is not Border group)
                return;

            group.Width = Math.Max(MinGroupWidth, group.Width + e.HorizontalChange);
            group.Height = Math.Max(MinGroupHeight, group.Height + e.VerticalChange);
            var clamped = ReferenceBoardLayoutService.ClampPosition(
                Canvas.GetLeft(group),
                Canvas.GetTop(group),
                group.Width,
                group.Height);
            Canvas.SetLeft(group, clamped.X);
            Canvas.SetTop(group, clamped.Y);
        };

        var grid = new Grid();
        grid.Children.Add(label);
        grid.Children.Add(header);
        grid.Children.Add(resizeGrip);

        var groupFrame = CreateBoardBorder(
            width: 540,
            height: 330,
            backgroundResourceKey: "AccentPanelBrush",
            borderResourceKey: "AccentBrush",
            content: grid);

        groupFrame.BorderThickness = new Thickness(1.5);
        resizeGrip.Tag = groupFrame;
        _groupFrames.Add(groupFrame);
        AutomationProperties.SetName(groupFrame, Strings.ReferenceBoardGroup);
        AddBoardElement(groupFrame, draggableHandle: header, zIndex: 5);
    }

    private Border CreateBoardBorder(
        double width,
        double height,
        string backgroundResourceKey,
        string borderResourceKey,
        UIElement content)
    {
        var border = new Border
        {
            Width = width,
            Height = height,
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Effect = TryFindResource("Elevation.Low") as Effect,
            Child = content,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            Tag = borderResourceKey
        };
        SetResource(border, Border.BackgroundProperty, backgroundResourceKey);
        SetResource(border, Border.BorderBrushProperty, borderResourceKey);
        return border;
    }

    private Border CreateCardHeader(string title, string automationName)
    {
        var header = new Border
        {
            Height = 30,
            CornerRadius = new CornerRadius(7),
            Cursor = Cursors.SizeAll,
            Padding = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        SetResource(header, Border.BackgroundProperty, "SurfacePanelBrush");

        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        SetResource(titleBlock, TextBlock.ForegroundProperty, "SubtextBrush");
        header.Child = titleBlock;

        AutomationProperties.SetName(header, automationName);
        return header;
    }

    private void AddBoardElement(Border element, UIElement draggableHandle, int zIndex)
    {
        var position = ReferenceBoardLayoutService.NextCascadedPosition(_createdItemCount);
        _createdItemCount++;
        _itemCount++;

        Canvas.SetLeft(element, position.X);
        Canvas.SetTop(element, position.Y);
        Panel.SetZIndex(element, zIndex);

        RegisterDraggable(element, draggableHandle);
        BoardCanvas.Children.Add(element);
        SelectBorder(element);
        element.Focusable = true;
        element.MouseLeftButtonDown += (_, e) =>
        {
            SelectBorder(element);
            e.Handled = false;
        };

        UpdateEmptyState();
    }

    private void RegisterDraggable(FrameworkElement element, UIElement handle)
    {
        handle.MouseLeftButtonDown += (_, e) =>
        {
            SelectBorder(element as Border);
            _dragElement = element;
            _dragHandle = handle;
            _dragStart = e.GetPosition(BoardCanvas);
            _dragOrigin = new Point(Canvas.GetLeft(element), Canvas.GetTop(element));
            handle.CaptureMouse();
            e.Handled = true;
        };

        handle.MouseMove += (_, e) =>
        {
            if (_dragElement is null || !ReferenceEquals(_dragHandle, handle) || e.LeftButton != MouseButtonState.Pressed)
                return;

            var current = e.GetPosition(BoardCanvas);
            var desiredLeft = _dragOrigin.X + (current.X - _dragStart.X);
            var desiredTop = _dragOrigin.Y + (current.Y - _dragStart.Y);
            var clamped = ReferenceBoardLayoutService.ClampPosition(
                desiredLeft,
                desiredTop,
                _dragElement.ActualWidth > 0 ? _dragElement.ActualWidth : _dragElement.Width,
                _dragElement.ActualHeight > 0 ? _dragElement.ActualHeight : _dragElement.Height);

            Canvas.SetLeft(_dragElement, clamped.X);
            Canvas.SetTop(_dragElement, clamped.Y);
            e.Handled = true;
        };

        handle.LostMouseCapture += (_, _) =>
        {
            if (ShouldClearDragForLostCapture(_dragHandle, handle))
                ClearDragState(releaseCapture: false);
        };

        handle.MouseLeftButtonUp += (_, e) =>
        {
            if (!ShouldHandleDragMouseUp(_dragElement, _dragHandle, handle))
                return;

            ClearDragState(releaseCapture: true);
            e.Handled = true;
        };
    }

    internal static bool ShouldHandleDragMouseUp(FrameworkElement? dragElement, UIElement? activeHandle, UIElement eventHandle)
        => dragElement is not null && ReferenceEquals(activeHandle, eventHandle);

    internal static bool ShouldClearDragForLostCapture(UIElement? activeHandle, UIElement eventHandle)
        => ReferenceEquals(activeHandle, eventHandle);

    private void ClearDragState(bool releaseCapture)
    {
        var handle = _dragHandle;
        _dragElement = null;
        _dragHandle = null;

        if (releaseCapture && handle is not null && handle.IsMouseCaptured)
            handle.ReleaseMouseCapture();
    }

    private IEnumerable<ReferenceBoardItemBounds> GetBoardItemBounds()
    {
        foreach (UIElement child in BoardCanvas.Children)
        {
            if (child is not FrameworkElement element)
                continue;

            var width = element.ActualWidth > 0 ? element.ActualWidth : element.Width;
            var height = element.ActualHeight > 0 ? element.ActualHeight : element.Height;
            yield return new ReferenceBoardItemBounds(
                Canvas.GetLeft(element),
                Canvas.GetTop(element),
                width,
                height);
        }
    }

    private void ExportBoard(string path, Rect bounds)
    {
        var pixelWidth = Math.Max(1, (int)Math.Ceiling(bounds.Width));
        var pixelHeight = Math.Max(1, (int)Math.Ceiling(bounds.Height));

        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(Brush("ViewportBrush"), null, new Rect(0, 0, pixelWidth, pixelHeight));
            context.PushTransform(new TranslateTransform(-bounds.Left, -bounds.Top));
            context.DrawRectangle(
                new VisualBrush(BoardCanvas)
                {
                    Stretch = Stretch.Fill,
                    AlignmentX = AlignmentX.Left,
                    AlignmentY = AlignmentY.Top
                },
                null,
                new Rect(0, 0, BoardCanvas.Width, BoardCanvas.Height));
            context.Pop();
        }

        var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private void ApplyDragEffects(DragEventArgs e)
    {
        e.Effects = TryGetDroppedFiles(e, out _) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private static bool TryGetDroppedFiles(DragEventArgs e, out string[] files)
    {
        files = [];

        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return false;

        files = ((string[]?)e.Data.GetData(DataFormats.FileDrop) ?? [])
            .Where(File.Exists)
            .ToArray();

        return files.Any(SupportedImageFormats.IsSupported);
    }

    private void SelectBorder(Border? border)
    {
        if (_selectedBorder is not null)
            SetResource(_selectedBorder, Border.BorderBrushProperty, _selectedBorder.Tag as string ?? "HairlineBrush");

        _selectedBorder = border;

        if (_selectedBorder is null)
            return;

        SetResource(_selectedBorder, Border.BorderBrushProperty, "AccentBrush");
        _selectedBorder.Focus();
    }

    private void UpdateEmptyState()
    {
        EmptyState.Visibility = _itemCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetStatus(string message)
    {
        // A new message ends the Undo offered with the previous one.
        _statusUndo.Expire();
        StatusText.Text = message;
    }

    private void RegisterImageInspector(Image image, BitmapSource source, string fileName)
    {
        image.MouseMove += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
                return;

            if (TrySampleImageElement(image, source, e.GetPosition(image), out var sample))
                SetStatus(Strings.Format(nameof(Strings.ReferenceBoardSampleFormat), fileName, sample.Summary));
        };

        image.MouseLeftButtonDown += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
                return;

            if (!TrySampleImageElement(image, source, e.GetPosition(image), out var sample))
                return;

            try
            {
                ClipboardService.SetText(sample.Summary);
                SetStatus(Strings.Format(nameof(Strings.ReferenceBoardCopiedSampleFormat), fileName, sample.Summary));
            }
            catch (Exception ex)
            {
                SetStatus(Strings.Format(nameof(Strings.ReferenceBoardCopyFailedFormat), ex.Message));
            }

            e.Handled = true;
        };
    }

    private static bool TrySampleImageElement(Image image, BitmapSource source, Point point, out PixelSample sample)
    {
        sample = default!;

        if (!PixelInspectorService.TryMapElementPointToPixel(
                point,
                image.ActualWidth,
                image.ActualHeight,
                source.PixelWidth,
                source.PixelHeight,
                out var coordinate))
        {
            return false;
        }

        sample = PixelInspectorService.SamplePixel(source, coordinate);
        return true;
    }

    private Brush Brush(string key) => TryFindResource(key) as Brush ?? Brushes.Transparent;

    private static void SetResource(FrameworkElement element, DependencyProperty property, string resourceKey)
        => element.SetResourceReference(property, resourceKey);

    private static Size FitWithin(double width, double height, double maxWidth, double maxHeight)
    {
        if (width <= 0 || height <= 0)
            return new Size(maxWidth, maxHeight);

        var scale = Math.Min(maxWidth / width, maxHeight / height);
        scale = Math.Min(1, scale);
        return new Size(Math.Max(1, width * scale), Math.Max(1, height * scale));
    }
}
