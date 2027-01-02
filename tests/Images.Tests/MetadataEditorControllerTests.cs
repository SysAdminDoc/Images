using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Threading;
using System.Xml.Linq;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

public sealed class MetadataEditorControllerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public void ApplyToFolder_WritesOffTheUiThread_AndItsUndoPutsEveryFileBack()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var paths = MetadataWriteServiceTests.MixedPhotos(photos, 10);
        var before = paths.ToDictionary(path => path, File.ReadAllBytes);
        RunOnSta(() =>
        {
            var uiThread = Environment.CurrentManagedThreadId;
            var writeThreads = new List<int>();
            var backup = JpegMetadataRewriteTests.Backup(temp.Path);
            var writer = new MetadataWriteService(
                new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")),
                path =>
                {
                    lock (writeThreads)
                        writeThreads.Add(Environment.CurrentManagedThreadId);
                    return backup(path);
                });
            var toasts = new List<(string Message, Action? Undo)>();
            var calls = new List<string>();
            var controller = new MetadataEditorController(
                new MetadataTemplateService(Path.Combine(temp.Path, "metadata-templates.json")),
                writer,
                () => paths[0],
                () => paths,
                (message, undo) => toasts.Add((message, undo)),
                written => calls.Add($"before {written.Count}"),
                written => calls.Add($"after {written.Count}"));
            controller.TemplateName = "Studio";
            Row(controller, MetadataField.Creator).Value = "Ana Lima";
            Row(controller, MetadataField.Copyright).Value = "© 2026 Ana Lima";

            controller.ApplyTemplateToFolderCommand.Execute(null);
            Assert.True(controller.IsWriting);
            PumpUntil(() => toasts.Count == 1);

            Assert.Equal(Strings.FormatPlural("MetadataTemplateAppliedFormat", 10, "Studio", 10), toasts[0].Message);
            Assert.False(controller.IsWriting);
            Assert.Equal(["before 10", "after 10"], calls);
            Assert.All(paths, path => Assert.Equal("Ana Lima", MetadataWriteService.Read(path)[MetadataField.Creator]));
            // Only files that already existed are copied first; a new sidecar has nothing to copy.
            Assert.NotEmpty(writeThreads);
            Assert.DoesNotContain(uiThread, writeThreads);

            Assert.NotNull(toasts[0].Undo);
            toasts[0].Undo!();
            PumpUntil(() => toasts.Count == 2);

            Assert.Equal(Strings.FormatPlural("MetadataWriteUndoneFormat", 10), toasts[1].Message);
            Assert.All(paths, path => Assert.Equal(before[path], File.ReadAllBytes(path)));
            Assert.All(paths, path => Assert.False(File.Exists(path + ".xmp")));
        });
    }

    [Fact]
    public void ApplyToPhoto_WithNothingFilledIn_SaysSoAndWritesNothing()
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 16, 16);
        var bytes = File.ReadAllBytes(path);
        RunOnSta(() =>
        {
            var toasts = new List<string>();
            var controller = Controller(temp.Path, () => path, toasts);

            controller.ApplyTemplateToPhotoCommand.Execute(null);
            PumpUntil(() => toasts.Count == 1);

            Assert.Equal(Strings.MetadataTemplateNeedsValue, toasts[0]);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        });
    }

    [Fact]
    public void ApplyCommands_NeedAnOpenPhoto()
    {
        using var temp = TestDirectory.Create();
        RunOnSta(() =>
        {
            var controller = Controller(temp.Path, () => null, []);

            Assert.False(controller.ApplyTemplateToPhotoCommand.CanExecute(null));
            Assert.False(controller.ApplyTemplateToFolderCommand.CanExecute(null));
            Assert.False(controller.DeleteTemplateCommand.CanExecute(null));
        });
    }

    [Fact]
    public void SaveAndDelete_ActAtOnce_AndDeleteOffersUndo()
    {
        using var temp = TestDirectory.Create();
        RunOnSta(() =>
        {
            var toasts = new List<(string Message, Action? Undo)>();
            var controller = new MetadataEditorController(
                new MetadataTemplateService(Path.Combine(temp.Path, "metadata-templates.json")),
                JpegMetadataRewriteTests.Writer(temp.Path),
                () => null,
                () => [],
                (message, undo) => toasts.Add((message, undo)));

            Row(controller, MetadataField.Credit).Value = "Lima Photo";
            controller.SaveTemplateCommand.Execute(null);
            Assert.Equal(Strings.MetadataTemplateNeedsName, toasts[^1].Message);

            controller.TemplateName = "Studio";
            controller.SaveTemplateCommand.Execute(null);
            Assert.Equal(Strings.Format(nameof(Strings.MetadataTemplateSavedFormat), "Studio"), toasts[^1].Message);
            Assert.Equal("Studio", Assert.Single(controller.Templates).Name);
            Assert.Equal("Studio", controller.SelectedTemplate?.Name);

            controller.DeleteTemplateCommand.Execute(null);
            Assert.Empty(controller.Templates);
            Assert.Equal(Strings.Format(nameof(Strings.MetadataTemplateDeletedFormat), "Studio"), toasts[^1].Message);

            toasts[^1].Undo!();
            Assert.Equal("Lima Photo", Assert.Single(controller.Templates).Fields[MetadataField.Credit]);
        });
    }

    [Fact]
    public void ChoosingATemplate_FillsTheEditor()
    {
        using var temp = TestDirectory.Create();
        var store = Path.Combine(temp.Path, "metadata-templates.json");
        new MetadataTemplateService(store).Save(new MetadataTemplate(
            "Studio",
            new Dictionary<MetadataField, string> { [MetadataField.Credit] = "Lima Photo", [MetadataField.CopyrightStatus] = MetadataFields.Copyrighted },
            ReplaceExisting: true));
        RunOnSta(() =>
        {
            var controller = new MetadataEditorController(
                new MetadataTemplateService(store),
                JpegMetadataRewriteTests.Writer(temp.Path),
                () => null,
                () => [],
                (_, _) => { });

            controller.SelectedTemplate = Assert.Single(controller.Templates);

            Assert.Equal("Studio", controller.TemplateName);
            Assert.True(controller.TemplateReplaceExisting);
            Assert.Equal("Lima Photo", Row(controller, MetadataField.Credit).Value);
            var status = Row(controller, MetadataField.CopyrightStatus);
            Assert.True(status.IsChoice);
            Assert.Equal(MetadataFields.Copyrighted, status.Value);
            Assert.Equal(["", MetadataFields.Copyrighted, MetadataFields.PublicDomain], status.Choices.Select(choice => choice.Value));
            Assert.Equal("", Row(controller, MetadataField.Creator).Value);
        });
    }

    [Fact]
    public void EditingADetail_SavesAfterThePause_WithAToastWhoseUndoPutsTheFileBack()
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 16, 16);
        var before = File.ReadAllBytes(path);
        RunOnSta(() =>
        {
            var toasts = new List<(string Message, Action? Undo)>();
            var controller = DetailsController(temp.Path, () => path, toasts);
            _ = controller.LoadDetailsAsync(path);
            PumpUntil(() => controller.CanEditDetails);
            // The camera's date, the way the panel shows it.
            Assert.Equal("2026-07-04 09:30:00", Detail(controller, MetadataField.CaptureDate).Value);
            Assert.Equal("A caption", Detail(controller, MetadataField.Description).Value);

            Detail(controller, MetadataField.Title).Value = "Harbor";
            Detail(controller, MetadataField.Keywords).Value = "harbor, boats";
            Assert.Equal(before, File.ReadAllBytes(path));
            PumpUntil(() => toasts.Count == 1);

            Assert.Equal(Strings.Format(nameof(Strings.MetadataDetailsSavedFormat), "photo.jpg"), toasts[0].Message);
            var values = MetadataWriteService.Read(path);
            Assert.Equal("Harbor", values[MetadataField.Title]);
            Assert.Equal("harbor, boats", values[MetadataField.Keywords]);

            toasts[0].Undo!();
            PumpUntil(() => toasts.Count == 2 && controller.CanEditDetails && Detail(controller, MetadataField.Title).Value == "");
            Assert.Equal(before, File.ReadAllBytes(path));
        });
    }

    [Fact]
    public void ADateImagesCantRead_IsNotSaved_AndTheFieldSaysWhy()
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 16, 16);
        var before = File.ReadAllBytes(path);
        RunOnSta(() =>
        {
            var toasts = new List<(string Message, Action? Undo)>();
            var controller = DetailsController(temp.Path, () => path, toasts);
            _ = controller.LoadDetailsAsync(path);
            PumpUntil(() => controller.CanEditDetails);
            var date = Detail(controller, MetadataField.CaptureDate);

            date.Value = "2026-13-45";
            Assert.Equal(Strings.MetadataFieldCaptureDateInvalid, date.Error);
            PumpFor(TimeSpan.FromMilliseconds(400));
            Assert.Empty(toasts);
            Assert.Equal(before, File.ReadAllBytes(path));

            date.Value = "2026-07-05 08:00";
            Assert.Equal("", date.Error);
            PumpUntil(() => toasts.Count == 1);
            Assert.Equal("2026-07-05T08:00:00", MetadataWriteService.Read(path)[MetadataField.CaptureDate]);
        });
    }

    [Fact]
    public void Coordinates_AreSavedOnlyWhenImagesCanReadThem_AndTheirUndoRemovesThem()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo.jpg");
        File.WriteAllBytes(path, JpegMetadataRewriteTests.Jpeg());
        var before = File.ReadAllBytes(path);
        RunOnSta(() =>
        {
            var toasts = new List<(string Message, Action? Undo)>();
            var controller = DetailsController(temp.Path, () => path, toasts);
            _ = controller.LoadDetailsAsync(path);
            PumpUntil(() => controller.CanEditDetails);
            var location = Detail(controller, MetadataField.Location);
            Assert.Equal(Strings.MetadataFieldLocation, location.Label);
            Assert.Equal(Strings.MetadataFieldLocationHint, location.Hint);
            Assert.Equal("", location.Value);

            location.Value = "95, -122.6";
            Assert.Equal(Strings.MetadataFieldLocationInvalid, location.Error);
            PumpFor(TimeSpan.FromMilliseconds(400));
            Assert.Empty(toasts);
            Assert.Equal(before, File.ReadAllBytes(path));

            location.Value = "45.5, -122.6";
            Assert.Equal("", location.Error);
            PumpUntil(() => toasts.Count == 1);
            Assert.Equal("45.5, -122.6", MetadataWriteService.Read(path)[MetadataField.Location]);

            toasts[0].Undo!();
            PumpUntil(() => HasBytes(path, before));
            PumpUntil(() => location.Value == "");
        });
    }

    [Fact]
    public void OpeningAnotherPhoto_SavesTheEditsToThePhotoTheyWereMadeOn()
    {
        using var temp = TestDirectory.Create();
        var first = JpegMetadataSamples.Write(temp.Path, "first.jpg", 16, 16);
        var second = JpegMetadataSamples.Write(temp.Path, "second.jpg", 16, 16);
        RunOnSta(() =>
        {
            var current = first;
            var toasts = new List<(string Message, Action? Undo)>();
            var controller = DetailsController(temp.Path, () => current, toasts);
            _ = controller.LoadDetailsAsync(first);
            PumpUntil(() => controller.CanEditDetails);

            Detail(controller, MetadataField.Title).Value = "First title";
            current = second;
            _ = controller.LoadDetailsAsync(second);
            PumpUntil(() => controller.CanEditDetails && toasts.Count == 1);

            Assert.Equal("First title", MetadataWriteService.Read(first)[MetadataField.Title]);
            Assert.False(MetadataWriteService.Read(second).ContainsKey(MetadataField.Title));
            Assert.Equal("", Detail(controller, MetadataField.Title).Value);
        });
    }

    [Fact]
    public void ApplyingATemplateToTheOpenPhoto_ShowsItsNewDetails()
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 16, 16);
        RunOnSta(() =>
        {
            var toasts = new List<(string Message, Action? Undo)>();
            var controller = DetailsController(temp.Path, () => path, toasts);
            _ = controller.LoadDetailsAsync(path);
            PumpUntil(() => controller.CanEditDetails);

            Row(controller, MetadataField.Creator).Value = "Ana Lima";
            controller.ApplyTemplateToPhotoCommand.Execute(null);

            PumpUntil(() => toasts.Count == 1 && Detail(controller, MetadataField.Creator).Value == "Ana Lima");
        });
    }

    [Fact]
    public void Dispose_SavesEditsStillWaitingForThePause()
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 16, 16);
        RunOnSta(() =>
        {
            var controller = DetailsController(temp.Path, () => path, [], TimeSpan.FromMinutes(1));
            _ = controller.LoadDetailsAsync(path);
            PumpUntil(() => controller.CanEditDetails);

            Detail(controller, MetadataField.City).Value = "Portland";
            controller.Dispose();

            Assert.Equal("Portland", MetadataWriteService.Read(path)[MetadataField.City]);
        });
    }

    // V140-284: the place comes from the town list off the UI thread, is saved as one Undo step,
    // and a second fill that changes nothing says so without another Undo.
    [Fact]
    public void FillPlace_WritesTheTownNearThePosition_AsOneUndoStep()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo.jpg");
        File.WriteAllBytes(path, JpegMetadataRewriteTests.Jpeg());
        var places = WritePlaceTable(temp.Path);
        RunOnSta(() =>
        {
            var toasts = new List<(string Message, Action? Undo)>();
            var controller = DetailsController(temp.Path, () => path, toasts, places: places);
            _ = controller.LoadDetailsAsync(path);
            PumpUntil(() => controller.CanEditDetails);
            Assert.False(controller.FillPlaceCommand.CanExecute(null));

            Detail(controller, MetadataField.Location).Value = "45.5, -122.6";
            PumpUntil(() => toasts.Count == 1);
            var before = File.ReadAllBytes(path);
            Assert.True(controller.FillPlaceCommand.CanExecute(null));

            controller.FillPlaceCommand.Execute(null);
            PumpUntil(() => toasts.Count == 2);
            Assert.Equal(Strings.Format(nameof(Strings.MetadataFillPlaceDoneFormat), "Portland, Oregon, United States"), toasts[1].Message);
            var written = MetadataWriteService.Read(path);
            Assert.Equal("Portland", written[MetadataField.City]);
            Assert.Equal("Oregon", written[MetadataField.State]);
            Assert.Equal("United States", written[MetadataField.Country]);
            Assert.Equal("45.5, -122.6", written[MetadataField.Location]);
            PumpUntil(() => Detail(controller, MetadataField.City).Value == "Portland");

            controller.FillPlaceCommand.Execute(null);
            PumpUntil(() => toasts.Count == 3);
            Assert.Equal(Strings.Format(nameof(Strings.MetadataFillPlaceUnchangedFormat), "Portland, Oregon, United States"), toasts[2].Message);
            Assert.Null(toasts[2].Undo);

            toasts[1].Undo!();
            PumpUntil(() => HasBytes(path, before));
            PumpUntil(() => Detail(controller, MetadataField.City).Value == "");
        });
    }

    // V140-284: a file that keeps its details in a sidecar gets the place there; a photo with no
    // position, or none near a town, is told why and nothing is written.
    [Fact]
    public void FillPlace_UsesTheSidecar_AndSaysWhyWhenThereIsNoPlace()
    {
        using var temp = TestDirectory.Create();
        var path = WriteDetailsPng(temp.Path, "scan.png");
        var places = WritePlaceTable(temp.Path);
        RunOnSta(() =>
        {
            var toasts = new List<(string Message, Action? Undo)>();
            var controller = DetailsController(temp.Path, () => path, toasts, places: places);
            _ = controller.LoadDetailsAsync(path);
            PumpUntil(() => controller.CanEditDetails);

            controller.FillPlaceAsync().GetAwaiter().GetResult();
            Assert.Equal(Strings.MetadataFillPlaceNoPosition, Assert.Single(toasts).Message);

            Detail(controller, MetadataField.Location).Value = "25.0, -90.0";
            PumpUntil(() => toasts.Count == 2);
            var sidecarPath = MetadataWriteService.TargetFor(path);
            Assert.NotEqual(path, sidecarPath);
            var sidecar = File.ReadAllBytes(sidecarPath);
            var fill = controller.FillPlaceAsync();
            PumpUntil(() => fill.IsCompleted);
            Assert.Equal(Strings.MetadataFillPlaceNoTown, toasts[2].Message);
            Assert.Equal(sidecar, File.ReadAllBytes(sidecarPath));

            Detail(controller, MetadataField.Location).Value = "45.52, -122.68";
            PumpUntil(() => toasts.Count == 4);
            fill = controller.FillPlaceAsync();
            PumpUntil(() => fill.IsCompleted);
            Assert.Equal(Strings.Format(nameof(Strings.MetadataFillPlaceDoneFormat), "Portland, Oregon, United States"), toasts[4].Message);
            var xmp = XDocument.Load(sidecarPath);
            XNamespace photoshop = "http://ns.adobe.com/photoshop/1.0/";
            Assert.Contains(xmp.Descendants().SelectMany(element => element.Attributes().Select(attribute => (attribute.Name, attribute.Value))
                    .Append((element.Name, element.Value))),
                pair => pair.Item1 == photoshop + "City" && pair.Item2 == "Portland");
            Assert.Equal("United States", MetadataWriteService.Read(path)[MetadataField.Country]);
        });
    }

    [Fact]
    public void MainWindow_MetadataPanels_BindOnlyToPropertiesTheyHave()
    {
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var window = XDocument.Load(Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "src", "Images", "MainWindow.xaml"));
        var bound = new List<string>();

        foreach (var name in new[] { "MetadataDetailsExpander", "MetadataTemplatesExpander" })
        {
            var expander = window.Descendants(presentation + "Expander").Single(element => (string?)element.Attribute(xaml + "Name") == name);
            var panel = expander.Elements().Single();
            Assert.Equal("{Binding MetadataEditor}", (string?)panel.Attribute("DataContext"));
            Assert.Contains(expander.Ancestors(), element => (string?)element.Attribute(xaml + "Name") == "RightSidePanel");
            bound.AddRange(CheckBindings(panel.Descendants(), typeof(MetadataEditorController)));
        }

        var row = window.Descendants(presentation + "DataTemplate").Single(element => (string?)element.Attribute(xaml + "Key") == "MetadataFieldRowTemplate");
        bound.AddRange(CheckBindings(row.Descendants(), typeof(MetadataFieldRow)));

        string[] expected =
        [
            "SaveTemplateCommand", "DeleteTemplateCommand", "ApplyTemplateToPhotoCommand", "ApplyTemplateToFolderCommand", "FillPlaceCommand",
            "TemplateRows", "DetailRows", "CanEditDetails", "Value", "Error", "Hint"
        ];
        Assert.All(expected, property => Assert.Contains(property, bound));
    }

    private static List<string> CheckBindings(IEnumerable<XElement> elements, Type owner)
    {
        var bound = new List<string>();
        foreach (var element in elements)
        {
            foreach (var attribute in element.Attributes().Where(attribute => attribute.Value.StartsWith("{Binding ", StringComparison.Ordinal)))
            {
                var property = attribute.Value["{Binding ".Length..].Split([',', '}', '.'])[0].Trim();
                Assert.True(owner.GetProperty(property) is not null, $"{owner.Name} has no {property} for {element.Name.LocalName}.{attribute.Name}");
                bound.Add(property);
            }
        }

        return bound;
    }

    private static MetadataEditorController DetailsController(
        string folder,
        Func<string?> currentPath,
        List<(string Message, Action? Undo)> toasts,
        TimeSpan? saveDelay = null,
        ReverseGeocodeService? places = null)
        => new(
            new MetadataTemplateService(Path.Combine(folder, "metadata-templates.json")),
            JpegMetadataRewriteTests.Writer(folder),
            currentPath,
            () => currentPath() is { } path ? [path] : [],
            (message, undo) => toasts.Add((message, undo)),
            saveDelay: saveDelay ?? TimeSpan.FromMilliseconds(150),
            places: places);

    private static ReverseGeocodeService WritePlaceTable(string folder)
    {
        var index = Path.Combine(folder, "cities.tsv.gz");
        using (var gzip = new System.IO.Compression.GZipStream(File.Create(index), System.IO.Compression.CompressionLevel.Fastest))
        using (var writer = new StreamWriter(gzip, new System.Text.UTF8Encoding(false)))
            writer.Write("Portland\tOregon\tUnited States\t45.52345\t-122.67621\n");
        return new ReverseGeocodeService(index);
    }

    private static string WriteDetailsPng(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.White, 8, 8);
        image.Write(path, ImageMagick.MagickFormat.Png);
        return path;
    }

    private static MetadataFieldRow Detail(MetadataEditorController controller, MetadataField field)
        => controller.DetailRows.Single(row => row.Field == field);

    private static MetadataEditorController Controller(string folder, Func<string?> currentPath, List<string> toasts)
        => new(
            new MetadataTemplateService(Path.Combine(folder, "metadata-templates.json")),
            JpegMetadataRewriteTests.Writer(folder),
            currentPath,
            () => currentPath() is { } path ? [path] : [],
            (message, _) => toasts.Add(message));

    private static MetadataFieldRow Row(MetadataEditorController controller, MetadataField field)
        => controller.TemplateRows.Single(row => row.Field == field);

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out while waiting for dispatcher work.");

            PumpFor(TimeSpan.FromMilliseconds(10));
        }
    }

    // An undo writes the file off the UI thread, so a poll can meet the writer's handle.
    private static bool HasBytes(string path, byte[] expected)
    {
        try
        {
            return File.ReadAllBytes(path).AsSpan().SequenceEqual(expected);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void PumpFor(TimeSpan interval)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = interval };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void RunOnSta(Action action)
    {
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                action();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
            finally
            {
                WindowThread.EndDispatcher();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (exception is not null)
            ExceptionDispatchInfo.Capture(exception).Throw();
    }
}
