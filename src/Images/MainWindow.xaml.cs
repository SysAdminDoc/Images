using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Images.Controls;
using Images.Services;
using Images.ViewModels;

namespace Images;

public partial class MainWindow : Window
{
    private const double WorkAreaMargin = 24;
    private const int WmDisplayChange = 0x007E;
    private const int WmMouseHWheel = 0x020E;

    internal enum DropOpenKind
    {
        None,
        Folder,
        SingleFile,
        FileList
    }

    internal sealed record DropOpenRequest(DropOpenKind Kind, IReadOnlyList<string> Paths)
    {
        public static DropOpenRequest None { get; } = new(DropOpenKind.None, []);
        public bool IsAccepted => Kind != DropOpenKind.None;
        public string? FirstPath => Paths.Count > 0 ? Paths[0] : null;
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    // V50-07: the watch runs on its own thread; its toasts are shown here.
    private void OnWatchFolderReported(WatchFolderReport report)
        => Dispatcher.BeginInvoke(() => Vm.ShowWatchFolderReport(report));
    private PixelCoordinate? _inspectorSelectionStart;
    private PixelCoordinate? _canvasSelectionStart;
    private PixelCoordinate? _cropSelectionStart;
    private bool _exposureBrushPainting;
    private bool _redEyeCorrectionPainting;
    private bool _retouchPainting;
    private HwndSource? _hwndSource;
    private bool _overlayExitHotKeyRegistered;
    private bool _syncingCompareCanvases;
    private bool _continuousArchiveScrollQueued;
    private string? _dragPathVerdictKey;
    private string? _dragPathVerdict;
    private bool _isUiaBackground;
    // V30-32: zoom and pan follow other Images windows that have sync on.
    private readonly object _viewSyncGate = new();
    private ViewSyncService? _viewSync;
    private SyncedView? _incomingView;
    private bool _incomingViewQueued;
    private bool _applyingSyncedView;

    // V140-244: the details panel is built after the first frame, once the first picture is up.
    private bool _firstFrameShown;
    private bool _rightSidePanelQueued;
    private bool _rightSidePanelBuilt;
    private ListBox? _sidePreviewItems;

    public MainWindow()
    {
        InitializeComponent();

        // V20-02: window-state persistence. Restore BEFORE Show so WPF positions first-paint
        // correctly; save on Closing.
        RestoreWindowState();
        ClampWindowToWorkArea();
        Closing += SaveWindowState;

        // V140-385: the title bar can stay hidden in a normal window.
        _titleBarHidden = SettingsService.Instance.GetBool(Keys.HideTitleBar, false);
        StateChanged += (_, _) => UpdateMaximizedOverhang();
        ApplyTitleBar();

        ContentRendered += (_, _) =>
        {
            _firstFrameShown = true;
            QueueRightSidePanel();
            // A picture that takes a while to decode doesn't leave the panel empty.
            var fallback = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            fallback.Tick += (_, _) =>
            {
                fallback.Stop();
                EnsureRightSidePanel();
            };
            fallback.Start();
        };

        // V20-27: wire the send-to-monitor callback and rebuild the palette so dynamic
        // "Send to monitor N" entries get a live delegate.
        Vm.RequestSendToMonitor = SendToMonitor;

        // V140-185: filmstrip and gallery tiles drag out to other apps as copies.
        FileDragOut.Attach(FilmstripItems, item => (item as FolderPreviewItem)?.Path);
        FileDragOut.Attach(GalleryItems, item => (item as FolderPreviewItem)?.Path);
        Vm.SelectedGalleryPaths = () => GalleryItems.SelectedItems.OfType<FolderPreviewItem>().Select(item => item.Path).ToList();
        Vm.RequestArchivePassword = PromptArchivePassword;
        Vm.RequestToggleLoupe = ToggleKeyboardLoupeActiveCanvas;
        Vm.RefreshCommandPalette();
        WatchFolderHost.Reported += OnWatchFolderReported;
        Closed += (_, _) =>
        {
            WatchFolderHost.Reported -= OnWatchFolderReported;
            UnregisterOverlayExitHotKey();
            _hwndSource?.RemoveHook(WndProc);
            _viewSync?.Dispose();
            Vm.Dispose();
        };
        Vm.FolderPreviewItems.CollectionChanged += (_, _) => QueueCenterCurrentPreviewItems();
        Vm.ContinuousArchivePages.CollectionChanged += (_, _) => QueueContinuousArchivePosition();
        // A key that comes up in another window never reaches this one.
        Deactivated += (_, _) =>
        {
            if (_navigationHold is not null)
                EndNavigationHold();
        };
        Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.CurrentImage) or nameof(MainViewModel.IsOperationBusy))
                QueueRightSidePanel();
            if (e.PropertyName is nameof(MainViewModel.ShowFilmstrip) or nameof(MainViewModel.ShowSideFolderPreview))
            {
                QueueCenterCurrentPreviewItems();
            }
            if (e.PropertyName is nameof(MainViewModel.ShowGallery))
            {
                QueueCenterCurrentPreviewItems();
            }
            if (e.PropertyName is nameof(MainViewModel.IsPinnedOverlayMode)
                or nameof(MainViewModel.IsOverlayClickThrough)
                or nameof(MainViewModel.OverlayOpacity))
            {
                ApplyOverlayWindowState();
            }
            if (e.PropertyName is nameof(MainViewModel.MotionVideoPath))
            {
                if (Vm.MotionVideoPath is not null)
                    MotionVideoPlayer.Source = new Uri(Vm.MotionVideoPath, UriKind.Absolute);
                else
                {
                    MotionVideoPlayer.Stop();
                    MotionVideoPlayer.Source = null;
                }
            }
            if (e.PropertyName is nameof(MainViewModel.PageIndex)
                or nameof(MainViewModel.ShowArchiveContinuousReader))
            {
                QueueContinuousArchivePosition();
            }
        };

        Canvas.SoftProofFailed += (_, reason) => Vm.ReportSoftProofFailure(reason);
        Canvas.SwipeNavigate += (_, dir) =>
        {
            if (dir == Controls.SwipeDirection.Left) Vm.NextCommand.Execute(null);
            else Vm.PrevCommand.Execute(null);
        };
        Viewport.MouseEnter += (_, _) => FadeArrows(1.0);
        Viewport.MouseLeave += (_, _) => FadeArrows(ArrowsHaveKeyboard ? 1.0 : 0.0);
        // Tab reaches the arrows too, and a control with the keyboard has to be visible.
        PrevArrow.IsKeyboardFocusedChanged += (_, _) => FadeArrows(ArrowsHaveKeyboard || Viewport.IsMouseOver ? 1.0 : 0.0);
        NextArrow.IsKeyboardFocusedChanged += (_, _) => FadeArrows(ArrowsHaveKeyboard || Viewport.IsMouseOver ? 1.0 : 0.0);
        _edgeHideTimer.Tick += EdgeHideTimer_Tick;
        MouseMove += (_, e) => FullscreenEdgeCheck(e.GetPosition(this));
        LocationChanged += (_, _) => RefreshDisplayColorState(force: false);
        Activated += (_, _) => RefreshDisplayColorState(force: false, onlyIfProfileChanged: true);
        Loaded += (_, _) =>
        {
            if (!_isUiaBackground)
                Focus();
            QueueCenterCurrentPreviewItems();
            if (Vm.IsPeekMode || _isUiaBackground) return;

            // P-04: kick off a throttled update check 3 seconds after UI is interactive so the
            // first image load isn't competing with HTTPS handshake. Fire-and-forget; any
            // failure is swallowed inside CheckForUpdatesAsync.
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                await System.Threading.Tasks.Task.Delay(3000).ConfigureAwait(false);
                await Dispatcher.InvokeAsync(async () => await Vm.CheckForUpdatesAsync(userInitiated: false));
            });
        };
        SourceInitialized += OnSourceInitialized;
    }

    private void Viewport_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (Viewport.ContextMenu is not { } menu) return;

        menu.PlacementTarget = Viewport;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void ContextBarMore_Click(object sender, RoutedEventArgs e)
    {
        if (Viewport.ContextMenu is not { } menu) return;

        menu.PlacementTarget = sender as UIElement ?? Viewport;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private bool _previewCenterQueued;

    private void QueueCenterCurrentPreviewItems()
    {
        if (_previewCenterQueued) return;

        _previewCenterQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _previewCenterQueued = false;
            CenterCurrentPreviewItems();
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void CenterCurrentPreviewItems()
    {
        CenterCurrentPreviewItem(FilmstripItems);
        if (_sidePreviewItems is not null)
            CenterCurrentPreviewItem(_sidePreviewItems);
        CenterCurrentPreviewItem(GalleryItems);
    }

    private void QueueRightSidePanel()
    {
        if (_rightSidePanelQueued || _rightSidePanelBuilt || !_firstFrameShown)
            return;
        // A picture on its way goes first. Built in the same pass, the panel would hold it back.
        if (Vm.CurrentImage is null && Vm.IsOperationBusy)
            return;
        _rightSidePanelQueued = true;
        Dispatcher.BeginInvoke(new Action(EnsureRightSidePanel), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>
    /// Builds the details panel from its template (V140-244). Its named controls go into the
    /// window's name scope, so FindName still finds them.
    /// </summary>
    internal void EnsureRightSidePanel()
    {
        if (_rightSidePanelBuilt)
            return;
        _rightSidePanelBuilt = true;
        RightSidePanelHost.ContentTemplate = (DataTemplate)RightSidePanel.Resources["RightSidePanelContent"];
        RightSidePanelHost.SetBinding(ContentPresenter.ContentProperty, new System.Windows.Data.Binding());
        RightSidePanelHost.ApplyTemplate();
        if (VisualTreeHelper.GetChildrenCount(RightSidePanelHost) > 0)
            RegisterPanelNames(VisualTreeHelper.GetChild(RightSidePanelHost, 0));
        _sidePreviewItems = FindName("SidePreviewItems") as ListBox;
        QueueCenterCurrentPreviewItems();
    }

    private void RegisterPanelNames(DependencyObject node)
    {
        if (node is FrameworkElement { Name.Length: > 0 } element && FindName(element.Name) is null)
            RegisterName(element.Name, element);
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            RegisterPanelNames(child);
    }

    private static void CenterCurrentPreviewItem(ListBox items)
    {
        if (!items.IsVisible || items.Items.Count == 0) return;

        FolderPreviewItem? current = null;
        foreach (var item in items.Items)
        {
            if (item is FolderPreviewItem previewItem && previewItem.IsCurrent)
            {
                current = previewItem;
                break;
            }
        }

        if (current is null) return;
        items.ScrollIntoView(current);
        items.UpdateLayout();

        var scroll = FindVisualChild<ScrollViewer>(items);
        if (scroll is null) return;

        scroll.UpdateLayout();
        if (scroll.ViewportWidth <= 0) return;

        // The strips scroll by whole tiles, so offset and viewport count tiles, not pixels.
        var target = items.Items.IndexOf(current) - (scroll.ViewportWidth - 1) / 2;
        scroll.ScrollToHorizontalOffset(Math.Clamp(target, 0, scroll.ScrollableWidth));
    }

    private static T? FindVisualChild<T>(DependencyObject parent)
        where T : DependencyObject
    {
        var childCount = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < childCount; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;

            var descendant = FindVisualChild<T>(child);
            if (descendant is not null) return descendant;
        }

        return null;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent)
        where T : DependencyObject
    {
        var childCount = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < childCount; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                yield return match;

            foreach (var descendant in FindVisualChildren<T>(child))
                yield return descendant;
        }
    }

    private void QueueContinuousArchivePosition()
    {
        if (_continuousArchiveScrollQueued || !Vm.ShowArchiveContinuousReader)
            return;

        _continuousArchiveScrollQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _continuousArchiveScrollQueued = false;
            if (!Vm.ShowArchiveContinuousReader ||
                Vm.PageIndex < 0 ||
                Vm.PageIndex >= Vm.ContinuousArchivePages.Count)
            {
                return;
            }

            var page = Vm.ContinuousArchivePages[Vm.PageIndex];
            ContinuousArchiveReader.SelectedItem = page;
            ContinuousArchiveReader.ScrollIntoView(page);
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void ContinuousArchivePage_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ArchiveContinuousPageItem page })
            _ = page.EnsureLoadedAsync();
    }

    private void ContinuousArchivePage_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ArchiveContinuousPageItem page })
            page.Release();
    }

    private void ContinuousArchiveReader_CleanUpVirtualizedItem(
        object sender,
        CleanUpVirtualizedItemEventArgs e)
    {
        if (e.Value is ArchiveContinuousPageItem page)
            page.Release();
    }

    private void ContinuousArchiveReader_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!Vm.ShowArchiveContinuousReader || e.OriginalSource is not ScrollViewer)
            return;

        ArchiveContinuousPageItem? mostVisiblePage = null;
        var greatestVisibleHeight = 0d;
        foreach (var container in FindVisualChildren<ListBoxItem>(ContinuousArchiveReader))
        {
            if (container.DataContext is not ArchiveContinuousPageItem page || !container.IsVisible)
                continue;

            Rect bounds;
            try
            {
                bounds = container.TransformToAncestor(ContinuousArchiveReader)
                    .TransformBounds(new Rect(new Point(0, 0), container.RenderSize));
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            var visibleTop = Math.Max(0, bounds.Top);
            var visibleBottom = Math.Min(ContinuousArchiveReader.ActualHeight, bounds.Bottom);
            var visibleHeight = Math.Max(0, visibleBottom - visibleTop);
            if (visibleHeight > greatestVisibleHeight)
            {
                greatestVisibleHeight = visibleHeight;
                mostVisiblePage = page;
            }
        }

        if (mostVisiblePage is not null)
            Vm.UpdateContinuousArchivePosition(mostVisiblePage.PageIndex);
    }

    private void PreviewThumbnail_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FolderPreviewItem item })
            Vm.EnsurePreviewThumbnailCommand.Execute(item);
    }

    // The strips mark the photo that is open. A right-click or a screen reader can select another
    // tile without opening it, so put the selection back.
    private void PreviewStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var strip = (ListBox)sender;
        if (!ReferenceEquals(strip.SelectedItem, Vm.CurrentFolderPreviewItem))
            strip.GetBindingExpression(ListBox.SelectedItemProperty)?.UpdateTarget();
    }

    // The list has already moved the keyboard to the next tile if there is one. Past the last tile
    // the key stops here, because the window would take it as "next photo".
    private void PreviewTiles_KeyDown(object sender, KeyEventArgs e)
    {
        var towardsATile = e.Key is Key.Left or Key.Right ||
                           (ReferenceEquals(sender, GalleryItems) && e.Key is Key.Up or Key.Down);
        if (towardsATile && Keyboard.Modifiers == ModifierKeys.None)
            e.Handled = true;
    }

    private void GalleryItems_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Vm.IsGalleryOpen && Vm.SelectedGalleryItem is not null)
            Vm.IsGalleryOpen = false;
    }

    private void FolderSortButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // Flip the native title bar to dark so the Catppuccin Mocha interior doesn't sit inside a
        // default light caption. Best-effort — pre-20H1 no-ops cleanly via the service.
        var hwnd = new WindowInteropHelper(this).Handle;
        if (_isUiaBackground)
            OverlayWindowService.ApplyBackgroundSmokeStyle(hwnd);
        WindowChrome.ApplyDarkCaption(hwnd);
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        RefreshDisplayColorState(force: true);
        ApplyOverlayWindowState();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == OverlayWindowService.WmHotKey && wParam.ToInt32() == OverlayWindowService.ExitHotKeyId)
        {
            Vm.ExitOverlayModeCommand.Execute(null);
            handled = true;
        }
        else if (msg == WmDisplayChange)
        {
            RefreshDisplayColorState(force: true);
        }
        else if (msg == WmMouseHWheel && Canvas.IsMouseOver)
        {
            // WPF has no event for the horizontal wheel; the delta is the high word of wParam.
            handled = Canvas.PanHorizontalWheel((short)((wParam.ToInt64() >> 16) & 0xFFFF));
        }

        return IntPtr.Zero;
    }

    private void RefreshDisplayColorState(bool force, bool onlyIfProfileChanged = false)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero &&
            (onlyIfProfileChanged ? DisplayColorService.RefreshIfProfileChanged(hwnd) : DisplayColorService.RefreshForWindow(hwnd, force)))
        {
            // Never decode inside WM_DISPLAYCHANGE or the native move/size loop. Deferring to
            // background dispatcher priority keeps monitor transitions responsive and coalesces
            // naturally behind higher-priority input/layout work.
            Dispatcher.BeginInvoke(
                new Action(Vm.OnDisplayColorStateChanged),
                System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    private void ApplyOverlayWindowState()
    {
        if (Vm.IsPeekMode)
            return;

        Topmost = Vm.IsPinnedOverlayMode;
        Opacity = Vm.IsPinnedOverlayMode ? Vm.OverlayOpacity : 1.0;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var wantsClickThrough = Vm.IsPinnedOverlayMode && Vm.IsOverlayClickThrough;
        EnsureOverlayExitHotKey(hwnd, Vm.IsPinnedOverlayMode);
        OverlayWindowService.ApplyClickThrough(hwnd, wantsClickThrough && _overlayExitHotKeyRegistered);
        Vm.SetOverlayExitHotKeyAvailable(!Vm.IsPinnedOverlayMode || _overlayExitHotKeyRegistered);
    }

    private void EnsureOverlayExitHotKey(IntPtr hwnd, bool shouldRegister)
    {
        if (shouldRegister)
        {
            if (_overlayExitHotKeyRegistered)
                return;

            _overlayExitHotKeyRegistered = OverlayWindowService.RegisterExitHotKey(hwnd);
            return;
        }

        UnregisterOverlayExitHotKey();
    }

    private void UnregisterOverlayExitHotKey()
    {
        if (!_overlayExitHotKeyRegistered)
            return;

        var hwnd = new WindowInteropHelper(this).Handle;
        OverlayWindowService.UnregisterExitHotKey(hwnd);
        _overlayExitHotKeyRegistered = false;
    }

    /// <param name="explorerSort">The sort of the Explorer window the file was opened from, if one answered.</param>
    public void OpenPath(string path, DirectorySortMode? explorerSort = null)
    {
        if (explorerSort is { } mode)
            Vm.FollowExplorerSort(mode);
        Vm.BeginOpenFile(path);
    }

    public void OpenPathList(IReadOnlyList<string> paths) => Vm.OpenFileList(paths);

    /// <summary>Shows a file another launch handed over and brings this window forward.</summary>
    /// <summary>
    /// Says whether this window takes a file a second launch handed over, and comes forward if it
    /// does. Quick on purpose: the launch is waiting for the answer. The file opens afterward, in
    /// <see cref="OpenHandedOffPath"/>.
    /// </summary>
    internal bool AcceptHandedOffPath(string path)
    {
        if (Vm.IsPeekMode || !App.TryResolveArgPath(path, out _))
            return false;

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        return true;
    }

    internal void OpenHandedOffPath(string path)
    {
        if (App.TryResolveArgPath(path, out var resolved))
            OpenPath(resolved);
    }

    /// <summary>
    /// V20-31: start listen mode on the specified loopback TCP port.
    /// Called by App.xaml.cs when the launch argv contains <c>--listen &lt;port&gt;</c>.
    /// </summary>
    public void StartListenMode(int port) => Vm.StartListenMode(port);

    /// <summary>
    /// V20-32: enter chromeless preview mode (PowerToys-Peek-style invocation). The window
    /// becomes a borderless, topmost, maximized overlay with the side panel + bottom toolbar
    /// hidden — only the image and floating navigation arrows remain. Escape closes the window.
    /// Called by App.xaml.cs when the launch argv matches `--peek &lt;path&gt;`.
    /// </summary>
    public void EnterPeekMode(string path)
    {
        Vm.IsPeekMode = true;
        Vm.IsFullscreen = true;          // collapses the side-panel column to 0 width
        ApplyTitleBar();                 // V140-385: peek has no frame to hide
        WindowStyle = WindowStyle.None;  // borderless
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;
        Topmost = true;                  // floats over whatever invoked us
        Vm.BeginOpenFile(path);
    }

    private readonly CubicEase _easeOut = new() { EasingMode = EasingMode.EaseOut };

    private bool ArrowsHaveKeyboard => PrevArrow.IsKeyboardFocused || NextArrow.IsKeyboardFocused;

    private void FadeArrows(double target)
    {
        if (!Vm.HasImage) return;
        var anim = new DoubleAnimation
        {
            To = target,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = _easeOut,
        };
        MotionPolicy.Animate(PrevArrow, OpacityProperty, anim);
        MotionPolicy.Animate(NextArrow, OpacityProperty, anim);
    }

    // V20-20: advance the zoom-mode wheel Fit → 1:1 → FitWidth → FitHeight → Fill → Fit.
    private Images.Controls.ZoomPanImage.ZoomMode _zoomMode = Images.Controls.ZoomPanImage.ZoomMode.Fit;
    private Images.Controls.ZoomPanImage.ZoomMode NextZoomMode()
    {
        _zoomMode = _zoomMode switch
        {
            Images.Controls.ZoomPanImage.ZoomMode.Fit       => Images.Controls.ZoomPanImage.ZoomMode.OneToOne,
            Images.Controls.ZoomPanImage.ZoomMode.OneToOne  => Images.Controls.ZoomPanImage.ZoomMode.FitWidth,
            Images.Controls.ZoomPanImage.ZoomMode.FitWidth  => Images.Controls.ZoomPanImage.ZoomMode.FitHeight,
            Images.Controls.ZoomPanImage.ZoomMode.FitHeight => Images.Controls.ZoomPanImage.ZoomMode.Fill,
            _                                                => Images.Controls.ZoomPanImage.ZoomMode.Fit,
        };
        Vm.ShowToast(Localization.Strings.Format(nameof(Localization.Strings.MainToastZoomFormat), ZoomModeName(_zoomMode)));
        return _zoomMode;
    }

    private static string ZoomModeName(Images.Controls.ZoomPanImage.ZoomMode mode) => mode switch
    {
        Images.Controls.ZoomPanImage.ZoomMode.OneToOne  => Localization.Strings.MainZoomModeOneToOne,
        Images.Controls.ZoomPanImage.ZoomMode.FitWidth  => Localization.Strings.MainZoomModeFitWidth,
        Images.Controls.ZoomPanImage.ZoomMode.FitHeight => Localization.Strings.MainZoomModeFitHeight,
        Images.Controls.ZoomPanImage.ZoomMode.Fill      => Localization.Strings.MainUiFill,
        _                                                => Localization.Strings.MainUiFit,
    };

    private async void SyncViewMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (SyncViewMenuItem.IsChecked)
            StartViewSync();
        else
            await StopViewSyncAsync(tellOthers: true);
    }

    private void StartViewSync()
    {
        if (_viewSync is not null)
            return;
        try
        {
            _viewSync = ViewSyncService.Start(
                OnSyncedViewReceived,
                () => _ = Dispatcher.InvokeAsync(async () =>
                {
                    if (_viewSync is null)
                        return;
                    await StopViewSyncAsync(tellOthers: false);
                    Vm.ShowToast(Localization.Strings.MainSyncViewTurnedOffElsewhere);
                }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SyncViewMenuItem.IsChecked = false;
            Vm.ShowToast(Localization.Strings.Format(nameof(Localization.Strings.MainSyncViewFailedFormat), ex.Message));
            return;
        }

        SyncViewMenuItem.IsChecked = true;
        Canvas.ViewChanged += Canvas_ViewChangedForSync;
        Vm.ShowToast(Localization.Strings.MainSyncViewOn);
    }

    private async Task StopViewSyncAsync(bool tellOthers)
    {
        SyncViewMenuItem.IsChecked = false;
        var sync = _viewSync;
        if (sync is null)
            return;
        _viewSync = null;
        Canvas.ViewChanged -= Canvas_ViewChangedForSync;
        if (tellOthers)
            await sync.TurnOffAsync();
        else
            sync.Dispose();
    }

    // Called on a pipe thread; only the newest view waits for the UI thread.
    private void OnSyncedViewReceived(SyncedView view)
    {
        lock (_viewSyncGate)
        {
            _incomingView = view;
            if (_incomingViewQueued)
                return;
            _incomingViewQueued = true;
        }
        _ = Dispatcher.InvokeAsync(ApplyIncomingView, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void ApplyIncomingView()
    {
        SyncedView? view;
        lock (_viewSyncGate)
        {
            view = _incomingView;
            _incomingView = null;
            _incomingViewQueued = false;
        }
        if (view is null || _viewSync is null)
            return;

        // Applying a view raises ViewChanged; that change came from the other window, so it isn't sent back.
        _applyingSyncedView = true;
        try
        {
            Canvas.ApplySyncedView(view.Value);
        }
        finally
        {
            _applyingSyncedView = false;
        }
    }

    private void Canvas_ViewChangedForSync(object? sender, EventArgs e)
    {
        if (!_applyingSyncedView && _viewSync is not null && Canvas.GetSyncedView() is { } view)
            _viewSync.Publish(view);
    }

    private void CompareCanvas_ViewChanged(object sender, EventArgs e)
    {
        if (_syncingCompareCanvases ||
            !Vm.ShowCompareMode ||
            sender is not ZoomPanImage source ||
            !source.IsVisible)
        {
            return;
        }

        _syncingCompareCanvases = true;
        try
        {
            var state = source.GetViewState();
            foreach (var target in VisibleCompareCanvases())
            {
                if (!ReferenceEquals(target, source))
                    target.SetViewState(state);
            }
        }
        finally
        {
            _syncingCompareCanvases = false;
        }
    }

    private IEnumerable<ZoomPanImage> VisibleCompareCanvases()
    {
        if (ComparePrimaryCanvas?.IsVisible == true)
            yield return ComparePrimaryCanvas;
        if (CompareSecondaryCanvas?.IsVisible == true)
            yield return CompareSecondaryCanvas;
        if (CompareOverlayPrimaryCanvas?.IsVisible == true)
            yield return CompareOverlayPrimaryCanvas;
        if (CompareOverlaySecondaryCanvas?.IsVisible == true)
            yield return CompareOverlaySecondaryCanvas;
    }

    private ZoomPanImage ActiveImageCanvas()
    {
        if (Vm.ShowCompareMode)
        {
            if (ComparePrimaryCanvas?.IsVisible == true)
                return ComparePrimaryCanvas;
            if (CompareOverlayPrimaryCanvas?.IsVisible == true)
                return CompareOverlayPrimaryCanvas;
        }

        return Canvas;
    }

    private void SetActiveZoomMode(ZoomPanImage.ZoomMode mode) => ActiveImageCanvas().SetZoomMode(mode);
    private void ZoomActiveCanvasBy(double factor) => ActiveImageCanvas().ZoomBy(factor);
    private void ResetActiveCanvas() => ActiveImageCanvas().ResetView();
    private void OneToOneActiveCanvas() => ActiveImageCanvas().OneToOne();
    private void ToggleKeyboardLoupeActiveCanvas() => ActiveImageCanvas().ToggleKeyboardLoupe();

    private void FitButton_Click(object sender, RoutedEventArgs e)
    {
        if (!Vm.HasDisplayImage) return;

        _zoomMode = ZoomPanImage.ZoomMode.Fit;
        SetActiveZoomMode(_zoomMode);
    }

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e)
    {
        if (Vm.HasDisplayImage)
            ZoomActiveCanvasBy(1 / 1.2);
    }

    private void ZoomInButton_Click(object sender, RoutedEventArgs e)
    {
        if (Vm.HasDisplayImage)
            ZoomActiveCanvasBy(1.2);
    }

    // V20-02 + V20-27: restore saved window geometry with per-monitor awareness. When the app
    // was last on monitor X, we try to restore that monitor's saved geometry. Falls back to the
    // generic (legacy) keys, then to the primary work area clamp so nothing lands offscreen.
    private void RestoreWindowState()
    {
        var settings = SettingsService.Instance;
        if (!settings.GetBool(Keys.RememberWindowPlacement, true)) return;

        // V20-27: try per-monitor keys first. On first launch (before SourceInitialized) the
        // hwnd is 0, so GetCurrentMonitorDeviceName returns null and the generic keys, which
        // hold where the window was last closed, are read.
        var monitorId = MonitorService.GetCurrentMonitorDeviceName(this);
        var suffix = monitorId is not null ? "." + MonitorService.SanitizeDeviceName(monitorId) : null;

        var (w, h, l, t, maximized) = LoadWindowGeometry(settings, suffix);

        // Sanity clamp: width/height must be at least MinWidth/MinHeight; position must be
        // at least partially on-screen (>= 120 px of the window visible on any work area).
        // V140-221: with no handle yet, the monitor is the one the saved rectangle sits on, so a
        // window closed on the second monitor isn't pulled back to the main one.
        var waForClamp = monitorId is not null
            ? PhysicalToLogical(MonitorService.GetCurrentMonitorWorkArea(this))
            : WorkAreaFor(l, t, w, h);

        if (w >= MinWidth && h >= MinHeight && w <= waForClamp.Width * 4 && h <= waForClamp.Height * 4)
        {
            Width = w; Height = h;
        }

        if (!double.IsNaN(l) && !double.IsNaN(t))
        {
            var visibleL = Math.Max(waForClamp.Left, Math.Min(l, waForClamp.Right - 120));
            var visibleT = Math.Max(waForClamp.Top, Math.Min(t, waForClamp.Bottom - 120));
            Left = visibleL; Top = visibleT;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }

        if (maximized) WindowState = WindowState.Maximized;
    }

    private void ClampWindowToWorkArea()
    {
        if (WindowState == WindowState.Maximized)
            return;

        var workArea = WindowStartupLocation == WindowStartupLocation.Manual
            ? WorkAreaFor(Left, Top, Width, Height)
            : SystemParameters.WorkArea;
        if (workArea.Width <= 0 || workArea.Height <= 0)
            return;

        var fitted = MonitorService.FitInside(Left, Top, Width, Height, workArea, MinWidth, MinHeight, WorkAreaMargin);
        Width = fitted.Width;
        Height = fitted.Height;

        if (WindowStartupLocation != WindowStartupLocation.Manual)
            return;

        Left = fitted.Left;
        Top = fitted.Top;
    }

    // The monitor a saved window was on; the main one if that monitor is gone (V140-221).
    private static Rect WorkAreaFor(double left, double top, double width, double height)
        => MonitorService.PickWorkArea(left, top, width, height, MonitorService.GetLogicalWorkAreas(), SystemParameters.WorkArea);

    /// <summary>
    /// Loads window geometry from per-monitor keys (if suffix is non-null), falling back to
    /// the generic (legacy) keys.
    /// </summary>
    private static (double w, double h, double l, double t, bool maximized) LoadWindowGeometry(
        SettingsService settings, string? monitorSuffix)
    {
        // Try monitor-specific keys first.
        if (monitorSuffix is not null)
        {
            var mw = settings.GetDouble(Keys.WindowWidth + monitorSuffix, double.NaN);
            if (!double.IsNaN(mw))
            {
                return (
                    mw,
                    settings.GetDouble(Keys.WindowHeight + monitorSuffix, 600),
                    settings.GetDouble(Keys.WindowLeft + monitorSuffix, double.NaN),
                    settings.GetDouble(Keys.WindowTop + monitorSuffix, double.NaN),
                    settings.GetBool(Keys.WindowMaximized + monitorSuffix, false));
            }
        }

        // Fall back to generic (legacy) keys.
        return (
            settings.GetDouble(Keys.WindowWidth, double.NaN),
            settings.GetDouble(Keys.WindowHeight, double.NaN),
            settings.GetDouble(Keys.WindowLeft, double.NaN),
            settings.GetDouble(Keys.WindowTop, double.NaN),
            settings.GetBool(Keys.WindowMaximized, false));
    }

    private void SaveWindowState(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (Vm.IsPeekMode || _isUiaBackground) return;

        var settings = SettingsService.Instance;
        if (!settings.GetBool(Keys.RememberWindowPlacement, true)) return;

        // Only record non-maximized geometry; if the user's maximized, the RestoreBounds holds
        // what they'd get back after unmaximize, so that's what we want to persist.
        var bounds = WindowState == WindowState.Maximized ? RestoreBounds : new Rect(Left, Top, Width, Height);

        // V20-27: save both generic (legacy) keys and per-monitor keys.
        settings.SetDouble(Keys.WindowLeft, bounds.Left);
        settings.SetDouble(Keys.WindowTop, bounds.Top);
        settings.SetDouble(Keys.WindowWidth, bounds.Width);
        settings.SetDouble(Keys.WindowHeight, bounds.Height);
        settings.SetBool(Keys.WindowMaximized, WindowState == WindowState.Maximized);

        var monitorId = MonitorService.GetCurrentMonitorDeviceName(this);
        if (monitorId is not null)
        {
            var suffix = "." + MonitorService.SanitizeDeviceName(monitorId);
            settings.SetDouble(Keys.WindowLeft + suffix, bounds.Left);
            settings.SetDouble(Keys.WindowTop + suffix, bounds.Top);
            settings.SetDouble(Keys.WindowWidth + suffix, bounds.Width);
            settings.SetDouble(Keys.WindowHeight + suffix, bounds.Height);
            settings.SetBool(Keys.WindowMaximized + suffix, WindowState == WindowState.Maximized);
        }
    }

    // V140-385: with the title bar hidden, a window that isn't fullscreen gets a WindowChrome with no
    // caption, so it still resizes from its edges and snaps. Dragging the picture moves it, and the
    // context menu and Alt+Space reach minimize, maximize and close. Fullscreen and peek take it off.
    private bool _titleBarHidden;

    internal void SetTitleBarHidden(bool hidden)
    {
        _titleBarHidden = hidden;
        SettingsService.Instance.SetBool(Keys.HideTitleBar, hidden);
        ApplyTitleBar();
    }

    private void ApplyTitleBar()
    {
        var chrome = _titleBarHidden && !Vm.IsFullscreen
            ? new System.Windows.Shell.WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = SystemParameters.WindowResizeBorderThickness,
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false
            }
            : null;
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, chrome);
        UpdateMaximizedOverhang();
    }

    // A maximized window hangs past the screen by its frame on every side. With the caption gone the
    // picture fills that strip too, so a border of the same size keeps it on screen.
    private void UpdateMaximizedOverhang()
    {
        BorderThickness = WindowState == WindowState.Maximized && System.Windows.Shell.WindowChrome.GetWindowChrome(this) is not null
            ? WindowChrome.MaximizedOverhang(new WindowInteropHelper(this).Handle)
            : new Thickness(0);
    }

    internal static bool PictureDragMovesWindow(bool titleBarHidden, bool fullscreen, bool maximized, bool zoomed, int clickCount)
        => titleBarHidden && !fullscreen && !maximized && !zoomed && clickCount < 2;

    private void MoveWindowFromPicture(MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed
            || !PictureDragMovesWindow(_titleBarHidden, Vm.IsFullscreen, WindowState == WindowState.Maximized, Canvas.IsZoomed, e.ClickCount))
            return;

        // Losing the capture ends the picture's own pan before the window takes the drag.
        Canvas.ReleaseMouseCapture();
        e.Handled = true;
        DragMove();
    }

    private void HideTitleBarMenuItem_Click(object sender, RoutedEventArgs e)
        => SetTitleBarHidden(HideTitleBarMenuItem.IsChecked);

    private void ViewportContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        var shown = System.Windows.Shell.WindowChrome.GetWindowChrome(this) is not null ? Visibility.Visible : Visibility.Collapsed;
        WindowCommandsSeparator.Visibility = shown;
        WindowMinimizeMenuItem.Visibility = shown;
        WindowMaximizeMenuItem.Visibility = shown;
        WindowCloseMenuItem.Visibility = shown;
        WindowMaximizeMenuItem.Header = WindowState == WindowState.Maximized
            ? Localization.Strings.MainWindowRestore
            : Localization.Strings.MainWindowMaximize;
    }

    private void WindowMinimizeMenuItem_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void WindowMaximizeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void WindowCloseMenuItem_Click(object sender, RoutedEventArgs e) => Close();

    // V140-188: with more than one monitor, the wallpaper menu also offers each one on its own.
    // Built when the menu opens, so a monitor plugged in since is listed.
    private const string WallpaperMonitorItemTag = "wallpaper-monitor";

    private ProjectorWindow? _projector;

    // V140-187: with one monitor there's nowhere to send the picture, so the entry says why.
    private void ViewMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu || !ReferenceEquals(e.OriginalSource, menu))
            return;

        var usable = _projector is not null || ProjectorTargets().Count > 0;
        ProjectorMenuItem.IsEnabled = usable;
        ProjectorMenuItem.ToolTip = usable ? null : Localization.Strings.MainShowOnAnotherMonitorOnlyOne;
        HideTitleBarMenuItem.IsChecked = _titleBarHidden;
    }

    private IReadOnlyList<MonitorService.MonitorInfo> ProjectorTargets()
        => ProjectorWindow.OtherMonitors(MonitorService.GetAllMonitors(), MonitorService.GetCurrentMonitorDeviceName(this));

    private void ProjectorMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu || !ReferenceEquals(e.OriginalSource, menu))
            return;

        menu.Items.Clear();
        if (_projector is { } open)
        {
            var stop = new MenuItem
            {
                Header = Localization.Strings.Format(nameof(Localization.Strings.MainStopShowingOnDisplayFormat), open.Monitor.DisplayNumber)
            };
            stop.Click += (_, _) => _projector?.Close();
            menu.Items.Add(stop);
            menu.Items.Add(new Separator());
        }

        foreach (var monitor in ProjectorTargets())
        {
            var item = new MenuItem
            {
                Header = Localization.Strings.Format(nameof(Localization.Strings.MainShowOnDisplayFormat), monitor.DisplayNumber),
                IsChecked = string.Equals(_projector?.Monitor.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += (_, _) => ShowProjector(monitor);
            menu.Items.Add(item);
        }

        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = Localization.Strings.MainShowOnAnotherMonitorOnlyOne, IsEnabled = false });
    }

    private void ShowProjector(MonitorService.MonitorInfo monitor)
    {
        _projector?.Close();
        var projector = new ProjectorWindow(monitor, Vm) { Owner = this };
        projector.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_projector, projector))
                return;
            _projector = null;
            Canvas.ViewChanged -= Canvas_ViewChangedForProjector;
        };
        _projector = projector;
        Canvas.ViewChanged -= Canvas_ViewChangedForProjector;
        Canvas.ViewChanged += Canvas_ViewChangedForProjector;
        projector.Show();
        projector.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, SendViewToProjector);
    }

    private void Canvas_ViewChangedForProjector(object? sender, EventArgs e)
        => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, SendViewToProjector);

    private void SendViewToProjector()
    {
        if (_projector is not null && Canvas.GetSyncedView() is { } view)
            _projector.ApplyView(view);
    }

    private const string OpenWithItemTag = "open-with-program";

    // V140-230: the chosen programs first, then Add a program, then a Remove list.
    private void OpenWithMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu || !ReferenceEquals(e.OriginalSource, menu))
            return;

        foreach (var stale in menu.Items.OfType<Control>().Where(item => Equals(item.Tag, OpenWithItemTag)).ToList())
            menu.Items.Remove(stale);

        var programs = Vm.OpenWithPrograms;
        if (programs.Count == 0)
            return;

        var index = 0;
        foreach (var program in programs)
        {
            menu.Items.Insert(index++, new MenuItem
            {
                Tag = OpenWithItemTag,
                Header = program.Name,
                ToolTip = program.Path,
                Command = Vm.OpenWithProgramCommand,
                CommandParameter = program
            });
        }

        menu.Items.Insert(index, new Separator { Tag = OpenWithItemTag });
        var remove = new MenuItem { Tag = OpenWithItemTag, Header = Localization.Strings.MainUiOpenWithRemoveProgram };
        foreach (var program in programs)
        {
            remove.Items.Add(new MenuItem
            {
                Header = program.Name,
                ToolTip = program.Path,
                Command = Vm.RemoveOpenWithProgramCommand,
                CommandParameter = program
            });
        }

        menu.Items.Add(remove);
    }

    private void WallpaperMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu || !ReferenceEquals(e.OriginalSource, menu))
            return;

        foreach (var stale in menu.Items.OfType<Control>().Where(item => Equals(item.Tag, WallpaperMonitorItemTag)).ToList())
            menu.Items.Remove(stale);

        var monitors = WallpaperService.GetMonitors();
        if (monitors.Count < 2)
            return;

        menu.Items.Add(new Separator { Tag = WallpaperMonitorItemTag });
        foreach (var monitor in monitors)
        {
            menu.Items.Add(new MenuItem
            {
                Tag = WallpaperMonitorItemTag,
                Header = string.Format(System.Globalization.CultureInfo.CurrentCulture, Localization.Strings.MainUiWallpaperOnDisplayFormat, monitor.Number),
                Command = Vm.SetWallpaperOnMonitorCommand,
                CommandParameter = monitor
            });
        }
    }

    /// <summary>
    /// Test-only launch posture for UI Automation: fixed-size, far offscreen, absent from the
    /// taskbar, and created with WS_EX_NOACTIVATE. It must be applied before Show().
    /// </summary>
    internal void PrepareUiaBackground()
    {
        _isUiaBackground = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = false;
        WindowState = WindowState.Normal;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32_000;
        Top = -32_000;
        Width = Math.Max(MinWidth, 1200);
        Height = Math.Max(MinHeight, 800);
    }

    /// <summary>
    /// V20-27: move the window to the monitor at the given zero-based index. Called from the
    /// VM via <see cref="MainViewModel.RequestSendToMonitor"/>.
    /// </summary>
    public void SendToMonitor(int monitorIndex)
    {
        var monitors = MonitorService.GetAllMonitors();
        if (monitorIndex < 0 || monitorIndex >= monitors.Count) return;
        MonitorService.MoveWindowToMonitor(this, monitors[monitorIndex]);
    }

    private string? PromptArchivePassword(string archiveName)
    {
        var dialog = new Window
        {
            Title = Localization.Strings.ArchivePasswordTitle,
            Width = 420,
            SizeToContent = System.Windows.SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize,
            Owner = this
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "BaseBrush");

        var hwnd = default(IntPtr);
        dialog.SourceInitialized += (_, _) =>
        {
            hwnd = new System.Windows.Interop.WindowInteropHelper(dialog).Handle;
            Services.WindowChrome.ApplyDarkCaption(hwnd);
        };

        string? result = null;
        var passwordBox = new System.Windows.Controls.PasswordBox
        {
            FontSize = 14,
            Padding = new Thickness(8, 6, 8, 6)
        };
        System.Windows.Automation.AutomationProperties.SetName(
            passwordBox, Localization.Strings.ArchivePasswordTitle);

        var okButton = new System.Windows.Controls.Button
        {
            Content = Localization.Strings.Ok,
            IsDefault = true,
            MinWidth = 80,
            Margin = new Thickness(8, 0, 0, 0)
        };
        okButton.SetResourceReference(FrameworkElement.StyleProperty, "ChromeButton");
        okButton.Click += (_, _) => { result = passwordBox.Password; dialog.DialogResult = true; };

        var cancelButton = new System.Windows.Controls.Button
        {
            Content = Localization.Strings.Cancel,
            IsCancel = true,
            MinWidth = 80
        };
        cancelButton.SetResourceReference(FrameworkElement.StyleProperty, "ChromeButton");

        var buttonsPanel = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        buttonsPanel.Children.Add(cancelButton);
        buttonsPanel.Children.Add(okButton);

        var labelText = new System.Windows.Controls.TextBlock
        {
            Text = string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                Localization.Strings.ArchivePasswordPrompt,
                archiveName),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 12)
        };
        labelText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextBrush");

        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(labelText);
        panel.Children.Add(passwordBox);
        panel.Children.Add(buttonsPanel);

        dialog.Content = panel;
        passwordBox.Focus();

        return dialog.ShowDialog() == true ? result : null;
    }

    /// <summary>
    /// Converts a physical-pixel rect to WPF logical units using the current DPI.
    /// </summary>
    private Rect PhysicalToLogical(Rect physical)
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is null)
            return physical;

        var dpiX = source.CompositionTarget.TransformFromDevice.M11;
        var dpiY = source.CompositionTarget.TransformFromDevice.M22;
        return new Rect(
            physical.Left * dpiX,
            physical.Top * dpiY,
            physical.Width * dpiX,
            physical.Height * dpiY);
    }

    // V15-07: F11 toggles fullscreen. Borderless maximized, side panel collapses via the
    // IsFullscreen VM flag. Previous window state is remembered so exit restores it exactly.
    private WindowState _preFullscreenState = WindowState.Normal;
    private WindowStyle _preFullscreenStyle = WindowStyle.SingleBorderWindow;
    private const double FullscreenEdgeZone = 40;
    private readonly System.Windows.Threading.DispatcherTimer _edgeHideTimer = new()
    {
        Interval = TimeSpan.FromSeconds(2)
    };
    private bool _fullscreenToolbarRevealed;
    private bool _fullscreenSidePanelRevealed;

    private void ToggleFullscreen()
    {
        if (Vm.IsFullscreen)
        {
            WindowStyle = _preFullscreenStyle;
            WindowState = _preFullscreenState;
            ResizeMode = ResizeMode.CanResize;
            Vm.IsFullscreen = false;
            RestoreFullscreenPanels();
            ApplyTitleBar();
        }
        else
        {
            _preFullscreenState = WindowState;
            _preFullscreenStyle = WindowStyle;
            System.Windows.Shell.WindowChrome.SetWindowChrome(this, null); // V140-385
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            Vm.IsFullscreen = true;
            HideFullscreenPanels();
        }
    }

    private void HideFullscreenPanels()
    {
        BottomToolbarGrid.Visibility = Visibility.Collapsed;
        RightSidePanel.Visibility = Visibility.Collapsed;
        _fullscreenToolbarRevealed = false;
        _fullscreenSidePanelRevealed = false;
    }

    private void RestoreFullscreenPanels()
    {
        _edgeHideTimer.Stop();
        BottomToolbarGrid.Visibility = Vm.IsPeekMode ? Visibility.Collapsed : Visibility.Visible;
        RightSidePanel.Visibility = Visibility.Visible;
        _fullscreenToolbarRevealed = false;
        _fullscreenSidePanelRevealed = false;
    }

    private void FullscreenEdgeCheck(Point mousePos)
    {
        if (!Vm.IsFullscreen || Vm.IsPeekMode)
            return;

        var height = ActualHeight;
        var width = ActualWidth;
        var nearBottom = mousePos.Y >= height - FullscreenEdgeZone;
        var nearRight = mousePos.X >= width - FullscreenEdgeZone;

        if (nearBottom && !_fullscreenToolbarRevealed)
        {
            BottomToolbarGrid.Visibility = Visibility.Visible;
            _fullscreenToolbarRevealed = true;
            RestartEdgeHideTimer();
        }
        else if (!nearBottom && _fullscreenToolbarRevealed)
        {
            BottomToolbarGrid.Visibility = Visibility.Collapsed;
            _fullscreenToolbarRevealed = false;
        }

        if (nearRight && !_fullscreenSidePanelRevealed)
        {
            RightSidePanel.Visibility = Visibility.Visible;
            _fullscreenSidePanelRevealed = true;
            RestartEdgeHideTimer();
        }
        else if (!nearRight && _fullscreenSidePanelRevealed)
        {
            RightSidePanel.Visibility = Visibility.Collapsed;
            _fullscreenSidePanelRevealed = false;
        }
    }

    private void RestartEdgeHideTimer()
    {
        _edgeHideTimer.Stop();
        _edgeHideTimer.Start();
    }

    private void EdgeHideTimer_Tick(object? sender, EventArgs e)
    {
        _edgeHideTimer.Stop();
        if (!Vm.IsFullscreen)
            return;

        var mousePos = Mouse.GetPosition(this);
        var nearBottom = mousePos.Y >= ActualHeight - FullscreenEdgeZone;
        var nearRight = mousePos.X >= ActualWidth - FullscreenEdgeZone;

        if (!nearBottom && _fullscreenToolbarRevealed)
        {
            BottomToolbarGrid.Visibility = Visibility.Collapsed;
            _fullscreenToolbarRevealed = false;
        }

        if (!nearRight && _fullscreenSidePanelRevealed)
        {
            RightSidePanel.Visibility = Visibility.Collapsed;
            _fullscreenSidePanelRevealed = false;
        }
    }

    // V15-01: 5-button mouse browsers have trained everyone that XButton1 = back / XButton2 =
    // forward. Hooking PreviewMouseDown at the window level catches the event before any
    // element captures it (e.g. drag-pan on ZoomPanImage). We gate on HasImage via the command
    // CanExecute; when no image is loaded nothing fires. LeftButton / RightButton / MiddleButton
    // are untouched so drag-pan + the V15-02 context menu coexist.
    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Text entry controls should not be hijacked — rename-in-progress shouldn't eat XButton events.
        if (IsTextEntryElement(Keyboard.FocusedElement)) return;

        switch (e.ChangedButton)
        {
            case MouseButton.XButton1:
                if (Vm.PrevCommand.CanExecute(null))
                    Vm.PrevCommand.Execute(null);
                e.Handled = true;
                break;
            case MouseButton.XButton2:
                if (Vm.NextCommand.CanExecute(null))
                    Vm.NextCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var shortcutKey = GetShortcutKey(e);

        // V20-29: the command palette shortcut toggles even when its TextBox has focus.
        if (Vm.IsCommandShortcut(CommandIds.CommandPalette, shortcutKey, Keyboard.Modifiers))
        {
            ToggleCommandPaletteFocus();
            e.Handled = true;
            return;
        }

        if (shortcutKey != Key.Enter ||
            !Vm.IsCropMode ||
            IsTextEntryElement(Keyboard.FocusedElement) ||
            !Vm.ApplyCropCommand.CanExecute(null))
        {
            return;
        }

        Vm.ApplyCropCommand.Execute(null);
        Keyboard.ClearFocus();
        Focus();
        e.Handled = true;
    }

    private static Key GetShortcutKey(KeyEventArgs e)
        => e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            _ => e.Key
        };

    internal static bool IsTextEntryElement(object? focusedElement)
        => focusedElement is TextBox
            or PasswordBox
            or RichTextBox
            or ComboBox { IsEditable: true };

    private void ToggleCommandPaletteFocus()
    {
        Vm.ShowCommandPalette = !Vm.ShowCommandPalette;
        if (Vm.ShowCommandPalette)
        {
            Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Input,
                () => CommandPaletteInput.Focus());
        }
        else
        {
            Keyboard.ClearFocus();
            Focus();
        }
    }

    private (Key Key, long StartedAt)? _navigationHold;

    // V110-13: a single press of Next or Previous navigates as before; held past 400 ms,
    // the key repeats scrub through thumbnails until it comes up.
    private bool TryScrubHeldNavigationKey(KeyEventArgs e, Key shortcutKey)
    {
        var direction = Vm.IsCommandShortcut(CommandIds.Next, shortcutKey, Keyboard.Modifiers) ? 1
            : Vm.IsCommandShortcut(CommandIds.Previous, shortcutKey, Keyboard.Modifiers) ? -1
            : 0;
        if (direction == 0 || Vm.IsArchiveBook)
            return false;

        if (!e.IsRepeat || _navigationHold is not { } hold || hold.Key != shortcutKey)
        {
            _navigationHold = (shortcutKey, Environment.TickCount64);
            return false;
        }

        var steps = MainViewModel.ScrubStepsFor(Environment.TickCount64 - hold.StartedAt);
        if (steps == 0)
            return false;

        Vm.ScrubBy(direction * steps);
        return true;
    }

    private void Window_KeyUp(object sender, KeyEventArgs e)
    {
        if (_navigationHold is { } hold && hold.Key == GetShortcutKey(e))
            EndNavigationHold();
    }

    private void EndNavigationHold()
    {
        _navigationHold = null;
        _ = Vm.EndScrubAsync();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        var shortcutKey = GetShortcutKey(e);

        // RD-08: Escape aborts an in-progress rubber-band zoom selection.
        if (e.Key == Key.Escape && Canvas.IsZoomSelecting)
        {
            Canvas.CancelZoomSelection();
            e.Handled = true;
            return;
        }

        // Don't steal keys from text entry controls.
        if (IsTextEntryElement(Keyboard.FocusedElement)) return;

        // V15-03: any key while the cheatsheet is open dismisses it and swallows the key so
        // the user doesn't trigger whatever shortcut they pressed by accident.
        if (Vm.ShowCheatsheet && e.Key != Key.OemQuestion)
        {
            Vm.ShowCheatsheet = false;
            e.Handled = true;
            return;
        }

        // V20-29: when the command palette is open but focus is NOT in its TextBox, dismiss
        // on any keypress so stray shortcuts don't fire through the overlay.
        if (Vm.ShowCommandPalette && !IsTextEntryElement(Keyboard.FocusedElement))
        {
            Vm.ShowCommandPalette = false;
            e.Handled = true;
            return;
        }

        // V20-32: in peek mode, Escape closes the window outright — there is no chrome to
        // dismiss and no fullscreen to toggle off, so the natural action is exit. Gated BEFORE
        // the regular Escape handler so the normal-mode behavior (clear overlays, return focus)
        // never fires under peek-mode keys.
        if (Vm.IsPeekMode && e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }

        if (Vm.IsCommandShortcut(CommandIds.CommandPalette, shortcutKey, Keyboard.Modifiers))
        {
            ToggleCommandPaletteFocus();
            e.Handled = true;
            return;
        }

        if (TryScrubHeldNavigationKey(e, shortcutKey))
        {
            e.Handled = true;
            return;
        }

        if (Vm.TryExecuteCommandShortcut(shortcutKey, Keyboard.Modifiers))
        {
            e.Handled = true;
            return;
        }

        if (Canvas.IsZoomed && Keyboard.Modifiers == ModifierKeys.None && !Vm.IsCropMode)
        {
            const double panStep = 40;
            switch (e.Key)
            {
                case Key.Left: Canvas.PanBy(panStep, 0); e.Handled = true; return;
                case Key.Right: Canvas.PanBy(-panStep, 0); e.Handled = true; return;
                case Key.Up: Canvas.PanBy(0, panStep); e.Handled = true; return;
                case Key.Down: Canvas.PanBy(0, -panStep); e.Handled = true; return;
            }
        }

        switch (e.Key)
        {
            case Key.Escape:
                // A-03: Escape closes any active overlay / toast and returns focus to the
                // window shell. Rename-TextBox Escape is handled inside StemEditor_PreviewKeyDown
                // and never reaches here because the TextBox owns focus.
                if (Vm.IsRetouchMode || Vm.HasRetouchStrokes || Vm.HasRetouchSource)
                {
                    _retouchPainting = false;
                    if (Canvas.IsMouseCaptured)
                        Canvas.ReleaseMouseCapture();
                    Vm.CancelRetouchCommand.Execute(null);
                    Keyboard.ClearFocus();
                    Focus();
                    e.Handled = true;
                    break;
                }
                if (Vm.IsRedEyeCorrectionMode || Vm.HasRedEyeCorrectionMarks)
                {
                    _redEyeCorrectionPainting = false;
                    if (Canvas.IsMouseCaptured)
                        Canvas.ReleaseMouseCapture();
                    Vm.CancelRedEyeCorrectionCommand.Execute(null);
                    Keyboard.ClearFocus();
                    Focus();
                    e.Handled = true;
                    break;
                }
                if (Vm.IsExposureBrushMode || Vm.HasExposureBrushStrokes)
                {
                    _exposureBrushPainting = false;
                    if (Canvas.IsMouseCaptured)
                        Canvas.ReleaseMouseCapture();
                    Vm.CancelExposureBrushCommand.Execute(null);
                    Keyboard.ClearFocus();
                    Focus();
                    e.Handled = true;
                    break;
                }
                if (Vm.IsSelectionMode || Vm.HasCanvasSelection)
                {
                    _canvasSelectionStart = null;
                    if (Canvas.IsMouseCaptured)
                        Canvas.ReleaseMouseCapture();
                    Vm.CancelSelectionCommand.Execute(null);
                    Keyboard.ClearFocus();
                    Focus();
                    e.Handled = true;
                    break;
                }
                if (Vm.IsCropMode || Vm.HasCropSelection)
                {
                    _cropSelectionStart = null;
                    if (Canvas.IsMouseCaptured)
                        Canvas.ReleaseMouseCapture();
                    Vm.CancelCropCommand.Execute(null);
                    Keyboard.ClearFocus();
                    Focus();
                    e.Handled = true;
                    break;
                }
                if (Vm.IsSlideshowActive)
                {
                    Vm.StopSlideshow();
                    Keyboard.ClearFocus();
                    Focus();
                    e.Handled = true;
                    break;
                }
                if (Vm.IsGalleryOpen)
                {
                    Vm.CloseGalleryCommand.Execute(null);
                    Keyboard.ClearFocus();
                    Focus();
                    e.Handled = true;
                    break;
                }
                if (Vm.IsCompareMode)
                {
                    Vm.ExitCompareCommand.Execute(null);
                    Keyboard.ClearFocus();
                    Focus();
                    e.Handled = true;
                    break;
                }
                if (Vm.ShowCommandPalette)
                {
                    Vm.ShowCommandPalette = false;
                    Keyboard.ClearFocus();
                    Focus();
                    e.Handled = true;
                    break;
                }
                if (Vm.ShowCheatsheet)
                {
                    Vm.ShowCheatsheet = false;
                }
                if (Vm.IsFullscreen)
                {
                    // Escape also exits fullscreen — standard convention.
                    ToggleFullscreen();
                }
                if (Vm.IsDropTargetActive)
                {
                    Vm.IsDropTargetActive = false;
                    Vm.IsDropAccepted = false;
                }
                if (!string.IsNullOrEmpty(Vm.ToastMessage))
                {
                    Vm.DismissToast();
                }
                Keyboard.ClearFocus();
                Focus();
                e.Handled = true;
                break;
            case Key.OemQuestion:
                // V15-03: ? toggles the cheatsheet. Handling Shift+/ explicitly — OemQuestion
                // is the Shift+/ combo on US layouts; other layouts will need a follow-up.
                Vm.ShowCheatsheet = !Vm.ShowCheatsheet;
                e.Handled = true;
                break;
            case Key.F11:
                ToggleFullscreen();
                e.Handled = true;
                break;
            case Key.O when (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == (ModifierKeys.Control | ModifierKeys.Alt):
                Vm.ExitOverlayModeCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.F when (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control:
                // V20-20: Ctrl+F cycles zoom modes Fit → 1:1 → FitWidth → FitHeight → Fill → Fit.
                SetActiveZoomMode(NextZoomMode());
                e.Handled = true;
                break;
            case Key.O when Vm.IsCompareMode && Keyboard.Modifiers == ModifierKeys.None:
                Vm.ToggleCompareOverlayCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.X when Vm.IsCompareMode && Keyboard.Modifiers == ModifierKeys.None:
                Vm.SwapCompareCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.OemOpenBrackets when Vm.IsCompareMode && Keyboard.Modifiers == ModifierKeys.None:
                Vm.DecreaseCompareOpacityCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.OemCloseBrackets when Vm.IsCompareMode && Keyboard.Modifiers == ModifierKeys.None:
                Vm.IncreaseCompareOpacityCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.C when (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
                && Vm.CopySelectionCommand.CanExecute(null):
                Vm.CopySelectionCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Enter when Vm.IsCropMode && Vm.ApplyCropCommand.CanExecute(null):
                Vm.ApplyCropCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Enter when Vm.IsExposureBrushMode:
                Vm.ApplyExposureBrushCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Enter when Vm.IsRedEyeCorrectionMode:
                Vm.ApplyRedEyeCorrectionCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Enter when Vm.IsRetouchMode:
                Vm.ApplyRetouchCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Enter when Vm.IsGalleryOpen:
                Vm.OpenSelectedGalleryItemCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Left when Vm.IsAnimated && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control:
                Vm.PreviousAnimationFrameCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Right when Vm.IsAnimated && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control:
                Vm.NextAnimationFrameCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Space when Vm.IsAnimated && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control:
                Vm.ToggleAnimationPlaybackCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Back:
                if (Vm.IsArchiveBook) Vm.PrevPageCommand.Execute(null);
                else Vm.PrevCommand.Execute(null);
                e.Handled = true; break;
            case Key.Space:
                if (Vm.IsArchiveBook) Vm.NextPageCommand.Execute(null);
                else Vm.NextCommand.Execute(null);
                e.Handled = true; break;
            case Key.OemPlus:
            case Key.Add:
                ZoomActiveCanvasBy(1.2); e.Handled = true; break;
            case Key.OemMinus:
            case Key.Subtract:
                ZoomActiveCanvasBy(1 / 1.2); e.Handled = true; break;
            case Key.D0:
            case Key.NumPad0:
                ResetActiveCanvas(); e.Handled = true; break;
            case Key.D1:
            case Key.NumPad1:
                OneToOneActiveCanvas(); e.Handled = true; break;
        }
    }

    private void AnimationFrame_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed ||
            sender is not FrameworkElement element ||
            element.DataContext is not AnimationFrameItem item)
        {
            return;
        }

        if (Vm.SetAnimationFrameCommand.CanExecute(item.Index))
            Vm.SetAnimationFrameCommand.Execute(item.Index);

        if (!Vm.TryCreateAnimationFrameDragFile(out var path))
            return;

        var data = new DataObject();
        data.SetData(DataFormats.FileDrop, new[] { path });
        data.SetText(path);
        DragDrop.DoDragDrop(element, data, DragDropEffects.Copy);
        e.Handled = true;
    }

    private void Canvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (Vm.IsRetouchMode)
        {
            HandleRetouchMouseMove(e);
            return;
        }

        if (Vm.IsRedEyeCorrectionMode)
        {
            HandleRedEyeCorrectionMouseMove(e);
            return;
        }

        if (Vm.IsExposureBrushMode)
        {
            HandleExposureBrushMouseMove(e);
            return;
        }

        if (Vm.IsSelectionMode)
        {
            HandleSelectionMouseMove(e);
            return;
        }

        if (Vm.IsCropMode)
        {
            HandleCropMouseMove(e);
            return;
        }

        // RD-07 (HUD hover readout) and inspector mode share a single per-move pixel sample so a
        // mouse-move never does the CopyPixels twice for the same position.
        if (!Vm.ShowMetadataHud && !Vm.IsInspectorMode)
            return;

        var hasSample = TrySampleInspectorPixel(e.GetPosition(Canvas), out var sample);

        if (Vm.ShowMetadataHud)
            Vm.UpdateHoverPixel(hasSample ? sample : null);

        if (!Vm.IsInspectorMode)
            return;

        if (!hasSample)
        {
            if (_inspectorSelectionStart is null)
                Vm.UpdateInspectorSample(null);
            return;
        }

        Vm.UpdateInspectorSample(sample);
        if (_inspectorSelectionStart is { } start)
            Vm.UpdateInspectorSelection(PixelInspectorService.CalculateSelection(start, sample.Coordinate));

        e.Handled = true;
    }

    private void Canvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Vm.IsRetouchMode)
        {
            HandleRetouchMouseDown(e);
            return;
        }

        if (Vm.IsRedEyeCorrectionMode)
        {
            HandleRedEyeCorrectionMouseDown(e);
            return;
        }

        if (Vm.IsExposureBrushMode)
        {
            HandleExposureBrushMouseDown(e);
            return;
        }

        if (Vm.IsSelectionMode)
        {
            HandleSelectionMouseDown(e);
            return;
        }

        if (Vm.IsCropMode)
        {
            HandleCropMouseDown(e);
            return;
        }

        if (!Vm.IsInspectorMode)
        {
            MoveWindowFromPicture(e);
            return;
        }

        if (!TrySampleInspectorPixel(e.GetPosition(Canvas), out var sample))
            return;

        Vm.UpdateInspectorSample(sample);

        if (Vm.AddMeasurePoint(sample.Coordinate))
        {
            e.Handled = true;
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
        {
            _inspectorSelectionStart = sample.Coordinate;
            Vm.UpdateInspectorSelection(PixelInspectorService.CalculateSelection(sample.Coordinate, sample.Coordinate));
            Canvas.CaptureMouse();
        }
        else if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            Vm.CopyInspectorSummaryCommand.Execute(null);
        }

        e.Handled = true;
    }

    private void Canvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_retouchPainting)
        {
            HandleRetouchMouseUp(e);
            return;
        }

        if (_redEyeCorrectionPainting)
        {
            HandleRedEyeCorrectionMouseUp(e);
            return;
        }

        if (_exposureBrushPainting)
        {
            HandleExposureBrushMouseUp(e);
            return;
        }

        if (_canvasSelectionStart is not null)
        {
            HandleSelectionMouseUp(e);
            return;
        }

        if (_cropSelectionStart is not null)
        {
            HandleCropMouseUp(e);
            return;
        }

        if (_inspectorSelectionStart is null)
            return;

        _inspectorSelectionStart = null;
        if (Canvas.IsMouseCaptured)
            Canvas.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void Canvas_MouseLeave(object sender, MouseEventArgs e)
    {
        if (Vm.IsInspectorMode && _inspectorSelectionStart is null)
            Vm.UpdateInspectorSample(null);
        Vm.UpdateHoverPixel(null);
    }

    private void Canvas_LostMouseCapture(object sender, MouseEventArgs e)
        => ResetCanvasPointerStateAfterCaptureLoss();

    internal void ResetCanvasPointerStateAfterCaptureLoss()
    {
        if (_retouchPainting)
            Vm.CancelActiveRetouchStroke();

        _retouchPainting = false;
        _redEyeCorrectionPainting = false;
        _exposureBrushPainting = false;
        _canvasSelectionStart = null;
        _cropSelectionStart = null;
        _inspectorSelectionStart = null;
        Vm.ReleaseSelection(null);
        Vm.ReleaseCrop(null);
    }

    private void HandleRetouchMouseDown(MouseButtonEventArgs e)
    {
        if (!TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate))
            return;

        var pickSource = (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt || !Vm.HasRetouchSource;
        Vm.BeginRetouchStroke(coordinate, pickSource);
        _retouchPainting = !pickSource;
        if (_retouchPainting)
            Canvas.CaptureMouse();
        e.Handled = true;
    }

    private void HandleRetouchMouseMove(MouseEventArgs e)
    {
        if (!_retouchPainting || e.LeftButton != MouseButtonState.Pressed)
            return;

        if (!TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate))
            return;

        Vm.UpdateRetouchStroke(coordinate);
        e.Handled = true;
    }

    private void HandleRetouchMouseUp(MouseButtonEventArgs e)
    {
        if (TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate))
            Vm.EndRetouchStroke(coordinate);

        _retouchPainting = false;
        if (Canvas.IsMouseCaptured)
            Canvas.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void HandleRedEyeCorrectionMouseDown(MouseButtonEventArgs e)
    {
        if (!TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate))
            return;

        _redEyeCorrectionPainting = true;
        Vm.AddRedEyeCorrectionMark(coordinate);
        Canvas.CaptureMouse();
        e.Handled = true;
    }

    private void HandleRedEyeCorrectionMouseMove(MouseEventArgs e)
    {
        if (!_redEyeCorrectionPainting || e.LeftButton != MouseButtonState.Pressed)
            return;

        if (!TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate))
            return;

        Vm.AddRedEyeCorrectionMark(coordinate);
        e.Handled = true;
    }

    private void HandleRedEyeCorrectionMouseUp(MouseButtonEventArgs e)
    {
        if (TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate))
            Vm.AddRedEyeCorrectionMark(coordinate);

        _redEyeCorrectionPainting = false;
        if (Canvas.IsMouseCaptured)
            Canvas.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void HandleExposureBrushMouseDown(MouseButtonEventArgs e)
    {
        if (!TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate))
            return;

        _exposureBrushPainting = true;
        Vm.AddExposureBrushStroke(coordinate);
        Canvas.CaptureMouse();
        e.Handled = true;
    }

    private void HandleExposureBrushMouseMove(MouseEventArgs e)
    {
        if (!_exposureBrushPainting || e.LeftButton != MouseButtonState.Pressed)
            return;

        if (!TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate))
            return;

        Vm.AddExposureBrushStroke(coordinate);
        e.Handled = true;
    }

    private void HandleExposureBrushMouseUp(MouseButtonEventArgs e)
    {
        if (TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate))
            Vm.AddExposureBrushStroke(coordinate);

        _exposureBrushPainting = false;
        if (Canvas.IsMouseCaptured)
            Canvas.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void HandleSelectionMouseDown(MouseButtonEventArgs e)
    {
        if (!TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate))
            return;

        Keyboard.ClearFocus();
        Focus();
        _canvasSelectionStart = coordinate;
        Vm.PressSelection(coordinate);
        Canvas.CaptureMouse();
        e.Handled = true;
    }

    private void HandleSelectionMouseMove(MouseEventArgs e)
    {
        if (_canvasSelectionStart is null)
            return;

        if (!TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate))
            return;

        Vm.DragSelection(coordinate);
        e.Handled = true;
    }

    private void HandleSelectionMouseUp(MouseButtonEventArgs e)
    {
        Vm.ReleaseSelection(TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate) ? coordinate : null);
        _canvasSelectionStart = null;
        if (Canvas.IsMouseCaptured)
            Canvas.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void HandleCropMouseDown(MouseButtonEventArgs e)
    {
        if (!TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate))
            return;

        Keyboard.ClearFocus();
        Focus();
        _cropSelectionStart = coordinate;
        Vm.PressCrop(coordinate);
        Canvas.CaptureMouse();
        e.Handled = true;
    }

    private void HandleCropMouseMove(MouseEventArgs e)
    {
        if (_cropSelectionStart is null)
            return;

        if (!TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate))
            return;

        Vm.DragCrop(coordinate);
        e.Handled = true;
    }

    private void HandleCropMouseUp(MouseButtonEventArgs e)
    {
        Vm.ReleaseCrop(TryMapCanvasPointToPixel(e.GetPosition(Canvas), out var coordinate) ? coordinate : null);
        _cropSelectionStart = null;
        if (Canvas.IsMouseCaptured)
            Canvas.ReleaseMouseCapture();
        e.Handled = true;
    }

    private bool TryMapCanvasPointToPixel(Point viewportPoint, out PixelCoordinate coordinate)
    {
        coordinate = default;

        if (Vm.CurrentImage is not BitmapSource bitmap)
            return false;

        var matrix = Canvas.GetImageToViewportMatrix();
        return PixelInspectorService.TryMapViewportPointToPixel(
            matrix,
            viewportPoint,
            bitmap.PixelWidth,
            bitmap.PixelHeight,
            out coordinate);
    }

    private bool TrySampleInspectorPixel(Point viewportPoint, out PixelSample sample)
    {
        sample = default!;

        // Tile-backed (gigapixel) images expose only a 1x1 placeholder as CurrentImage; sampling it
        // would report the placeholder's single value for every position, so treat it as no sample.
        if (Vm.IsTilePyramidActive ||
            Vm.CurrentImage is not BitmapSource bitmap ||
            !TryMapCanvasPointToPixel(viewportPoint, out var coordinate))
            return false;

        sample = PixelInspectorService.SamplePixel(bitmap, coordinate);
        return true;
    }

    // Enter in a crop or selection number field applies the number, as Tab does.
    private void RegionField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box)
            return;

        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        e.Handled = true;
    }

    private void StemEditor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                Vm.CommitRenameCommand.Execute(null);
                Keyboard.ClearFocus();
                Focus();
                e.Handled = true;
                break;
            case Key.Escape:
                Vm.CancelRenameCommand.Execute(null);
                Keyboard.ClearFocus();
                Focus();
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// A-04: Raise UIA TextPatternOnTextSelectionChanged so the Windows Magnifier
    /// tracks the caret position when "Follow the text insertion point" is active.
    /// WPF's TextBoxAutomationPeer raises this internally, but an explicit raise
    /// ensures the event fires on every caret move including mouse clicks and
    /// programmatic selection changes.
    /// </summary>
    private void StemEditor_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb)
        {
            var peer = UIElementAutomationPeer.FromElement(tb)
                       ?? UIElementAutomationPeer.CreatePeerForElement(tb);
            peer?.RaiseAutomationEvent(AutomationEvents.TextPatternOnTextSelectionChanged);
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        var accepted = GetDroppedPath(e) is not null;
        Vm.IsDropTargetActive = true;
        Vm.IsDropAccepted = accepted;
        e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_DragEnter(object sender, DragEventArgs e)
    {
        var accepted = GetDroppedPath(e) is not null;
        Vm.IsDropTargetActive = true;
        Vm.IsDropAccepted = accepted;
        e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        Vm.IsDropTargetActive = false;
        ClearDragPathVerdict();
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        Vm.IsDropTargetActive = false;
        ClearDragPathVerdict();
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var paths = (string[]?)e.Data.GetData(DataFormats.FileDrop);
        var request = ResolveDropOpenRequest(paths);
        if (!request.IsAccepted) return;

        if (request.Kind == DropOpenKind.Folder)
        {
            e.Handled = true;
            Vm.BrowseFolderCommand.Execute(request.FirstPath);
            return;
        }

        if (request.Kind == DropOpenKind.FileList)
            Vm.OpenFileList(request.Paths);
        else
            Vm.BeginOpenFile(request.FirstPath!);

        e.Handled = true;
    }

    private string? GetDroppedPath(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return null;
        var paths = (string[]?)e.Data.GetData(DataFormats.FileDrop);
        if (paths is null || paths.Length == 0) return null;
        var key = string.Join('\u001f', paths);
        if (string.Equals(_dragPathVerdictKey, key, StringComparison.Ordinal))
            return _dragPathVerdict;

        var verdict = ResolveDropOpenRequest(paths).FirstPath;

        _dragPathVerdictKey = key;
        _dragPathVerdict = verdict;
        return verdict;
    }

    private void ClearDragPathVerdict()
    {
        _dragPathVerdictKey = null;
        _dragPathVerdict = null;
    }

    private static string? GetDroppedFilePath(string path)
    {
        if (!File.Exists(path)) return null;
        var ext = Path.GetExtension(path);
        return Services.DirectoryNavigator.SupportedExtensions.Contains(ext) ? path : null;
    }

    internal static DropOpenRequest ResolveDropOpenRequest(IReadOnlyList<string>? paths)
    {
        if (paths is null || paths.Count == 0)
            return DropOpenRequest.None;

        var first = paths[0];
        if (Directory.Exists(first))
            return new DropOpenRequest(DropOpenKind.Folder, [first]);

        var supportedFiles = paths
            .Select(GetDroppedFilePath)
            .Where(path => path is not null)
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return supportedFiles.Length switch
        {
            0 => DropOpenRequest.None,
            1 => new DropOpenRequest(DropOpenKind.SingleFile, supportedFiles),
            _ => new DropOpenRequest(DropOpenKind.FileList, supportedFiles)
        };
    }

    // ---- V20-29: Command palette event handlers ----

    private void CommandPalette_DimmerClick(object sender, MouseButtonEventArgs e)
    {
        Vm.ShowCommandPalette = false;
    }

    private void CommandPaletteInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Up:
                if (Vm.SelectedCommandPaletteIndex > 0)
                    Vm.SelectedCommandPaletteIndex--;
                ScrollCommandPaletteIntoView();
                e.Handled = true;
                break;
            case Key.Down:
                if (Vm.SelectedCommandPaletteIndex < Vm.FilteredCommandPaletteItems.Count - 1)
                    Vm.SelectedCommandPaletteIndex++;
                ScrollCommandPaletteIntoView();
                e.Handled = true;
                break;
            case Key.Enter:
                Vm.ExecuteSelectedPaletteCommand();
                Keyboard.ClearFocus();
                Focus();
                e.Handled = true;
                break;
            case Key.Escape:
                Vm.ShowCommandPalette = false;
                Keyboard.ClearFocus();
                Focus();
                e.Handled = true;
                break;
        }
    }

    private void CommandPaletteList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        Vm.ExecuteSelectedPaletteCommand();
        Keyboard.ClearFocus();
        Focus();
    }

    private void ScrollCommandPaletteIntoView()
    {
        if (Vm.SelectedCommandPaletteIndex >= 0 && Vm.SelectedCommandPaletteIndex < Vm.FilteredCommandPaletteItems.Count)
        {
            CommandPaletteList.ScrollIntoView(Vm.FilteredCommandPaletteItems[Vm.SelectedCommandPaletteIndex]);
        }
    }

    private void ChannelChip_Click(object sender, MouseButtonEventArgs e)
    {
        if (Vm.CycleChannelModeCommand.CanExecute(null))
            Vm.CycleChannelModeCommand.Execute(null);
        e.Handled = true;
    }

    // V30-33: slideshow chip interactions — hover pauses the timer, click toggles pause.
    private void SlideshowChip_MouseEnter(object sender, MouseEventArgs e)
    {
        Vm.SlideshowHoverPause();
    }

    private void SlideshowChip_MouseLeave(object sender, MouseEventArgs e)
    {
        Vm.SlideshowHoverResume();
    }

    private void SlideshowChip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Vm.PauseResumeSlideshow();
        e.Handled = true;
    }

    private void MotionVideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        Vm.StopMotionVideoCommand.Execute(null);
    }
}
