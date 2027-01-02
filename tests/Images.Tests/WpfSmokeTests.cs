using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

[Collection("WpfSmoke")]
[Trait("Category", "Smoke")]
public sealed class WpfSmokeTests : IDisposable
{
    private static readonly string FixtureImage = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "smoke-test.png"));

    private static readonly string AppExePath = FindAppExe();

    private Application? _app;
    private UIA3Automation? _automation;
    private readonly string _isolatedDataRoot = Path.Combine(
        Path.GetTempPath(),
        "Images-WpfSmoke",
        Guid.NewGuid().ToString("N"));
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpShowWindow = 0x0040;
    private const int GwlExStyle = -20;

    private static string FindAppExe()
    {
        var solutionDir = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        // Images.DecodeHost's output holds the app with its decoder beside it, as it ships. Images'
        // own output gets Images.DecodeHost.exe only when published, and without it the app runs
        // with no picture decoder (no gain map, no metadata from the decoder).
        var exePath = Path.Combine(solutionDir,
            "src", "Images.DecodeHost", "bin", "Release",
            "net10.0-windows10.0.22621.0", "Images.exe");
        return exePath;
    }

    private (Application App, Window MainWindow) LaunchApp(
        string? imagePath = null,
        bool background = true,
        string? locale = null)
    {
        if (!File.Exists(AppExePath))
            throw new FileNotFoundException(
                $"App executable not found at {AppExePath}. Build in Release first.");

        Directory.CreateDirectory(_isolatedDataRoot);
        var startInfo = new ProcessStartInfo
        {
            FileName = AppExePath,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (background)
            startInfo.ArgumentList.Add("--uia-background");
        if (imagePath is not null)
            startInfo.ArgumentList.Add(imagePath);
        startInfo.Environment["IMAGES_DATA_ROOT"] = _isolatedDataRoot;
        if (locale is not null)
            startInfo.Environment[LayoutDirection.LocaleOverrideVariable] = locale;

        _automation = new UIA3Automation();
        _app = Application.Launch(startInfo);
        // Cold WPF/native-runtime startup can exceed ten seconds on a loaded CI host.
        // Keep polling offscreen rather than turning a scheduling delay into a false failure.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        Window? mainWindow = null;
        while (mainWindow is null && DateTime.UtcNow < deadline)
        {
            mainWindow = _app.GetAllTopLevelWindows(_automation).FirstOrDefault();
            if (mainWindow is null)
                System.Threading.Thread.Sleep(100);
        }
        Assert.NotNull(mainWindow);
        if (background)
        {
            var windowHandle = new IntPtr(mainWindow.Properties.NativeWindowHandle.ValueOrDefault);
            Assert.NotEqual(IntPtr.Zero, windowHandle);
            Assert.NotEqual(windowHandle, GetForegroundWindow());
            Assert.True(OverlayWindowService.IsBackgroundSmokeStyle(
                GetWindowLong(windowHandle, GwlExStyle)));
        }
        return (_app, mainWindow);
    }

    private static void CloseApp(Application app, Window window)
    {
        window.Close();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!app.HasExited && DateTime.UtcNow < deadline)
            System.Threading.Thread.Sleep(50);
        Assert.True(app.HasExited);
    }

    private string CreateSmokeFolder(int imageCount)
    {
        var folder = Path.Combine(_isolatedDataRoot, "fixtures");
        Directory.CreateDirectory(folder);
        for (var i = 0; i < imageCount; i++)
            File.Copy(FixtureImage, Path.Combine(folder, $"smoke-{i + 1}.png"), overwrite: true);
        return folder;
    }

    private static void SkipUnlessBackgroundSmoke()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RUN_BACKGROUND_SMOKE_TESTS")))
            Assert.Skip("Set RUN_BACKGROUND_SMOKE_TESTS=1 to run offscreen WPF smoke tests.");
    }

    private static void SkipUnlessInteractiveSmoke()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RUN_SMOKE_TESTS")))
            Assert.Skip("Set RUN_SMOKE_TESTS=1 to run foreground-only input smoke tests.");
        // SendInput reaches only the desktop that owns the keyboard and mouse. A run on a private
        // desktop gets "Access is denied" from it, so these tests need the interactive one.
        if (!OnInputDesktop())
            Assert.Skip("Foreground input smoke tests need the interactive desktop.");
    }

    private static bool OnInputDesktop()
    {
        var input = OpenInputDesktop(0, false, DesktopReadObjects);
        if (input == IntPtr.Zero)
            return false;
        try
        {
            var mine = DesktopName(GetThreadDesktop(GetCurrentThreadId()));
            return mine is not null && string.Equals(mine, DesktopName(input), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(input);
        }
    }

    private static string? DesktopName(IntPtr desktop)
    {
        GetUserObjectInformation(desktop, UoiName, null, 0, out var needed);
        if (needed <= 0)
            return null;
        var buffer = new byte[needed];
        return GetUserObjectInformation(desktop, UoiName, buffer, needed, out _)
            ? System.Text.Encoding.Unicode.GetString(buffer).TrimEnd('\0')
            : null;
    }

    private const uint DesktopReadObjects = 0x0001;
    private const int UoiName = 2;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint desiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetThreadDesktop(uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", SetLastError = true)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, byte[]? info, int length, out int needed);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private static void SkipUnlessAnySmoke()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RUN_BACKGROUND_SMOKE_TESTS")) &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RUN_SMOKE_TESTS")))
        {
            Assert.Skip("Set RUN_BACKGROUND_SMOKE_TESTS=1 or RUN_SMOKE_TESTS=1 to run WPF smoke tests.");
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    private const int WsExLayoutRtl = 0x00400000;

    private static IntPtr HandleOf(AutomationElement element)
        => new(element.Properties.NativeWindowHandle.ValueOrDefault);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint flags);

    private static void ResizeWindow(Application app, int width, int height)
    {
        var handle = app.MainWindowHandle;
        Assert.NotEqual(IntPtr.Zero, handle);

        if (!SetWindowPos(handle, IntPtr.Zero, 40, 40, width, height, SwpNoZOrder | SwpShowWindow))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        System.Threading.Thread.Sleep(300);
    }

    private static void InvokeWhenEnabled(Button button, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (true)
        {
            try
            {
                if (button.IsEnabled)
                {
                    button.Invoke();
                    return;
                }
            }
            catch (FlaUI.Core.Exceptions.ElementNotEnabledException) when (DateTime.UtcNow < deadline)
            {
                // Disabled between the check and the press; try again.
            }

            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Timed out waiting for {description} to be enabled.");
            System.Threading.Thread.Sleep(100);
        }
    }

    // A capped run at below-normal priority can take several seconds to fill the window after it appears.
    private static AutomationElement WaitForElement(Func<AutomationElement?> find, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        AutomationElement? element;
        while ((element = find()) is null)
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Timed out waiting for {description}.");

            System.Threading.Thread.Sleep(100);
        }

        return element;
    }

    private static AutomationElement? FindImageCanvas(Window window)
        => window.FindFirstDescendant(cf => cf.ByAutomationId("ImageCanvas"))
           ?? window
               .FindAllDescendants(cf => cf.ByControlType(ControlType.Image))
               .FirstOrDefault(element => element.Name.StartsWith("Image, ", StringComparison.Ordinal));

    [Fact]
    [Trait("Category", "SmokeGate")]
    [Trait("Category", "BackgroundSmoke")]
    public void LaunchAndClose()
    {
        SkipUnlessBackgroundSmoke();
        var (app, window) = LaunchApp();
        Assert.Contains("Images", window.Title);
        CloseApp(app, window);
    }

    [Fact]
    [Trait("Category", "SmokeGate")]
    [Trait("Category", "BackgroundSmoke")]
    public void OpenFixtureImage()
    {
        SkipUnlessBackgroundSmoke();
        if (!File.Exists(FixtureImage))
            throw new FileNotFoundException($"Fixture image missing: {FixtureImage}");

        var (app, window) = LaunchApp(FixtureImage);
        // The window is up before the decode host has handed back the picture.
        WaitForTitle(window, "smoke-test");

        var imageElement = FindImageCanvas(window);
        Assert.NotNull(imageElement);

        CloseApp(app, window);
    }

    [Fact]
    [Trait("Category", "BackgroundSmoke")]
    public void MirroredPseudoLocaleMirrorsMainWindowAndSettings()
    {
        SkipUnlessBackgroundSmoke();
        if (!File.Exists(FixtureImage))
            throw new FileNotFoundException($"Fixture image missing: {FixtureImage}");

        var (app, window) = LaunchApp(FixtureImage, locale: LayoutDirection.MirroredPseudoLocale);
        var mainHandle = HandleOf(window);
        Assert.NotEqual(0, GetWindowLong(mainHandle, GwlExStyle) & WsExLayoutRtl);

        // The nav rail sits on the left edge in LeftToRight; mirrored it moves to the right half.
        var settingsName = new System.Resources.ResourceManager("Images.Localization.Strings", typeof(Strings).Assembly)
            .GetString("AutomationMainWindowSettings", System.Globalization.CultureInfo.GetCultureInfo("qps-ploc"));
        Assert.False(string.IsNullOrEmpty(settingsName));
        var settingsButton = WaitForElement(
            () => window.FindFirstDescendant(cf => cf.ByName(settingsName!)),
            "pseudo-localized Settings button").AsButton();
        Assert.NotNull(WaitForElement(() => FindImageCanvas(window), "image canvas"));
        var bounds = window.BoundingRectangle;
        Assert.True(settingsButton.BoundingRectangle.Left > bounds.Left + bounds.Width / 2,
            $"Settings button at {settingsButton.BoundingRectangle} should sit in the right half of {bounds}.");

        settingsButton.Invoke();
        var settings = WaitForElement(
            () => window.FindAllDescendants(cf => cf.ByControlType(ControlType.Window)).FirstOrDefault()
                  ?? app.GetAllTopLevelWindows(_automation!).FirstOrDefault(w => HandleOf(w) != mainHandle),
            "Settings window");
        var settingsHandle = HandleOf(settings);
        Assert.NotEqual(IntPtr.Zero, settingsHandle);
        Assert.NotEqual(0, GetWindowLong(settingsHandle, GwlExStyle) & WsExLayoutRtl);

        // Settings' tab strip runs left to right in LeftToRight; mirrored, the first tab sits right of the second.
        AutomationElement[] tabs = [];
        WaitForElement(
            () => (tabs = settings.FindAllDescendants(cf => cf.ByControlType(ControlType.TabItem))).Length >= 2 ? tabs[0] : null,
            "Settings tabs");
        Assert.True(tabs[0].BoundingRectangle.Left > tabs[1].BoundingRectangle.Left,
            $"First tab at {tabs[0].BoundingRectangle} should sit right of the second at {tabs[1].BoundingRectangle}.");

        settings.AsWindow().Close();
        CloseApp(app, window);
    }

    [Fact]
    public void NavigateNextPrevious()
    {
        SkipUnlessAnySmoke();
        if (!File.Exists(FixtureImage))
            throw new FileNotFoundException($"Fixture image missing: {FixtureImage}");

        var (app, window) = LaunchApp(FixtureImage);

        var next = WaitForElement(
            () => window.FindFirstDescendant(cf => cf.ByName("Next image")),
            "Next image button").AsButton();
        var previous = WaitForElement(
            () => window.FindFirstDescendant(cf => cf.ByName("Previous image")),
            "Previous image button").AsButton();
        // The buttons stay disabled until the folder around the photo has been listed, and go
        // off again for a moment while a step decodes, so each press waits for them like a person would.
        InvokeWhenEnabled(next, "Next image button");
        InvokeWhenEnabled(previous, "Previous image button");

        Assert.False(app.HasExited);
        CloseApp(app, window);
    }

    [Fact]
    public void EscapeClosesApp()
    {
        SkipUnlessInteractiveSmoke();
        var (app, window) = LaunchApp(background: false);
        window.Focus();
        System.Threading.Thread.Sleep(500);
        FlaUI.Core.Input.Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.ESCAPE);
        app.WaitWhileMainHandleIsMissing(TimeSpan.FromSeconds(3));
    }

    [Fact]
    [Trait("Category", "SmokeGate")]
    [Trait("Category", "BackgroundSmoke")]
    public void CanvasHasDocumentedAutomationNameAndHelpText()
    {
        SkipUnlessBackgroundSmoke();
        if (!File.Exists(FixtureImage))
            throw new FileNotFoundException($"Fixture image missing: {FixtureImage}");

        var (app, window) = LaunchApp(FixtureImage);
        System.Threading.Thread.Sleep(1500);

        var canvas = FindImageCanvas(window);
        Assert.NotNull(canvas);

        var name = canvas.Name;
        Assert.NotNull(name);
        // The canvas names the open photo (its description, else its file name) before its size.
        Assert.Matches(System.Text.RegularExpressions.Regex.Escape(Path.GetFileName(FixtureImage)) + @", \d+ by \d+ pixels", name);

        var help = canvas.Properties.HelpText.ValueOrDefault;
        Assert.NotNull(help);
        Assert.Contains("arrow keys", help, StringComparison.OrdinalIgnoreCase);

        CloseApp(app, window);
    }

    [Fact]
    [Trait("Category", "SmokeGate")]
    [Trait("Category", "BackgroundSmoke")]
    public void WindowTitleContainsFilenameWhenImageLoaded()
    {
        SkipUnlessBackgroundSmoke();
        if (!File.Exists(FixtureImage))
            throw new FileNotFoundException($"Fixture image missing: {FixtureImage}");

        var (app, window) = LaunchApp(FixtureImage);

        WaitForTitle(window, "smoke-test");
        Assert.Contains("Images", window.Title, StringComparison.OrdinalIgnoreCase);

        CloseApp(app, window);
    }

    [Fact]
    [Trait("Category", "BackgroundSmoke")]
    public void NavigationButtonsHaveAutomationNames()
    {
        SkipUnlessBackgroundSmoke();
        if (!File.Exists(FixtureImage))
            throw new FileNotFoundException($"Fixture image missing: {FixtureImage}");

        var (app, window) = LaunchApp(FixtureImage);
        System.Threading.Thread.Sleep(1000);

        var prev = window.FindFirstDescendant(cf => cf.ByName("Previous image"));
        var next = window.FindFirstDescendant(cf => cf.ByName("Next image"));
        Assert.NotNull(prev);
        Assert.NotNull(next);

        CloseApp(app, window);
    }

    [Fact]
    public void ToolbarButtonsHaveAutomationNames()
    {
        SkipUnlessAnySmoke();
        var (app, window) = LaunchApp();

        // The empty window's Open image button and the rail's Settings button. Since the July
        // workspace layout, the empty state's own Settings and Diagnostics buttons stay collapsed
        // and About lives in the menu, so neither is in the automation tree.
        WaitForElement(() => window.FindFirstDescendant(cf => cf.ByName(Strings.Get("AutomationMainWindowOpenImage"))), "Open image button");
        WaitForElement(() => window.FindFirstDescendant(cf => cf.ByName(Strings.Get("AutomationMainWindowSettings"))), "Settings button");

        CloseApp(app, window);
    }

    [Fact]
    public void FolderPositionChipExistsWhenImageLoaded()
    {
        SkipUnlessAnySmoke();
        if (!File.Exists(FixtureImage))
            throw new FileNotFoundException($"Fixture image missing: {FixtureImage}");

        var folder = CreateSmokeFolder(2);
        var (app, window) = LaunchApp(Path.Combine(folder, "smoke-1.png"));

        // The chip is a named group (a plain Border never reached UI Automation) holding the position text.
        var chip = WaitForElement(() => window.FindFirstDescendant(cf => cf.ByName(Strings.Get("AutomationMainWindowFolderPosition"))), "folder position chip");
        Assert.Equal(ControlType.Group, chip.ControlType);
        WaitForElement(() => chip.FindFirstDescendant(cf => cf.ByName("1 / 2")), "position text 1 / 2");

        CloseApp(app, window);
    }

    [Fact]
    [Trait("Category", "SmokeGate")]
    [Trait("Category", "BackgroundSmoke")]
    public void FolderFilmstripContainsFixtureImage()
    {
        SkipUnlessBackgroundSmoke();
        if (!File.Exists(FixtureImage))
            throw new FileNotFoundException($"Fixture image missing: {FixtureImage}");

        var folder = CreateSmokeFolder(2);
        var (app, window) = LaunchApp(Path.Combine(folder, "smoke-1.png"));
        var filmstrip = WaitForElement(
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("FolderFilmstrip")),
            "folder filmstrip");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        AutomationElement[] items;
        do
        {
            items = filmstrip.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem));
            if (items.Length > 0)
                break;
            System.Threading.Thread.Sleep(100);
        } while (DateTime.UtcNow < deadline);

        Assert.Equal(2, items.Length);
        CloseApp(app, window);
    }

    // The manual smoke pass (V02-05), driven through UI Automation on the background desktop.
    // Drag and drop can't be driven there (no mouse reaches that desktop), so
    // MainWindowDropTests covers the drop handler's routing instead.
    [Fact]
    [Trait("Category", "BackgroundSmoke")]
    public void CoreViewerLoop_NavigatesRenamesUndoesWatchesAndDeletes()
    {
        SkipUnlessBackgroundSmoke();
        if (!File.Exists(FixtureImage))
            throw new FileNotFoundException($"Fixture image missing: {FixtureImage}");

        var folder = CreateSmokeFolder(3);
        var (app, window) = LaunchApp(Path.Combine(folder, "smoke-1.png"));
        var filmstrip = WaitForElement(
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("FolderFilmstrip")),
            "folder filmstrip");
        WaitForFilmstripCount(filmstrip, 3);
        WaitForTitle(window, "smoke-1");

        Press(window, "Previous image");
        WaitForTitle(window, "smoke-3");
        Press(window, "Next image");
        WaitForTitle(window, "smoke-1");
        Press(window, "Next image");
        WaitForTitle(window, "smoke-2");

        var stem = WaitForElement(
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("StemEditor")),
            "file name box").AsTextBox();
        stem.Text = "renamed";
        // The Undo toast lasts 10 seconds and a tree search can take seconds on a loaded
        // host, so take the button as soon as the rename shows it and check the rename then.
        var undo = FindEnabledButton(window, "Undo");
        Assert.True(File.Exists(Path.Combine(folder, "renamed.png")));
        Assert.False(File.Exists(Path.Combine(folder, "smoke-2.png")));
        Assert.Contains("renamed", window.Title, StringComparison.OrdinalIgnoreCase);
        undo.Invoke();
        WaitForTitle(window, "smoke-2");
        WaitUntil(
            () => File.Exists(Path.Combine(folder, "smoke-2.png")) && !File.Exists(Path.Combine(folder, "renamed.png")),
            "the undone rename on disk");

        // The folder watcher waits 250 ms after the last change (DirectoryNavigatorTests);
        // the deadline here leaves room for a loaded host.
        File.Copy(FixtureImage, Path.Combine(folder, "smoke-4.png"));
        WaitForFilmstripCount(filmstrip, 4);
        File.Delete(Path.Combine(folder, "smoke-4.png"));
        WaitForFilmstripCount(filmstrip, 3);

        // Delete asks first while the confirmation is on; without it the file goes at once.
        Press(window, "Send image to Recycle Bin");
        AutomationElement? FindConfirm() => app.GetAllTopLevelWindows(_automation!)
            .Concat(window.ModalWindows)
            .Select(w => w.FindFirstDescendant(cf => cf.ByAutomationId("ConfirmButton")))
            .FirstOrDefault(button => button is not null);
        WaitUntil(
            () => !File.Exists(Path.Combine(folder, "smoke-2.png")) || FindConfirm() is not null,
            "the Recycle Bin confirmation or move");
        FindConfirm()?.AsButton().Invoke();
        WaitUntil(() => !File.Exists(Path.Combine(folder, "smoke-2.png")), "the Recycle Bin move");
        WaitForFilmstripCount(filmstrip, 2);
        WaitUntil(
            () => !window.Title.Contains("smoke-2", StringComparison.OrdinalIgnoreCase) &&
                  window.Title.Contains("smoke-", StringComparison.OrdinalIgnoreCase),
            "the next image after the delete");

        CloseApp(app, window);
    }

    [Fact]
    [Trait("Category", "BackgroundSmoke")]
    public void GainMapOverlay_TogglesForAnUltraHdrJpegOnly()
    {
        SkipUnlessBackgroundSmoke();
        if (!File.Exists(FixtureImage))
            throw new FileNotFoundException($"Fixture image missing: {FixtureImage}");

        var folder = Path.Combine(_isolatedDataRoot, "fixtures");
        Directory.CreateDirectory(folder);
        var hdr = Path.Combine(folder, "a-hdr.jpg");
        File.WriteAllBytes(hdr, UltraHdrFixture.Build().Bytes);
        File.Copy(FixtureImage, Path.Combine(folder, "b-plain.png"));
        var (app, window) = LaunchApp(hdr);

        // The toggle sits beside the decoder under More details, which UI Automation can open.
        WaitForElement(
                () => window.FindFirstDescendant(cf => cf.ByAutomationId("FileDetailsExpander")),
                "More details")
            .Patterns.ExpandCollapse.Pattern.Expand();
        Button? toggle = null;
        WaitUntil(
            () => (toggle = window.FindFirstDescendant(cf => cf.ByAutomationId("GainMapToggle"))?.AsButton()) is { IsEnabled: true },
            "the gain map toggle");
        Assert.Equal("Show HDR gain map", toggle!.Name);
        toggle.Invoke();
        WaitUntil(() => toggle.Name == "Hide HDR gain map", "the gain map overlay to turn on");

        Press(window, "Next image");
        WaitForTitle(window, "b-plain");
        WaitUntil(
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("GainMapToggle")) is null,
            "the gain map toggle to go away for a plain PNG");

        CloseApp(app, window);
    }

    // Commands turn off while an image loads, so wait for the button before pressing it.
    private static void Press(Window window, string name)
        => FindEnabledButton(window, name).Invoke();

    private static Button FindEnabledButton(Window window, string name)
    {
        Button? button = null;
        WaitUntil(
            () => (button = window.FindFirstDescendant(cf => cf.ByName(name).And(cf.ByControlType(ControlType.Button)))?.AsButton()) is { IsEnabled: true },
            $"an enabled {name} button");
        return button!;
    }

    private static void WaitForTitle(Window window, string text)
        => WaitUntil(
            () => window.Title.Contains(text, StringComparison.OrdinalIgnoreCase),
            $"a title with {text} (it reads \"{window.Title}\")");

    private static void WaitForFilmstripCount(AutomationElement filmstrip, int count)
        => WaitUntil(
            () => filmstrip.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem)).Length == count,
            $"{count} filmstrip items");

    private static void WaitUntil(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Timed out waiting for {description}.");

            System.Threading.Thread.Sleep(100);
        }
    }

    [Fact]
    [Trait("Category", "SmokeGate")]
    public void ViewportContextMenuIsBoundedAndKeyboardReachable()
    {
        SkipUnlessInteractiveSmoke();
        if (!File.Exists(FixtureImage))
            throw new FileNotFoundException($"Fixture image missing: {FixtureImage}");

        var (app, window) = LaunchApp(FixtureImage, background: false);
        ResizeWindow(app, width: 760, height: 560);
        window.SetForeground();
        System.Threading.Thread.Sleep(1000);

        var canvas = FindImageCanvas(window);
        Assert.NotNull(canvas);

        var canvasBounds = canvas.BoundingRectangle;
        Mouse.RightClick(new System.Drawing.Point(
            canvasBounds.Left + canvasBounds.Width / 2,
            canvasBounds.Top + canvasBounds.Height / 2));
        var menu = WaitForElement(
            () => window.ContextMenu ?? _automation!.GetDesktop().FindFirstDescendant(cf => cf.ByName("Viewport context menu")),
            "viewport context menu");

        var rootItemNames = menu
            .FindAllChildren(cf => cf.ByControlType(ControlType.MenuItem))
            .Select(item => item.Name)
            .ToArray();

        Assert.Contains(rootItemNames, name => name.StartsWith("Open", StringComparison.Ordinal));
        Assert.Contains("Compare", rootItemNames);
        Assert.Contains("View", rootItemNames);
        Assert.Contains("Edit", rootItemNames);
        Assert.Contains("Transform", rootItemNames);
        Assert.Contains("Organize", rootItemNames);
        Assert.Contains("Workflow tools", rootItemNames);
        Assert.Contains("File actions", rootItemNames);
        Assert.Contains("Output", rootItemNames);

        var menuBounds = menu.BoundingRectangle;
        var windowBounds = window.BoundingRectangle;
        var verticalScrollBar = menu.FindFirstDescendant(cf => cf.ByControlType(ControlType.ScrollBar));
        Assert.True(
            menuBounds.Height <= windowBounds.Height || verticalScrollBar is not null,
            $"Viewport context menu height {menuBounds.Height} exceeded constrained window height {windowBounds.Height} without a scrollbar.");

        var compare = WaitForElement(
            () => menu.FindFirstDescendant(cf => cf.ByName("Compare")),
            "Compare root menu item");
        compare.Focus();
        Keyboard.Press(VirtualKeyShort.RIGHT);

        var compareWith = WaitForElement(
            () => _automation!.GetDesktop().FindFirstDescendant(cf => cf.ByAutomationId("ViewportContextMenuCompareWith"))
                ?? _automation!.GetDesktop().FindFirstDescendant(cf => cf.ByName("Compare with…")),
            "Compare with submenu item");
        Assert.False(compareWith.IsOffscreen);

        Keyboard.Press(VirtualKeyShort.ESCAPE);
        CloseApp(app, window);
    }

    public void Dispose()
    {
        try
        {
            if (_app is { HasExited: false })
                _app.Kill();
        }
        catch { }
        try { _app?.Dispose(); } catch { }
        _automation?.Dispose();
        try
        {
            if (Directory.Exists(_isolatedDataRoot))
                Directory.Delete(_isolatedDataRoot, recursive: true);
        }
        catch { }
    }
}
