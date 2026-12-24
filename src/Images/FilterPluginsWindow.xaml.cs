using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Images.Localization;
using Images.Services;
using Microsoft.Win32;

namespace Images;

public sealed record FilterPluginRow(FilterPlugin Plugin, string Title, string Category, string Status);

/// <summary>
/// V70-03: lists the 8BF filters in a chosen folder and applies one to the open picture. The
/// filter runs in Images.FilterHost.exe with its own dialog over this window; Cancel ends it.
/// </summary>
public partial class FilterPluginsWindow : Window
{
    private readonly Func<FilterPlugin, IntPtr, CancellationToken, Task<FilterRunResult>> _apply;
    private CancellationTokenSource? _running;
    private int _listGeneration;

    /// <param name="apply">Runs the filter on the open picture and adds the result to its edit stack.</param>
    internal FilterPluginsWindow(Func<FilterPlugin, IntPtr, CancellationToken, Task<FilterRunResult>> apply)
    {
        _apply = apply;
        InitializeComponent();
        SourceInitialized += (_, _) => WindowChrome.ApplyDarkCaption(new WindowInteropHelper(this).Handle);
        Loaded += async (_, _) => await LoadFolderAsync(SettingsService.Instance.GetString(Keys.FilterPluginFolder));
        Closing += (_, _) => _running?.Cancel();
    }

    internal async Task LoadFolderAsync(string? folder)
    {
        var generation = ++_listGeneration;
        FilterList.ItemsSource = null;
        ApplyButton.IsEnabled = false;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            FolderBox.Text = "";
            StatusText.Text = Strings.FilterPluginsNoFolder;
            return;
        }

        FolderBox.Text = folder;
        StatusText.Text = Strings.FilterPluginsLooking;
        var filters = await Task.Run(() => FilterPluginService.List(folder));
        if (generation != _listGeneration)
            return;

        FilterList.ItemsSource = filters
            .Select(filter => new FilterPluginRow(filter, filter.Title, filter.Category, filter.Supported ? Strings.FilterPluginsReady : filter.Reason ?? ""))
            .ToList();
        var ready = filters.Count(filter => filter.Supported);
        StatusText.Text = filters.Count == 0
            ? Strings.FilterPluginsNoneFound
            : Strings.Format(nameof(Strings.FilterPluginsFoundFormat), ready, filters.Count - ready);
    }

    private async void ChooseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = Strings.FilterPluginsChooseFolderTitle };
        if (Directory.Exists(FolderBox.Text))
            dialog.InitialDirectory = FolderBox.Text;
        if (dialog.ShowDialog(this) != true)
            return;
        SettingsService.Instance.SetString(Keys.FilterPluginFolder, dialog.FolderName);
        await LoadFolderAsync(dialog.FolderName);
    }

    private void FilterList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => ApplyButton.IsEnabled = _running is null && FilterList.SelectedItem is FilterPluginRow { Plugin.Supported: true };

    private void FilterList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ApplyButton.IsEnabled)
            ApplyButton_Click(sender, e);
    }

    private async void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if (FilterList.SelectedItem is not FilterPluginRow { Plugin: { Supported: true } filter } || _running is not null)
            return;

        _running = new CancellationTokenSource();
        SetBusy(true);
        StatusText.Text = Strings.Format(nameof(Strings.FilterPluginsRunningFormat), filter.Title);
        try
        {
            var result = await _apply(filter, new WindowInteropHelper(this).Handle, _running.Token);
            StatusText.Text = result.Status switch
            {
                FilterRunStatus.Applied => Strings.Format(nameof(Strings.FilterPluginsAppliedFormat), filter.Title),
                FilterRunStatus.Canceled => Strings.FilterPluginsCanceled,
                FilterRunStatus.NoHost => Strings.Format(nameof(Strings.FilterPluginsNoHostFormat), FilterPluginService.HostFileName),
                _ => Strings.Format(nameof(Strings.FilterPluginsFailedFormat), filter.Title, result.Message ?? "")
            };
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Strings.FilterPluginsCanceled;
        }
        finally
        {
            _running.Dispose();
            _running = null;
            if (IsLoaded)
                SetBusy(false);
        }
    }

    // Cancel ends a running filter; with nothing running it closes the window.
    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running is not null)
            _running.Cancel();
        else
            Close();
    }

    private void SetBusy(bool busy)
    {
        ChooseFolderButton.IsEnabled = !busy;
        FilterList.IsEnabled = !busy;
        ApplyButton.IsEnabled = !busy && FilterList.SelectedItem is FilterPluginRow { Plugin.Supported: true };
    }
}
