using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// Zoom relative to fit and pan as a fraction of the fitted picture's on-screen width and height,
/// so two windows of different sizes show the same part of a photo.
/// </summary>
public readonly record struct SyncedView(double Scale, double PanX, double PanY)
{
    public bool IsValid =>
        double.IsFinite(Scale) && Scale is > 0 and <= 100 &&
        double.IsFinite(PanX) && Math.Abs(PanX) <= 1000 &&
        double.IsFinite(PanY) && Math.Abs(PanY) <= 1000;
}

/// <summary>
/// V30-32: keeps zoom and pan in step between Images windows on this PC. Each window with sync
/// on serves its own named pipe that only this user in this sign-in session can open, finds the
/// other windows by their pipe names and sends them one short line per change, newest first.
/// Nothing listens on a network port. Turning sync off in one window turns it off in the others.
/// </summary>
public sealed class ViewSyncService : IDisposable
{
    private const int MaxLineBytes = 256;
    private const string OffLine = "off";
    private static readonly TimeSpan PeerRefresh = TimeSpan.FromMilliseconds(500);
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(ViewSyncService));

    private readonly string _prefix;
    private readonly string _ownName;
    private readonly Action<SyncedView> _apply;
    private readonly Action _peerTurnedOff;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly object _gate = new();
    private readonly Dictionary<string, NamedPipeClientStream> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Task _sending;
    private SyncedView? _pending;
    // Zero means never; long.MinValue would wrap the elapsed-time subtraction negative.
    private long _lastDiscovery;
    private int _disposed;

    private ViewSyncService(string prefix, string ownId, Action<SyncedView> apply, Action peerTurnedOff)
    {
        _prefix = prefix;
        _ownName = prefix + ownId;
        _apply = apply;
        _peerTurnedOff = peerTurnedOff;
        var first = CreateServer(_ownName, PipeOptions.FirstPipeInstance);
        _ = Task.Run(() => ServeAsync(first));
        _sending = Task.Run(SendLoopAsync);
    }

    /// <summary>The pipe name prefix for this user in this sign-in session.</summary>
    public static string DefaultPrefix { get; } = BuildPrefix();

    /// <summary>
    /// Starts serving this window's pipe. <paramref name="apply"/> and <paramref name="peerTurnedOff"/>
    /// run on a worker thread.
    /// </summary>
    public static ViewSyncService Start(Action<SyncedView> apply, Action peerTurnedOff, string? prefix = null, string? ownId = null)
        => new(prefix ?? DefaultPrefix, ownId ?? Environment.ProcessId.ToString(CultureInfo.InvariantCulture), apply, peerTurnedOff);

    /// <summary>Queues this window's view for the others. Only the newest queued view is sent.</summary>
    public void Publish(SyncedView view)
    {
        if (!view.IsValid || Volatile.Read(ref _disposed) != 0)
            return;
        lock (_gate)
            _pending = view;
        _signal.Release();
    }

    /// <summary>Tells the other windows to turn sync off too, then stops.</summary>
    public async Task TurnOffAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        _stop.Cancel();
        try
        {
            await _sending.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        await Task.Run(() =>
        {
            RefreshPeers(force: true);
            SendToPeers(OffLine);
        }).ConfigureAwait(false);
        Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _stop.Cancel();
        lock (_gate)
        {
            foreach (var peer in _peers.Values)
                peer.Dispose();
            _peers.Clear();
        }
    }

    internal static string Format(SyncedView view)
        => string.Create(CultureInfo.InvariantCulture, $"v {view.Scale:R} {view.PanX:R} {view.PanY:R}");

    internal static bool TryParse(string line, out SyncedView view)
    {
        view = default;
        var parts = line.Split(' ');
        if (parts.Length != 4 || parts[0] != "v")
            return false;
        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var scale) ||
            !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var panX) ||
            !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var panY))
            return false;
        view = new SyncedView(scale, panX, panY);
        return view.IsValid;
    }

    private static NamedPipeServerStream CreateServer(string name, PipeOptions extra = PipeOptions.None)
        => new(
            name,
            PipeDirection.In,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | extra);

    private async Task ServeAsync(NamedPipeServerStream first)
    {
        var token = _stop.Token;
        var waiting = first;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await waiting.WaitForConnectionAsync(token).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    Log.LogDebug(ex, "A window hung up before it sent a view");
                    waiting.Dispose();
                    waiting = CreateServer(_ownName);
                    continue;
                }

                var connected = waiting;
                waiting = CreateServer(_ownName);
                _ = ReadPeerAsync(connected, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            Log.LogWarning(ex, "Stopped listening for synced views");
        }
        finally
        {
            waiting.Dispose();
        }
    }

    private async Task ReadPeerAsync(NamedPipeServerStream server, CancellationToken token)
    {
        await using (server.ConfigureAwait(false))
        {
            var buffer = new byte[MaxLineBytes];
            var length = 0;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var read = await server.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
                    if (read == 0)
                        return;
                    length += read;
                    int newline;
                    while ((newline = Array.IndexOf(buffer, (byte)'\n', 0, length)) >= 0)
                    {
                        Handle(Encoding.ASCII.GetString(buffer, 0, newline).TrimEnd('\r'));
                        length -= newline + 1;
                        Array.Copy(buffer, newline + 1, buffer, 0, length);
                    }
                    // A line longer than any real message: this is not one of ours.
                    if (length == buffer.Length)
                        return;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                Log.LogDebug(ex, "A synced window hung up");
            }
        }
    }

    private void Handle(string line)
    {
        if (line == OffLine)
            _peerTurnedOff();
        else if (TryParse(line, out var view))
            _apply(view);
    }

    private async Task SendLoopAsync()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            await _signal.WaitAsync(token).ConfigureAwait(false);
            SyncedView? view;
            lock (_gate)
            {
                view = _pending;
                _pending = null;
            }
            if (view is null)
                continue;
            RefreshPeers(force: false);
            SendToPeers(Format(view.Value));
        }
    }

    private void RefreshPeers(bool force)
    {
        var now = Stopwatch.GetTimestamp();
        if (!force && _lastDiscovery != 0 && Stopwatch.GetElapsedTime(_lastDiscovery, now) < PeerRefresh)
            return;
        _lastDiscovery = now;

        List<string> names;
        try
        {
            names = Directory.EnumerateFiles(@"\\.\pipe\")
                .Select(Path.GetFileName)
                .OfType<string>()
                .Where(name => name.StartsWith(_prefix, StringComparison.OrdinalIgnoreCase) &&
                               !string.Equals(name, _ownName, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.LogDebug(ex, "Could not list the other windows");
            return;
        }

        foreach (var name in names)
        {
            lock (_gate)
            {
                if (_peers.ContainsKey(name))
                    continue;
            }
            var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                client.Connect(100);
                lock (_gate)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        client.Dispose();
                        return;
                    }
                    _peers[name] = client;
                }
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                Log.LogDebug(ex, "Could not reach the window behind {Pipe}", name);
                client.Dispose();
            }
        }
    }

    private void SendToPeers(string line)
    {
        var bytes = Encoding.ASCII.GetBytes(line + "\n");
        KeyValuePair<string, NamedPipeClientStream>[] peers;
        lock (_gate)
            peers = _peers.ToArray();
        foreach (var (name, peer) in peers)
        {
            try
            {
                peer.Write(bytes);
                peer.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                Log.LogDebug(ex, "The window behind {Pipe} closed", name);
                peer.Dispose();
                lock (_gate)
                    _peers.Remove(name);
            }
        }
    }

    private static string BuildPrefix()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return $"Images.ViewSync.{identity.User?.Value ?? Environment.UserName}.{Process.GetCurrentProcess().SessionId}.";
    }
}
