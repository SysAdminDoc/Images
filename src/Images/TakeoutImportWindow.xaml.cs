using System.Globalization;
using System.IO;
using System.Windows;
using Images.Localization;
using Images.Services;

namespace Images;

/// <summary>
/// V140-191: shows what a Google Takeout export holds for each photo before anything is written.
/// Closing with Import returns true; the Import Inbox does the writing so it can offer Undo.
/// </summary>
public partial class TakeoutImportWindow : Window
{
    public TakeoutImportWindow(TakeoutPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        InitializeComponent();
        Plan = plan;
        Rows = plan.Rows.Select(row => new TakeoutPreviewRow(row)).ToList();
        PreviewList.ItemsSource = Rows;
        SubtitleText.Text = Strings.Format("TakeoutImportSubtitleFormat", plan.Root);
        var missing = plan.Rows.Count(row => row.Status == TakeoutRowStatus.PhotoMissing);
        StatusText.Text = Strings.Format("TakeoutSummaryFormat", plan.ReadyCount, missing);
        ImportButton.IsEnabled = plan.ReadyCount > 0;
    }

    internal TakeoutPlan Plan { get; }

    internal IReadOnlyList<TakeoutPreviewRow> Rows { get; }

    private void ImportButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}

internal sealed class TakeoutPreviewRow(TakeoutRow row)
{
    public string Photo { get; } = Path.GetFileName(row.PhotoPath ?? row.JsonPath);

    public string Taken { get; } = row.Taken?.ToString("g", CultureInfo.CurrentCulture) ?? "";

    public string Place { get; } = row.Place ?? "";

    public string Description { get; } = row.Description ?? "";

    public string Note { get; } = row.Status switch
    {
        TakeoutRowStatus.Ready => row.People.Count > 0
            ? Strings.Format("TakeoutNotePeopleFormat", string.Join(", ", row.People))
            : Strings.Get("TakeoutNoteReady"),
        TakeoutRowStatus.NothingToImport => Strings.Get("TakeoutNoteNothing"),
        TakeoutRowStatus.PhotoMissing => Strings.Get("TakeoutNotePhotoMissing"),
        _ => Strings.Get("TakeoutNoteUnreadable"),
    };
}
