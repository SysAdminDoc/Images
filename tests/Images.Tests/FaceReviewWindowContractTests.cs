using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using Images.Services;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class FaceReviewWindowContractTests
{
    [Fact]
    public void Xaml_ExposesVisualReviewAndDisabledWriteGateControls()
    {
        var path = Path.Combine(RepositoryRoot(), "src", "Images", "FaceReviewWindow.xaml");
        var document = XDocument.Load(path);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var names = document.Descendants()
            .Select(element => element.Attribute(x + "Name")?.Value)
            .Where(name => name is not null)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("FaceList", names);
        Assert.Contains("PreviewPanel", names);
        Assert.Contains("NameBox", names);
        Assert.Contains("MergeButton", names);
        Assert.Contains("CancelButton", names);
        Assert.Contains(document.Descendants(), element =>
            element.Name.LocalName == "ItemsControl" &&
            element.Attribute("ItemsSource")?.Value == "{Binding Overlays}");
        Assert.Contains(document.Descendants(), element =>
            element.Name.LocalName == "Button" &&
            element.Attribute(x + "Name")?.Value == "MergeButton");
        Assert.Contains(document.Descendants(), element =>
            element.Name.LocalName == "Button" &&
            element.Attribute(x + "Name")?.Value == "CancelButton" &&
            element.Attribute("AutomationProperties.Name")?.Value == "{loc:Loc Cancel}");
    }

    [Fact]
    public void ItemViewModel_TracksReviewDecisionNameAndNeverCarriesEmbedding()
    {
        var candidate = new FaceReviewCandidate(
            new FaceReviewKey("photo.jpg", 0),
            new FaceDetection(10, 10, 40, 40, 0.9, []),
            FaceEmbeddingQuality.Accepted,
            null,
            2);
        var item = new Images.FaceReviewItemViewModel(candidate)
        {
            Decision = FaceReviewDecision.Accepted,
            Name = "Ada",
        };

        var review = item.ToReview();

        Assert.Equal(FaceReviewDecision.Accepted, review.Decision);
        Assert.Equal("Ada", review.Name);
        Assert.Contains("2", item.ClusterLabel, StringComparison.Ordinal);
        Assert.DoesNotContain(
            item.GetType().GetProperties(),
            property => property.Name.Contains("Vector", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Close_CancelsInFlightAnalysisWithoutPublishingPartialResults()
    {
        WindowThread.Run(async () =>
        {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var window = new Images.FaceReviewWindow(
                currentPath: null,
                folderPaths: [],
                analyze: (_, cancellationToken) =>
                {
                    started.TrySetResult(true);
                    using var registration = cancellationToken.Register(() => canceled.TrySetResult(true));
                    canceled.Task.GetAwaiter().GetResult();
                    cancellationToken.ThrowIfCancellationRequested();
                    return new FaceReviewAnalysis([], []);
                },
                merge: null);
            try
            {
                var analysisTask = window.AnalyzeAsync(["photo.jpg"]);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

                window.Close();
                await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await analysisTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Empty(window.Items);
            }
            finally
            {
                if (window.IsVisible)
                    window.Close();
            }
        });
    }

    [Fact]
    public void DecisionColours_ComeFromTheTheme_AndFollowALiveSwitch()
    {
        using var temp = TestDirectory.Create();
        var photo = Path.Combine(temp.Path, "photo.png");
        WritePng(photo, 200, 100);

        WindowThread.Run(async () =>
        {
            var window = new Images.FaceReviewWindow(
                currentPath: null,
                folderPaths: [],
                analyze: (_, _) => new FaceReviewAnalysis([Candidate(photo, 0, 10), Candidate(photo, 1, 110)], []),
                merge: null);
            try
            {
                await window.AnalyzeAsync([photo]);
                WindowThread.Arrange(window);

                var yellow = window.FindResource("YellowBrush");
                Assert.Same(yellow, DecisionBar(window, 0).Background);
                var overlays = OverlayBorders(window);
                Assert.Equal(2, overlays.Count);
                Assert.Same(yellow, overlays[0].BorderBrush);
                Assert.Same(window.FindResource("BrushTintAccentBrush"), overlays[0].Background);
                Assert.Equal(Colors.Transparent, ((SolidColorBrush)overlays[1].Background).Color);

                window.Items[0].Decision = FaceReviewDecision.Accepted;
                window.Items[1].Decision = FaceReviewDecision.Rejected;
                WindowThread.Arrange(window);
                Assert.Same(window.FindResource("GreenBrush"), DecisionBar(window, 0).Background);
                Assert.Same(window.FindResource("RedBrush"), DecisionBar(window, 1).Background);
                Assert.Same(window.FindResource("GreenBrush"), OverlayBorders(window)[0].BorderBrush);
                Assert.Same(window.FindResource("RedBrush"), OverlayBorders(window)[1].BorderBrush);

                // A theme switch swaps the dictionaries; what is on screen picks up the new brushes.
                var green = new SolidColorBrush(Color.FromRgb(0x12, 0x34, 0x56));
                window.Resources.MergedDictionaries.Add(new ResourceDictionary { ["GreenBrush"] = green });
                WindowThread.Arrange(window);
                Assert.Same(green, DecisionBar(window, 0).Background);
                Assert.Same(green, OverlayBorders(window)[0].BorderBrush);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static FaceReviewCandidate Candidate(string path, int index, double x)
        => new(new FaceReviewKey(path, index), new FaceDetection(x, 20, 60, 60, 0.9, []), FaceEmbeddingQuality.Accepted, null, 1);

    private static Border DecisionBar(Images.FaceReviewWindow window, int index)
    {
        var list = (ListBox)window.FindName("FaceList");
        var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(index);
        return WindowThread.Descendants<Border>(item).Single(border => Grid.GetColumn(border) == 2);
    }

    private static List<Border> OverlayBorders(Images.FaceReviewWindow window)
    {
        var overlays = WindowThread.Descendants<ItemsControl>((DependencyObject)window.Content)
            .Single(control => ReferenceEquals(control.ItemsSource, window.Overlays));
        return Enumerable.Range(0, overlays.Items.Count)
            .Select(index => WindowThread.Descendants<Border>(overlays.ItemContainerGenerator.ContainerFromIndex(index)).First())
            .ToList();
    }

    private static void WritePng(string path, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)0x90);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Images.sln")))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root.");
    }
}
