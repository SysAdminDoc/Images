using System.IO;
using System.Windows;
using System.Windows.Interop;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Images;

/// <summary>
/// V30-24: scans one page from a TWAIN source, saves it as a PNG in the chosen folder and opens
/// it in the viewer. With no TWAIN data source manager installed the window says so instead.
/// </summary>
public partial class ScanWindow : Window
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(ScanWindow));
    private readonly Action<string> _open;
    private CancellationTokenSource? _scan;

    /// <param name="open">Shows a saved scan in the viewer.</param>
    internal ScanWindow(Action<string> open)
    {
        _open = open;
        InitializeComponent();
        FolderBox.Text = DefaultFolder;
        SourceInitialized += (_, _) => WindowChrome.ApplyDarkCaption(new WindowInteropHelper(this).Handle);
        Loaded += async (_, _) => await LoadSourcesAsync();
        Closing += (_, _) => _scan?.Cancel();
    }

    internal static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Scans");

    private async Task LoadSourcesAsync()
    {
        if (!ScanService.ScannerSoftwareInstalled)
        {
            StatusText.Text = Strings.ScanNoScannerSoftware;
            return;
        }

        StatusText.Text = Strings.ScanLookingForScanners;
        var sources = await Task.Run(ScanService.ListSources);
        SourceCombo.ItemsSource = sources;
        if (sources.Count == 0)
        {
            StatusText.Text = Strings.ScanNoScanners;
            return;
        }

        SourceCombo.SelectedIndex = 0;
        SourceCombo.IsEnabled = true;
        ScanButton.IsEnabled = true;
        StatusText.Text = Strings.Format(nameof(Strings.ScanReadyFormat), sources.Count, sources.Count == 1 ? "" : "s");
    }

    private void ChangeFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = Strings.ScanChooseFolderTitle, InitialDirectory = FolderBox.Text };
        if (dialog.ShowDialog(this) == true)
            FolderBox.Text = dialog.FolderName;
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (SourceCombo.SelectedItem is not ScanSource source || _scan is not null)
            return;

        SetBusy(true);
        StatusText.Text = Strings.Format(nameof(Strings.ScanScanningFormat), source.Name);
        _scan = new CancellationTokenSource();
        try
        {
            var owner = new WindowInteropHelper(this).Handle;
            var result = await ScanService.ScanAsync(source.Name, ShowDriverUiCheckBox.IsChecked == true, owner, _scan.Token);
            switch (result.Status)
            {
                case ScanStatus.Scanned:
                    var folder = FolderBox.Text;
                    var path = await Task.Run(() => ScanService.Save(result.Image!, folder, DateTime.Now));
                    _open(path);
                    Close();
                    return;
                case ScanStatus.Canceled:
                    StatusText.Text = Strings.ScanCanceled;
                    break;
                case ScanStatus.NoScannerSoftware:
                    StatusText.Text = Strings.ScanNoScannerSoftware;
                    break;
                case ScanStatus.NoSources:
                    StatusText.Text = Strings.ScanNoScanners;
                    break;
                default:
                    StatusText.Text = Strings.Format(nameof(Strings.ScanFailedFormat), result.Message ?? "");
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Strings.ScanCanceled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ImageMagick.MagickException
            or ArgumentException or NotSupportedException or InvalidDataException)
        {
            // An empty or malformed folder name lands here too, and so does a page the driver
            // handed over in a shape the reader refuses.
            Log.LogWarning(ex, "Saving the scan failed");
            StatusText.Text = Strings.Format(nameof(Strings.ScanFailedFormat), ex.Message);
        }
        finally
        {
            _scan?.Dispose();
            _scan = null;
            if (IsLoaded)
                SetBusy(false);
        }
    }

    // Cancel stops a running scan; with nothing running it closes the window.
    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_scan is not null)
            _scan.Cancel();
        else
            Close();
    }

    private void SetBusy(bool busy)
    {
        ScanButton.IsEnabled = !busy;
        SourceCombo.IsEnabled = !busy;
        ChangeFolderButton.IsEnabled = !busy;
        ShowDriverUiCheckBox.IsEnabled = !busy;
    }
}
