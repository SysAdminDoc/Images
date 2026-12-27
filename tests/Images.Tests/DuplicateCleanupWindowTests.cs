using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using ImageMagick;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

/// <summary>Builds the window without showing it. Only its state is checked.</summary>
[Collection("WpfSmoke")]
public sealed class DuplicateCleanupWindowTests
{
    [Fact]
    public void ChangingTheRules_SavesThemPicksAnotherFileAndUpdatesTheReview()
    {
        using var temp = TestDirectory.Create();
        var photos = WriteCopies(temp, "a.png", "b.png");
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var service = new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine"));
        var findings = service.Scan([photos], [Path.Combine(photos, "b")]).Findings;

        WindowThread.Run(() =>
        {
            var window = new DuplicateCleanupWindow(new RecoveryCenterService(() => temp.Path), settings, service);
            try
            {
                window.ShowFindings(findings);
                var rules = window.RulesList.Items.Cast<ViewModels.DuplicateKeepRuleRow>().ToArray();
                Assert.Equal(DuplicateKeepRules.Default, rules.Select(row => row.ToRule()));
                Assert.Equal("b.png", window.PrimaryNameText.Text);
                Assert.Equal(1, ReviewCount(window, Strings.DuplicateCleanupRuleFolder));
                Assert.Equal(Visibility.Visible, window.DetailPanel.Visibility);

                window.RulesButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Equal(Visibility.Visible, window.RulesPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, window.DetailPanel.Visibility);

                rules[0].IsEnabled = false;
                window.MoveRule(1, -1);

                Assert.Equal("a.png", window.PrimaryNameText.Text);
                Assert.Equal(1, ReviewCount(window, Strings.DuplicateCleanupRuleName));
                Assert.Equal(Strings.Format(nameof(Strings.DuplicateCleanupReviewQuarantineFormat), 1, ""), window.QuarantinePlanText.Text);
                var saved = DuplicateKeepRules.Load(settings);
                Assert.Equal(DuplicateKeepRuleKind.FileSize, saved[0].Kind);
                Assert.Equal(new DuplicateKeepRule(DuplicateKeepRuleKind.Folder, DuplicateKeepRules.Reference, IsEnabled: false), saved[1]);
                Assert.Equal(2, Directory.GetFiles(photos, "*.png", SearchOption.AllDirectories).Length);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // V140-280: Narrator reads the two previews and the quarantine button by the names bound in XAML.
    [Fact]
    public void PreviewsAndTheQuarantineButton_HaveNamesForNarrator()
    {
        using var temp = TestDirectory.Create();
        var photos = WriteCopies(temp, "a.png", "b.png");
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var service = new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine"));
        var findings = service.Scan([photos], [Path.Combine(photos, "b")]).Findings;

        WindowThread.Run(() =>
        {
            var window = new DuplicateCleanupWindow(new RecoveryCenterService(() => temp.Path), settings, service);
            try
            {
                window.ShowFindings(findings);
                // The names point at text declared later in the XAML; WPF links them once the
                // dispatcher runs, as it does in a shown window.
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);

                Assert.Equal("b.png", System.Windows.Automation.AutomationProperties.GetName(window.PrimaryPreview));
                Assert.Equal(window.SecondaryNameText.Text, System.Windows.Automation.AutomationProperties.GetName(window.SecondaryPreview));
                Assert.False(string.IsNullOrEmpty(window.SecondaryNameText.Text));
                Assert.Equal(window.QuarantinePlanText.Text, System.Windows.Automation.AutomationProperties.GetName(window.QuarantinePlanButton));
                Assert.False(string.IsNullOrEmpty(window.QuarantinePlanText.Text));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ExtraHoldingMetadata_StartsUntickedAndSaysWhy()
    {
        using var temp = TestDirectory.Create();
        var photos = WriteCopies(temp, "a.png", "b.png", "c.png");
        File.WriteAllText(
            Path.Combine(photos, "c", "c.png.xmp"),
            """<x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"><rdf:Description xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmp:Label="Red" /></rdf:RDF></x:xmpmeta>""");
        var service = new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine"));
        var findings = service.Scan([photos]).Findings;

        WindowThread.Run(() =>
        {
            var window = new DuplicateCleanupWindow(
                new RecoveryCenterService(() => temp.Path),
                new SettingsService(Path.Combine(temp.Path, "settings.db")),
                service);
            try
            {
                window.ShowFindings(findings);

                Assert.Equal("b.png", Assert.Single(window.SelectedRemovals()).Remove.FileName);
                var held = window.ExtrasList.Items.Cast<ViewModels.DuplicateExtraRow>().Single(row => row.FileName == "c.png");
                Assert.False(held.IsSelected);
                Assert.Contains("Label", held.Detail, StringComparison.Ordinal);

                held.IsSelected = true;
                Assert.Contains(window.SelectedRemovals(), removal => removal.Remove.FileName == "c.png" && removal.LossAccepted);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void QuarantineAndUndo_AreOneStepEach()
    {
        using var temp = TestDirectory.Create();
        var photos = WriteCopies(temp, "a.png", "b.png", "c.png");
        var service = new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine"));
        var findings = service.Scan([photos]).Findings;

        WindowThread.Run(() =>
        {
            var window = new DuplicateCleanupWindow(
                new RecoveryCenterService(() => temp.Path),
                new SettingsService(Path.Combine(temp.Path, "settings.db")),
                service);
            try
            {
                window.ShowFindings(findings);
                Assert.Equal(Visibility.Collapsed, window.UndoCleanupButton.Visibility);

                Wait(() => window.QuarantineAsync(window.SelectedRemovals()));

                Assert.Single(Directory.GetFiles(photos, "*.png", SearchOption.AllDirectories));
                Assert.Empty(window.FindingsList.Items);
                Assert.Equal(Visibility.Visible, window.UndoCleanupButton.Visibility);

                Wait(window.UndoCleanupAsync);

                Assert.Equal(3, Directory.GetFiles(photos, "*.png", SearchOption.AllDirectories).Length);
                Assert.Equal(Visibility.Collapsed, window.UndoCleanupButton.Visibility);
                Assert.Contains("2 files", window.StatusText.Text, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static int ReviewCount(DuplicateCleanupWindow window, string rule)
        => window.ReviewList.Items.Cast<string>()
            .Where(line => line.StartsWith(rule + ": ", StringComparison.Ordinal))
            .Select(line => int.Parse(line[(rule.Length + 2)..].Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture))
            .Single();

    /// <summary>One picture, copied into a folder of its own for each name.</summary>
    private static string WriteCopies(TestDirectory temp, params string[] names)
    {
        var photos = Path.Combine(temp.Path, "photos");
        foreach (var name in names)
        {
            var folder = Directory.CreateDirectory(Path.Combine(photos, Path.GetFileNameWithoutExtension(name))).FullName;
            using var image = new MagickImage(MagickColors.Teal, 16, 16) { Format = MagickFormat.Png };
            image.Settings.SetDefine(MagickFormat.Png, "exclude-chunks", "date,time");
            image.Write(Path.Combine(folder, name));
        }

        return photos;
    }

    /// <summary>Runs window work to its end while this thread keeps handling its messages.</summary>
    private static void Wait(Func<Task> work)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var task = work();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }
}
