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

            Assert.Equal(Strings.Format(nameof(Strings.MetadataTemplateAppliedFormat), "Studio", 10, "s"), toasts[0].Message);
            Assert.False(controller.IsWriting);
            Assert.Equal(["before 10", "after 10"], calls);
            Assert.All(paths, path => Assert.Equal("Ana Lima", MetadataWriteService.Read(path)[MetadataField.Creator]));
            // Only files that already existed are copied first; a new sidecar has nothing to copy.
            Assert.NotEmpty(writeThreads);
            Assert.DoesNotContain(uiThread, writeThreads);

            Assert.NotNull(toasts[0].Undo);
            toasts[0].Undo!();
            PumpUntil(() => toasts.Count == 2);

            Assert.Equal(Strings.Format(nameof(Strings.MetadataWriteUndoneFormat), 10, "s"), toasts[1].Message);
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
    public void MainWindow_TemplatePanel_BindsOnlyToPropertiesTheControllerHas()
    {
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var window = XDocument.Load(Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "src", "Images", "MainWindow.xaml"));
        var expander = window.Descendants(presentation + "Expander").Single(element => (string?)element.Attribute(xaml + "Name") == "MetadataTemplatesExpander");
        var panel = expander.Elements().Single();
        Assert.Equal("{Binding MetadataEditor}", (string?)panel.Attribute("DataContext"));
        Assert.Contains(expander.Ancestors(), element => (string?)element.Attribute(xaml + "Name") == "RightSidePanel");

        string[] commands = ["SaveTemplateCommand", "DeleteTemplateCommand", "ApplyTemplateToPhotoCommand", "ApplyTemplateToFolderCommand"];
        var bound = new List<string>();
        foreach (var element in panel.DescendantsAndSelf())
        {
            var rowTemplate = element.Ancestors(presentation + "DataTemplate").Any();
            foreach (var attribute in element.Attributes().Where(attribute => attribute.Value.StartsWith("{Binding ", StringComparison.Ordinal)))
            {
                if (element == panel && attribute.Name == "DataContext")
                    continue;

                var property = attribute.Value["{Binding ".Length..].Split([',', '}', '.'])[0].Trim();
                var owner = rowTemplate ? typeof(MetadataFieldRow) : typeof(MetadataEditorController);
                Assert.True(owner.GetProperty(property) is not null, $"{owner.Name} has no {property} for {element.Name.LocalName}.{attribute.Name}");
                bound.Add(property);
            }
        }

        Assert.All(commands, command => Assert.Contains(command, bound));
        Assert.Contains("TemplateRows", bound);
    }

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

            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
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
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (exception is not null)
            ExceptionDispatchInfo.Capture(exception).Throw();
    }
}
