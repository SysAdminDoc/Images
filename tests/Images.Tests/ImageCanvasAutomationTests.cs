using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ImageMagick;
using Images.Controls;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

/// <summary>What a screen reader hears for the picture itself.</summary>
[Collection("LocalizationCulture")]
public sealed class ImageCanvasAutomationTests
{
    private const string IptcNamespace = "xmlns:Iptc4xmpCore=\"http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/\"";
    private const string DublinCoreNamespace = "xmlns:dc=\"http://purl.org/dc/elements/1.1/\"";

    [Fact]
    public void Picture_IsNamedByAltTextThenTitleThenFileName_AndFollowsNavigation()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var described = WriteJpeg(temp.Path, "a.jpg", 30, 20, LangAlt("Iptc4xmpCore:AltTextAccessibility", "A red kite over a barn")
                + LangAlt("Iptc4xmpCore:ExtDescrAccessibility", "The kite is banking left. The barn door is open.")
                + LangAlt("dc:title", "Kite"));
            var titled = WriteJpeg(temp.Path, "b.jpg", 40, 25, LangAlt("dc:title", "Harbour at dawn"));
            var plain = WriteJpeg(temp.Path, "c.jpg", 50, 35);

            var window = new MainWindow();
            try
            {
                var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
                var canvas = Assert.IsType<ZoomPanImage>(window.FindName("Canvas"));
                var peer = UIElementAutomationPeer.CreatePeerForElement(canvas);
                Assert.Equal("Image (none loaded)", peer.GetName());

                Show(described);
                Assert.Equal("A red kite over a barn, 30 by 20 pixels", peer.GetName());
                Assert.Equal("The kite is banking left. The barn door is open.", peer.GetHelpText());

                Show(titled);
                Assert.Equal("Harbour at dawn, 40 by 25 pixels", peer.GetName());
                Assert.Equal(Strings.ImageAutomationHelpText, peer.GetHelpText());

                Show(plain);
                Assert.Equal("c.jpg, 50 by 35 pixels", peer.GetName());
                Assert.Equal(Strings.ImageAutomationHelpText, peer.GetHelpText());

                Show(described);
                Assert.Equal("A red kite over a barn, 30 by 20 pixels", peer.GetName());

                void Show(string path)
                {
                    viewModel.OpenFile(path);
                    PumpUntil(() => !viewModel.IsOperationBusy && !viewModel.IsMetadataLoading &&
                                    string.Equals(viewModel.CurrentPath, path, StringComparison.OrdinalIgnoreCase));
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void NextPhoto_NeverBorrowsTheDescriptionOfADeletedOne()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WriteJpeg(temp.Path, "a.jpg", 30, 20, LangAlt("Iptc4xmpCore:AltTextAccessibility", "A red kite over a barn"));
            var second = WriteJpeg(temp.Path, "b.jpg", 40, 25);
            var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
            settings.SetBool(Keys.ConfirmRecycleBinDelete, false);
            using var viewModel = new MainViewModel(
                settings,
                recycleBinDelete: new RecycleBinDeleteService(settings, sendToRecycleBin: File.Delete));
            viewModel.OpenFile(first);
            PumpUntil(() => viewModel.ImageAccessibleName == "A red kite over a barn");

            var names = new List<string>();
            viewModel.PropertyChanged += (_, _) =>
            {
                if (viewModel.CurrentPath == second)
                    names.Add(viewModel.ImageAccessibleName);
            };
            viewModel.DeleteCommand.Execute(null);
            PumpUntil(() => viewModel.CurrentPath == second && !viewModel.IsOperationBusy && !viewModel.IsMetadataLoading);

            Assert.Equal(["b.jpg"], names.Distinct());
        });
    }

    [Fact]
    public void Peer_UsesTheElementsOwnNameAndHelpText()
    {
        RunOnSta(() =>
        {
            var canvas = new ZoomPanImage { Source = MakeBitmap(6, 4) };
            var peer = UIElementAutomationPeer.CreatePeerForElement(canvas);

            Assert.Equal("Image, 6 by 4 pixels", peer.GetName());
            Assert.Equal(Strings.ImageAutomationHelpText, peer.GetHelpText());

            AutomationProperties.SetName(canvas, "Compare A {0}");
            AutomationProperties.SetHelpText(canvas, "Long description");

            Assert.Equal("Compare A {0}, 6 by 4 pixels", peer.GetName());
            Assert.Equal("Long description", peer.GetHelpText());
        });
    }

    [Fact]
    public void Peer_ReportsTheFullSizeOfAPictureShownInTiles()
    {
        RunOnSta(() =>
        {
            var canvas = new ZoomPanImage
            {
                TilePyramid = new TilePyramidInfo("huge.png", "cache", 20480, 10240, 256, 1, 15, 4096)
            };
            AutomationProperties.SetName(canvas, "huge.png");

            Assert.Equal("huge.png, 20480 by 10240 pixels", UIElementAutomationPeer.CreatePeerForElement(canvas).GetName());
        });
    }

    [Fact]
    public void Description_PrefersTheReadersLanguageThenTheDefault()
    {
        const string items =
            "<rdf:li xml:lang=\"x-default\">A dog</rdf:li><rdf:li xml:lang=\"de-DE\">Ein Hund</rdf:li><rdf:li xml:lang=\"fr\">Un chien</rdf:li>";
        using var temp = TestDirectory.Create();
        var path = WriteJpeg(temp.Path, "dog.jpg", 8, 8,
            $"<Iptc4xmpCore:AltTextAccessibility><rdf:Alt>{items}</rdf:Alt></Iptc4xmpCore:AltTextAccessibility>");
        var previous = Strings.Culture;
        try
        {
            foreach (var (culture, expected) in new[] { ("de-AT", "Ein Hund"), ("fr-CA", "Un chien"), ("ja-JP", "A dog") })
            {
                Strings.Culture = System.Globalization.CultureInfo.GetCultureInfo(culture);
                Assert.Equal(expected, ImageMetadataService.Read(path).Description.AltText);
            }
        }
        finally
        {
            Strings.Culture = previous;
        }
    }

    [Fact]
    public void Description_ReadsPlainValuesAndTheOldIptcTitle()
    {
        using var temp = TestDirectory.Create();
        var attribute = WriteJpeg(temp.Path, "attribute.jpg", 8, 8, attributes: "Iptc4xmpCore:AltTextAccessibility=\" Two\nlines \"");
        Assert.Equal("Two lines", ImageMetadataService.Read(attribute).Description.AltText);

        var old = Path.Combine(temp.Path, "old.jpg");
        using (var image = new MagickImage(MagickColors.Gray, 8, 8))
        {
            var iptc = new IptcProfile();
            iptc.SetValue(IptcTag.Title, "Object name");
            image.SetProfile(iptc);
            image.Write(old);
        }

        Assert.Equal(new PhotoDescription(null, null, "Object name"), ImageMetadataService.Read(old).Description);
    }

    [Theory]
    [InlineData("<Iptc4xmpCore:AltTextAccessibility><rdf:Alt><rdf:li xml:lang=\"x-default\">  </rdf:li></rdf:Alt></Iptc4xmpCore:AltTextAccessibility>")]
    [InlineData("<Iptc4xmpCore:AltTextAccessibility><rdf:Alt>")]
    [InlineData("<xmpMM:DerivedFrom xmlns:xmpMM=\"http://ns.adobe.com/xap/1.0/mm/\"><rdf:Description><dc:title>Some other picture</dc:title></rdf:Description></xmpMM:DerivedFrom>")]
    public void Description_IsEmptyWhenThePhotoSaysNothingUsable(string elements)
    {
        using var temp = TestDirectory.Create();
        var path = WriteJpeg(temp.Path, "photo.jpg", 8, 8, elements);

        Assert.Equal(PhotoDescription.Empty, ImageMetadataService.Read(path).Description);
    }

    private static string LangAlt(string property, string text)
        => $"<{property}><rdf:Alt><rdf:li xml:lang=\"x-default\">{text}</rdf:li></rdf:Alt></{property}>";

    private static string WriteJpeg(string folder, string name, uint width, uint height, string elements = "", string attributes = "")
    {
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.SteelBlue, width, height);
        if (elements.Length + attributes.Length > 0)
        {
            image.SetProfile(new ImageProfile("xmp", Encoding.UTF8.GetBytes(
                $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
                $"<rdf:Description rdf:about=\"\" {IptcNamespace} {DublinCoreNamespace} {attributes}>{elements}</rdf:Description></rdf:RDF></x:xmpmeta>")));
        }

        image.Write(path, MagickFormat.Jpeg);
        return path;
    }

    private static BitmapSource MakeBitmap(int width, int height)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, new byte[width * height * 4], width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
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
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var createdApplication = Application.Current is null;
                var application = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                application.Resources.MergedDictionaries.Clear();
                application.Resources.MergedDictionaries.Add(
                    (ResourceDictionary)Application.LoadComponent(new Uri("/Images;component/Themes/DarkTheme.xaml", UriKind.Relative)));
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

                try
                {
                    action();
                }
                finally
                {
                    // Left behind, it would keep this thread's dead dispatcher as everyone's UI thread.
                    if (createdApplication)
                        application.Shutdown();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
