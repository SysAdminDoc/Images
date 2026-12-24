using System.Globalization;
using System.IO;
using ImageMagick;
using Microsoft.Extensions.Logging;
using NTwain;
using NTwain.Data;

namespace Images.Services;

public sealed record ScanSource(string Name, string Manufacturer, string ProductFamily);

public enum ScanStatus { Scanned, Canceled, NoScannerSoftware, NoSources, Failed }

/// <param name="Image">The page as the driver handed it over (a BMP stream for a native transfer).</param>
public sealed record ScanResult(ScanStatus Status, byte[]? Image = null, string? Message = null);

/// <summary>
/// V30-24: scans one page from a TWAIN source through the 64-bit data source manager
/// (TWAINDSM.dll). Each call opens its own session on NTwain's internal message loop and closes
/// it again, so a stuck driver never holds the viewer. No scanner software means
/// <see cref="ScanStatus.NoScannerSoftware"/>, never an exception.
/// Built on NTwain by soukoku (MIT, https://github.com/soukoku/ntwain).
/// </summary>
public static class ScanService
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(ScanService));
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(10);

    /// <summary>True when the 64-bit TWAIN data source manager is installed.</summary>
    public static bool ScannerSoftwareInstalled
    {
        get
        {
            PlatformInfo.Current.PreferNewDSM = true;
            return PlatformInfo.Current.IsSupported && PlatformInfo.Current.DsmExists;
        }
    }

    /// <summary>The TWAIN sources the data source manager knows, or none when it isn't installed.</summary>
    public static IReadOnlyList<ScanSource> ListSources()
    {
        if (!ScannerSoftwareInstalled)
            return [];
        var session = NewSession();
        try
        {
            if (session.Open() != ReturnCode.Success)
                return [];
            return session.GetSources()
                .Select(source => new ScanSource(source.Name, source.Manufacturer, source.ProductFamily))
                .ToList();
        }
        finally
        {
            Close(session, null);
        }
    }

    /// <summary>
    /// Scans one page from <paramref name="sourceName"/> (the default source when null). With
    /// <paramref name="showDriverUi"/> the driver's own dialog sets resolution and area; without it
    /// the source scans with its current settings.
    /// </summary>
    public static Task<ScanResult> ScanAsync(string? sourceName, bool showDriverUi, IntPtr owner, CancellationToken cancellationToken = default)
        => Task.Run(() => Scan(sourceName, showDriverUi, owner, cancellationToken), cancellationToken);

    private static ScanResult Scan(string? sourceName, bool showDriverUi, IntPtr owner, CancellationToken cancellationToken)
    {
        if (!ScannerSoftwareInstalled)
            return new ScanResult(ScanStatus.NoScannerSoftware);

        var session = NewSession();
        DataSource? source = null;
        byte[]? image = null;
        string? error = null;
        using var done = new ManualResetEventSlim();
        session.TransferReady += (_, e) =>
        {
            // One page per scan; a feeder with more pages stops after the first.
            if (cancellationToken.IsCancellationRequested || image is not null)
                e.CancelAll = true;
        };
        session.DataTransferred += (_, e) =>
        {
            try
            {
                using var stream = e.GetNativeImageStream();
                if (stream is null)
                    return;
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                image ??= copy.ToArray();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
            {
                error = ex.Message;
            }
        };
        session.TransferError += (_, e) => error = e.Exception?.Message ?? e.ReturnCode.ToString();
        session.SourceDisabled += (_, _) => done.Set();

        try
        {
            var opened = session.Open();
            if (opened != ReturnCode.Success)
                return new ScanResult(ScanStatus.Failed, Message: opened.ToString());

            var sources = session.GetSources().ToList();
            if (sources.Count == 0)
                return new ScanResult(ScanStatus.NoSources);
            source = sourceName is null
                ? session.DefaultSource ?? sources[0]
                : sources.FirstOrDefault(candidate => string.Equals(candidate.Name, sourceName, StringComparison.Ordinal));
            if (source is null)
                return new ScanResult(ScanStatus.NoSources);

            var sourceOpened = source.Open();
            if (sourceOpened != ReturnCode.Success)
                return new ScanResult(ScanStatus.Failed, Message: sourceOpened.ToString());

            var enabled = source.Enable(showDriverUi ? SourceEnableMode.ShowUI : SourceEnableMode.NoUI, false, owner);
            if (enabled != ReturnCode.Success)
                return new ScanResult(ScanStatus.Failed, Message: enabled.ToString());

            var signaled = WaitHandle.WaitAny([done.WaitHandle, cancellationToken.WaitHandle], ScanTimeout);
            if (signaled != 0)
            {
                Log.LogInformation("Scan from {Source} {Outcome}", source.Name, signaled == 1 ? "canceled" : "timed out");
                return new ScanResult(ScanStatus.Canceled);
            }

            if (image is not null)
                return new ScanResult(ScanStatus.Scanned, image);
            return error is null ? new ScanResult(ScanStatus.Canceled) : new ScanResult(ScanStatus.Failed, Message: error);
        }
        finally
        {
            Close(session, source);
        }
    }

    /// <summary>Writes a scanned page as a PNG named for when it was scanned and returns its path.</summary>
    public static string Save(byte[] image, string folder, DateTime scannedAt)
    {
        Directory.CreateDirectory(folder);
        using var page = MagickSafeReader.Read(image, ".bmp");
        var stem = "Scan " + scannedAt.ToString("yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture);
        var path = Path.Combine(folder, stem + ".png");
        for (var n = 2; File.Exists(path); n++)
            path = Path.Combine(folder, $"{stem} ({n}).png");
        page.Write(path, MagickFormat.Png);
        return path;
    }

    private static TwainSession NewSession()
    {
        PlatformInfo.Current.PreferNewDSM = true;
        return new TwainSession(TWIdentity.CreateFromAssembly(DataGroups.Image, typeof(ScanService).Assembly));
    }

    // Steps the session back down to closed whatever state the driver left it in.
    private static void Close(TwainSession session, DataSource? source)
    {
        try
        {
            if (session.State > 4)
                session.ForceStepDown(4);
            if (source is { IsOpen: true })
                source.Close();
            if (session.IsDsmOpen)
                session.Close();
        }
        catch (Exception ex) when (ex is TwainStateException or InvalidOperationException)
        {
            Log.LogWarning(ex, "The TWAIN session did not close cleanly");
        }
    }
}
