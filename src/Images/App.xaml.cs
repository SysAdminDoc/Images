using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images;

public partial class App : Application
{
    private readonly Microsoft.Extensions.Logging.ILogger _log = Log.For<App>();
    private CatalogWatchService? _catalogWatch;
    private SingleInstanceService? _singleInstance;
    private SingleInstanceService? _batchHost;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        LaunchTiming.Log(_log, "app-startup-entered", $"args={e.Args.Length}");

        // V20-37: CLI report modes (--system-info / --codec-report / --version / --help).
        // Resolved BEFORE codec runtime configuration so a missing/broken codec doesn't take
        // the diagnostic surface down with it; CliReport.Run reaches into CodecRuntime.Status
        // which configures lazily on first access. Once a CLI mode runs we exit immediately —
        // no MainWindow, no FSW, no SQLite session, no update check.
        var cliMode = CliReport.TryResolveMode(e.Args);
        if (cliMode is not null)
        {
            var exitCode = CliReport.Run(cliMode.Value);
            Shutdown(exitCode);
            return;
        }

        if (CatalogCli.IsCatalogCommand(e.Args))
        {
            var exitCode = CatalogCli.Run(e.Args);
            Shutdown(exitCode);
            return;
        }

        if (FaceCli.IsFaceCommand(e.Args))
        {
            var exitCode = FaceCli.Run(e.Args);
            Shutdown(exitCode);
            return;
        }

        if (ObjectCli.IsObjectCommand(e.Args))
        {
            var exitCode = ObjectCli.Run(e.Args);
            Shutdown(exitCode);
            return;
        }

        if (OrientationCli.IsOrientationCommand(e.Args))
        {
            var exitCode = OrientationCli.Run(e.Args);
            Shutdown(exitCode);
            return;
        }

        if (AestheticCli.IsAestheticCommand(e.Args))
        {
            var exitCode = AestheticCli.Run(e.Args);
            Shutdown(exitCode);
            return;
        }

        if (SceneCli.IsSceneCommand(e.Args))
        {
            var exitCode = SceneCli.Run(e.Args);
            Shutdown(exitCode);
            return;
        }

        if (SafetyCli.IsSafetyCommand(e.Args))
        {
            var exitCode = SafetyCli.Run(e.Args);
            Shutdown(exitCode);
            return;
        }

        // V140-233: Explorer's "Convert or resize with Images" starts one launch per selected file.
        // The first opens the batch window; the rest hand their files to it and end here.
        IReadOnlyList<string>? batchFiles = null;
        BatchLaunch.Inbox? batchInbox = null;
        if (BatchLaunch.IsBatchCommand(e.Args))
        {
            batchFiles = BatchLaunch.Files(e.Args, raw => TryResolveArgPath(raw, out var path) ? path : null);
            var inbox = new BatchLaunch.Inbox();
            _batchHost = SingleInstanceService.Listen(
                path => Task.FromResult(TryResolveArgPath(path, out var resolved) && inbox.Accept(resolved)),
                BatchLaunch.PipeName);
            if (_batchHost is null && BatchLaunch.TryJoin(batchFiles))
            {
                LaunchTiming.Log(_log, "batch-files-handed-off", $"{batchFiles.Count} files");
                Shutdown(0);
                return;
            }

            batchInbox = inbox;
        }

        // With window reuse on, one file goes to the window that's already open, and this launch ends.
        // Peek, the CLI verbs and listen mode never get here with a single plain path.
        if (e.Args.Length == 1 &&
            TryResolveArgPath(e.Args[0], out var handOffPath) &&
            SettingsService.Instance.GetBool(Keys.ReuseWindow, false) &&
            SingleInstanceService.TryHandOff(handOffPath))
        {
            LaunchTiming.Log(_log, "handed-off-to-open-window");
            Shutdown(0);
            return;
        }

        var info = AppInfo.Current;
        _log.LogInformation("Images {Version} starting — {Runtime} on {Os}",
            info.DisplayVersion, info.RuntimeDescription, info.OsDescription);
        if (AppStorage.PortableState == PortableDataState.FolderNotWritable)
            _log.LogWarning("portable.txt is beside Images.exe but {Folder} can't be written; using the usual data folder",
                System.IO.Path.Combine(AppContext.BaseDirectory, "Data"));
        else if (AppStorage.OlderCopyDataFolder is { } olderCopyData)
            _log.LogWarning("This portable copy was unpacked inside an older one; that copy's data is still in {Folder}", olderCopyData);

        // V15-09 + V02-06 + V02-07: fatal-exception channels go through both the structured
        // logger (for day-to-day diagnostics via Serilog rolling file) AND CrashLog (for the
        // plain-text dump + minidump + user-facing "Copy details" dialog). CrashLog is the
        // user-actionable surface; Log.For<App>() is the forensic surface.
        DispatcherUnhandledException += (_, args) =>
        {
            // The runtime hands an unhandled dispatcher exception on to the AppDomain handler,
            // which must not log and dump the same crash a second time.
            _reportedCrash = args.Exception;
            args.Handled = ReportDispatcherUnhandledException(
                args.Exception,
                ex => _log.LogCritical(ex, "DispatcherUnhandledException"),
                ex => CrashLog.Append("DispatcherUnhandledException", ex),
                CrashLog.TryWriteMiniDump,
                CrashDialog.Show,
                Log.Shutdown);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            if (!ShouldReportAppDomainException(ex, _reportedCrash))
            {
                Log.Shutdown();
                return;
            }

            _log.LogCritical(ex, "AppDomain.UnhandledException (IsTerminating={IsTerminating})", args.IsTerminating);
            CrashLog.Append("AppDomain.UnhandledException", ex, $"IsTerminating={args.IsTerminating}");
            if (args.IsTerminating)
            {
                CrashLog.TryWriteMiniDump();
                Log.Shutdown(); // flush Serilog buffers before the runtime tears us down
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _log.LogError(args.Exception, "TaskScheduler.UnobservedTaskException");
            CrashLog.Append("TaskScheduler.UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        // Registered first so a failure loading the native codecs is reported. Antivirus sometimes
        // quarantines that library; say which file instead of dying without a word.
        CodecRuntimeStatus codecStatus;
        try
        {
            codecStatus = CodecRuntime.Configure();
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or TypeInitializationException or
                                       FileNotFoundException or EntryPointNotFoundException)
        {
            var file = MissingNativeFileName(ex) ?? "Magick.Native";
            _log.LogCritical(ex, "Codec runtime could not load {File}", file);
            CrashLog.Append("CodecRuntime.Configure", ex, $"MissingFile={file}");
            MessageBox.Show(
                Strings.Format(nameof(Strings.StartupNativeLibraryMissingFormat), file),
                "Images",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Log.Shutdown();
            Shutdown(1);
            return;
        }

        _log.LogInformation("Codec runtime: {MagickStatus}; {DocumentStatus}; GhostscriptDirectory={GhostscriptDirectory}",
            codecStatus.MagickStatus,
            codecStatus.DocumentStatus,
            codecStatus.GhostscriptDirectory ?? "(none)");
        if (codecStatus.GhostscriptRejection is not null)
            _log.LogWarning("Ghostscript passed over: {Reason}", codecStatus.GhostscriptRejection);

        var nativeVersions = NativeRuntimeVersionService.Current;
        _log.LogInformation(
            "Native runtime versions: MagickNET={MagickNetVersion}; ImageMagick={ImageMagickVersion}; SQLite={SqliteVersion}",
            nativeVersions.MagickNetVersion,
            nativeVersions.ImageMagickVersion,
            nativeVersions.SqliteVersion);
        foreach (var warning in NativeRuntimeVersionService.BuildStartupWarnings(nativeVersions))
            _log.LogWarning("Native runtime version warning: {Warning}", warning);

        var magickPolicy = MagickSecurityPolicy.Inspect(codecStatus.GhostscriptAvailable, codecStatus.GhostscriptSource);
        _log.LogInformation("Magick.NET security policy: {Policy}; ResourceLimits={ResourceLimits}; BlockedWriteTargets={BlockedWriteTargets}",
            magickPolicy.EnforcementText,
            magickPolicy.ResourceLimitSummary,
            magickPolicy.BlockedWriteSummary);
        var jpegTranStatus = JpegTranRuntime.Inspect();
        _log.LogInformation("JPEG transform runtime: {Status}; Path={Path}",
            jpegTranStatus.StatusText,
            jpegTranStatus.ExecutablePath ?? "(none)");

        Exit += (_, _) =>
        {
            _catalogWatch?.Dispose();
            WatchFolderHost.Stop();
            _singleInstance?.Dispose();
            _batchHost?.Dispose();
            _ = PhotoTextIndexer.Shared.Stop();
            Log.Shutdown();
        };

        // I-05: apply persisted locale before any UI is created so x:Static bindings
        // resolve against the chosen culture from the first paint.
        var localeOverride = Environment.GetEnvironmentVariable(LayoutDirection.LocaleOverrideVariable);
        var persistedLocale = string.IsNullOrWhiteSpace(localeOverride)
            ? SettingsService.Instance.GetString(Keys.Locale, string.Empty)
            : localeOverride.Trim();
        if (!string.IsNullOrEmpty(persistedLocale))
        {
            try
            {
                Strings.Culture = new CultureInfo(persistedLocale);
                _log.LogInformation("Locale override applied: {Locale}", persistedLocale);
            }
            catch (CultureNotFoundException ex)
            {
                _log.LogWarning(ex, "Persisted locale '{Locale}' is invalid — falling back to system default", persistedLocale);
            }
        }

        // I-03: an RTL UI culture mirrors every window's chrome; picture surfaces stay LeftToRight.
        if (LayoutDirection.IsRightToLeft(Strings.Culture ?? CultureInfo.CurrentUICulture))
        {
            var mirrored = LayoutDirection.MirrorChrome(Resources, typeof(App).Assembly);
            _log.LogInformation("Right-to-left layout applied to {Count} window types", mirrored);
        }

        ThemeService.Initialize(this, SettingsService.Instance);
        WindowCaptureGuard.Initialize(SettingsService.Instance.GetBool(Keys.ExcludeFromCapture, false));

        if (batchFiles is not null && batchInbox is not null)
        {
            var batch = new BatchProcessorWindow();
            MainWindow = batch;
            foreach (var file in batchFiles)
                batch.AddSource(file);
            batchInbox.Attach(path => batch.Dispatcher.InvokeAsync(() => batch.AddSource(path)));
            batch.Show();
            LaunchTiming.Log(_log, "batch-window-shown", $"{batchFiles.Count} files");
            return;
        }

        // V140-244: while the main window is built, so a decoder is waiting when the first picture
        // opens. Started after Show, the open came first and waited for a process of its own.
        _ = Task.Run(DecodeHostPool.WarmViewHost);
        var window = new MainWindow();
        var uiaBackground = IsUiaBackgroundLaunch(e.Args);
        if (uiaBackground)
            window.PrepareUiaBackground();
        LaunchTiming.Log(_log, "main-window-created");
        EventHandler? firstFrame = null;
        firstFrame = (_, _) =>
        {
            window.ContentRendered -= firstFrame;
            LaunchTiming.Log(_log, "main-window-content-rendered");
        };
        window.ContentRendered += firstFrame;

        // V20-32: `--peek <path>` enters chromeless preview mode (PowerToys Peek invocation
        // contract). Two-token form is the canonical PowerToys shape. Any non-peek single-path
        // argv falls through to the regular OpenPath flow below. Show() is deferred until after
        // EnterPeekMode rewires WindowStyle so the very first paint is borderless.
        if (TryResolvePeekArgs(e.Args, out var peekPath))
        {
            window.EnterPeekMode(peekPath);
            LaunchTiming.Log(_log, "peek-window-prepared", Path.GetExtension(peekPath));
            window.Show();
            LaunchTiming.Log(_log, "peek-window-shown", Path.GetExtension(peekPath));
            return;
        }

        // V20-31: `--listen <port>` / `-l <port>` starts a loopback TCP listener that accepts
        // file paths for live open/refresh. Parse before Show so the indicator is visible from
        // the first paint. Remaining non-flag args still go through the normal OpenPath flow.
        int? listenPort = null;
        var resolvedPaths = new List<string>();
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (string.Equals(e.Args[i], "--uia-background", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if ((string.Equals(e.Args[i], "-l", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(e.Args[i], "--listen", StringComparison.OrdinalIgnoreCase))
                && i + 1 < e.Args.Length)
            {
                if (int.TryParse(e.Args[i + 1], out var port) && port > 0 && port <= 65535)
                    listenPort = port;
                i++;
            }
            else if (TryResolveArgPath(e.Args[i], out var r))
            {
                resolvedPaths.Add(r);
            }
        }

        // Ask the Explorer window the file came from how it's sorted while the main window starts.
        var explorerSort = resolvedPaths.Count == 1 && !uiaBackground && SettingsService.Instance.GetBool(Keys.FollowExplorerSort, true)
            ? ExplorerViewOrderService.ReadAsync(Path.GetDirectoryName(resolvedPaths[0]) ?? resolvedPaths[0])
            : null;

        window.Show();
        LaunchTiming.Log(_log, "main-window-shown");

        // Always answer, so turning reuse on in Settings works without a restart.
        if (!uiaBackground)
            _singleInstance = SingleInstanceService.Listen(
                path => window.Dispatcher.InvokeAsync(() => window.AcceptHandedOffPath(path)).Task,
                open: path => window.Dispatcher.InvokeAsync(() => window.OpenHandedOffPath(path)).Task);

        _ = Task.Run(EmailShareService.PruneOldDrafts);
        _ = Task.Run(() => LeftoverTidyService.CleanWorkFolders(LeftoverTidyService.TempRoot, DateTimeOffset.UtcNow));
        _ = Task.Run(() => new LocalDataStoreRegistry().PruneExpiredPrivacyResets());
        _ = Task.Run(() => NetworkEgressService.LoadPersistedEntries());
        if (!uiaBackground)
        {
            _catalogWatch = new CatalogWatchService();
            _ = BackgroundTaskTracker.Queue("catalog-scan-on-start", () => _catalogWatch.StartAsync());
            if (SettingsService.Instance.GetBool(Keys.PhotoTextIndex, false))
                _ = PhotoTextIndexer.Shared.Start();
            _ = BackgroundTaskTracker.Queue("watch-folders-on-start", () => Task.Run(() => WatchFolderHost.Apply(SettingsService.Instance)));
        }

        if (listenPort is not null)
        {
            window.StartListenMode(listenPort.Value);
            LaunchTiming.Log(_log, "listen-mode-started", $"port={listenPort.Value}");
        }

        if (resolvedPaths.Count > 1)
        {
            window.OpenPathList(resolvedPaths);
            LaunchTiming.Log(_log, "argv-multi-open-complete", $"{resolvedPaths.Count} files");
        }
        else if (resolvedPaths.Count == 1)
        {
            window.OpenPath(resolvedPaths[0], ExplorerViewOrderService.TryGet(explorerSort));
            LaunchTiming.Log(_log, "argv-open-complete", Path.GetExtension(resolvedPaths[0]));
        }
        else if (listenPort is null && !uiaBackground)
        {
            // RD-09: opt-in session restore — with no file passed on launch, reopen the last
            // image (its folder position follows). Missing file falls back to the empty state.
            var settings = SettingsService.Instance;
            if (settings.GetBool(Keys.RestoreLastSession, false))
            {
                var last = settings.GetString(Keys.LastImagePath, string.Empty);
                // Route the persisted path through the same guard as argv (the settings DB is
                // user-writable): rejects device-namespace shapes and canonicalizes before open.
                if (!string.IsNullOrWhiteSpace(last) && TryResolveArgPath(last, out var safeLast))
                {
                    window.OpenPath(safeLast);
                    LaunchTiming.Log(_log, "session-restore-open", Path.GetExtension(safeLast));
                }
            }
        }
    }

    /// <summary>
    /// V20-32: matches `--peek &lt;path&gt;` exactly (two argv tokens, exact-match flag,
    /// case-insensitive). Resolves the path through the same canonicalizer the regular open
    /// path uses so device-namespace shapes are rejected before downstream consumption.
    /// </summary>
    internal static bool TryResolvePeekArgs(string[] args, out string resolved)
    {
        resolved = string.Empty;
        // Exact two-token contract: `--peek <path>`. Trailing junk (e.g. a third token) means
        // someone's passing flags we don't understand and we should NOT silently treat the
        // launch as a peek invocation — fall through to regular argv handling instead.
        if (args.Length != 2) return false;
        if (!string.Equals(args[0], "--peek", StringComparison.OrdinalIgnoreCase)) return false;
        return TryResolveArgPath(args[1], out resolved);
    }

    internal static bool IsUiaBackgroundLaunch(string[] args) =>
        args.Any(arg => string.Equals(arg, "--uia-background", StringComparison.OrdinalIgnoreCase));

    internal static bool TryResolveArgPath(string raw, out string resolved)
    {
        resolved = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        // Reject device-namespace / UNC-style / registry-ish shapes before any Path API touches them.
        if (DevicePath.IsDeviceNamespace(raw))
            return false;

        string full;
        try { full = System.IO.Path.GetFullPath(raw); }
        catch { return false; }

        // GetFullPath resolves "..\..\whatever" into a canonical absolute path.
        // The File.Exists check then pins the outcome to a real file on disk;
        // the viewer's charter is to display a single image, not enumerate a tree.
        if (!System.IO.File.Exists(full)) return false;

        resolved = full;
        return true;
    }

    private static Exception? _reportedCrash;

    /// <summary>False when the dispatcher handler already reported this exception (or wraps it).</summary>
    internal static bool ShouldReportAppDomainException(Exception? exception, Exception? alreadyReported)
        => alreadyReported is null ||
           exception is null ||
           !(ReferenceEquals(exception, alreadyReported) || ReferenceEquals(exception.InnerException, alreadyReported));

    /// <summary>The first "*.dll" named anywhere in the exception chain, or null.</summary>
    internal static string? MissingNativeFileName(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            var match = System.Text.RegularExpressions.Regex.Match(current.Message, @"[\w.\-]+\.dll", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (match.Success)
                return match.Value;
        }

        return null;
    }

    internal static bool ReportDispatcherUnhandledException(
        Exception exception,
        Action<Exception> logException,
        Action<Exception> appendCrashLog,
        Func<string?> writeMiniDump,
        Action<Exception, string?> showCrashDialog,
        Action flushLogs)
    {
        try
        {
            logException(exception);
            appendCrashLog(exception);
            var dumpPath = writeMiniDump();
            showCrashDialog(exception, dumpPath);
        }
        finally
        {
            flushLogs();
        }

        return false;
    }
}
