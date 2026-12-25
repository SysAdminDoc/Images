using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// Lets a second launch hand its file to the window that's already open. The pipe belongs to
/// this user and this sign-in session, and it carries one file path and a one-byte answer, nothing
/// else. A first instance that doesn't answer in time leaves the second one to start normally.
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    /// <summary>The whole hand-off, connect to answer, so a hung window can't hold up a launch.</summary>
    public static readonly TimeSpan HandOffTimeout = TimeSpan.FromMilliseconds(250);

    private const int MaxMessageBytes = 64 * 1024;
    private const byte Accepted = 1;
    private const byte Refused = 0;
    private const int ErrorFileNotFound = 2;

    private static readonly ILogger Log = Images.Services.Log.Get(nameof(SingleInstanceService));

    private readonly string _pipeName;
    private readonly Func<string, Task<bool>> _accept;
    private readonly Func<string, Task>? _open;
    private readonly CancellationTokenSource _stop = new();

    private SingleInstanceService(string pipeName, Func<string, Task<bool>> accept, Func<string, Task>? open)
    {
        _pipeName = pipeName;
        _accept = accept;
        _open = open;
    }

    /// <summary>The pipe name for this user in this sign-in session.</summary>
    public static string DefaultPipeName { get; } = BuildPipeName();

    /// <summary>
    /// Starts answering hand-offs. Null when another instance already answers.
    /// </summary>
    /// <param name="accept">Checks the path and says whether this window takes it. It has to be
    /// quick: the launch waits for this answer only <see cref="HandOffTimeout"/>.</param>
    /// <param name="open">Shows the path once the launch has its answer, so a picture that takes
    /// seconds to decode never makes the launch give up and open a second window.</param>
    public static SingleInstanceService? Listen(Func<string, Task<bool>> accept, string? pipeName = null, Func<string, Task>? open = null)
    {
        var name = pipeName ?? DefaultPipeName;
        NamedPipeServerStream first;
        try
        {
            // Taking the first instance here, not on a worker, means a launch right after this
            // returns already finds the window, and two windows can't both own the name.
            first = CreateServer(name, PipeOptions.FirstPipeInstance);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var service = new SingleInstanceService(name, accept, open);
        _ = Task.Run(() => service.ServeAsync(first));
        return service;
    }

    /// <summary>
    /// Sends <paramref name="path"/> to the open window. True only when it answered that it showed
    /// the file; then this launch can exit.
    /// </summary>
    public static bool TryHandOff(string path, TimeSpan? timeout = null, string? pipeName = null)
    {
        var name = pipeName ?? DefaultPipeName;
        var clock = Stopwatch.StartNew();
        var limit = timeout ?? HandOffTimeout;
        if (!PipeExists(name))
            return false;

        try
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            client.Connect(Remaining(clock, limit));

            // This launch came from a click, so it may bring the open window forward.
            if (GetNamedPipeServerProcessId(client.SafePipeHandle, out var serverProcess))
                AllowSetForegroundWindow(serverProcess);

            var message = Encoding.UTF8.GetBytes(path + "\n");
            if (message.Length > MaxMessageBytes)
                return false;
            client.Write(message);
            client.Flush();

            var answer = new byte[1];
            var read = client.ReadAsync(answer, 0, 1);
            return read.Wait(Remaining(clock, limit)) && read.Result == 1 && answer[0] == Accepted;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or AggregateException or ObjectDisposedException)
        {
            Log.LogInformation(ex, "Could not hand the file to the open window; starting normally");
            return false;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }

    private static NamedPipeServerStream CreateServer(string name, PipeOptions extra = PipeOptions.None)
        => new(
            name,
            PipeDirection.InOut,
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
                    // A launch that connected and hung up at once; wait for the next one.
                    Log.LogDebug(ex, "A launch hung up before its hand-off");
                    waiting.Dispose();
                    waiting = CreateServer(_pipeName);
                    continue;
                }

                // The next instance is waiting before this one answers, so several files opened
                // together never find the name missing between two answers.
                var connected = waiting;
                waiting = CreateServer(_pipeName);
                _ = AnswerAndCloseAsync(connected, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            Log.LogWarning(ex, "Stopped answering hand-offs; later launches open their own window");
        }
        finally
        {
            waiting.Dispose();
        }
    }

    private async Task AnswerAndCloseAsync(NamedPipeServerStream server, CancellationToken token)
    {
        await using (server.ConfigureAwait(false))
        {
            try
            {
                await AnswerAsync(server, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                Log.LogDebug(ex, "A launch hung up before its hand-off finished");
            }
        }
    }

    private async Task AnswerAsync(NamedPipeServerStream server, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));

        var buffer = new byte[MaxMessageBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await server.ReadAsync(buffer.AsMemory(length), deadline.Token).ConfigureAwait(false);
            if (read == 0)
                return;
            length += read;
            if (Array.IndexOf(buffer, (byte)'\n', length - read, read) >= 0)
                break;
        }

        var text = Encoding.UTF8.GetString(buffer, 0, length).TrimEnd('\n', '\r');
        var accepted = text.Length > 0 && text.IndexOf('\n') < 0 && await _accept(text).ConfigureAwait(false);
        await server.WriteAsync(new[] { accepted ? Accepted : Refused }, deadline.Token).ConfigureAwait(false);
        await server.FlushAsync(deadline.Token).ConfigureAwait(false);

        // The launch has its answer and can exit; the slow part happens after.
        if (accepted && _open is not null)
            await _open(text).ConfigureAwait(false);
    }

    private static int Remaining(Stopwatch clock, TimeSpan limit)
        => (int)Math.Max(1, (limit - clock.Elapsed).TotalMilliseconds);

    // WaitNamedPipe answers at once when no such pipe exists, where Connect would wait out its
    // whole timeout; a launch with nothing open shouldn't pay for that.
    private static bool PipeExists(string name)
        => WaitNamedPipe($@"\\.\pipe\{name}", 1) || Marshal.GetLastWin32Error() != ErrorFileNotFound;

    private static string BuildPipeName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return $"Images.Open.{identity.User?.Value ?? Environment.UserName}.{Process.GetCurrentProcess().SessionId}";
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "WaitNamedPipeW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitNamedPipe(string name, uint timeout);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
