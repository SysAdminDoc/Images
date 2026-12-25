using System.Collections.Concurrent;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// V140-233: <c>Images.exe --batch &lt;files&gt;</c> opens the batch window with those files.
/// Explorer runs a command verb once per selected file, so twenty selected photos start twenty
/// launches. The first one opens the batch window and answers on its own pipe; every later one
/// hands its files to it and exits, so the whole selection lands in one window.
/// </summary>
public static class BatchLaunch
{
    public const string Flag = "--batch";

    /// <summary>How long a launch keeps trying to reach the batch window another launch is opening.</summary>
    public static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(10);

    private static readonly ILogger Log = Images.Services.Log.Get(nameof(BatchLaunch));

    /// <summary>The batch window's pipe for this user in this sign-in session.</summary>
    public static string PipeName { get; } = SingleInstanceService.DefaultPipeName.Replace("Images.Open.", "Images.Batch.", StringComparison.Ordinal);

    public static bool IsBatchCommand(string[] args)
        => args.Length > 0 && string.Equals(args[0], Flag, StringComparison.OrdinalIgnoreCase);

    /// <summary>The files after <c>--batch</c> that exist, each once, in the order given.</summary>
    public static IReadOnlyList<string> Files(string[] args, Func<string, string?> resolve)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var arg in args.Skip(1))
        {
            if (resolve(arg) is { } path && seen.Add(path))
                files.Add(path);
        }

        return files;
    }

    /// <summary>
    /// Hands every file to the batch window another launch opened. True when it took all of them;
    /// the launch can then exit. Keeps trying while that window is still starting up.
    /// </summary>
    public static bool TryJoin(IReadOnlyList<string> files, string? pipeName = null, TimeSpan? timeout = null)
    {
        var name = pipeName ?? PipeName;
        var deadline = DateTime.UtcNow + (timeout ?? JoinTimeout);
        var index = 0;
        while (index < files.Count)
        {
            if (SingleInstanceService.TryHandOff(files[index], TimeSpan.FromSeconds(2), name))
            {
                index++;
                continue;
            }

            if (DateTime.UtcNow >= deadline)
            {
                Log.LogInformation("The batch window took {Taken} of {Count} files; opening another one", index, files.Count);
                return false;
            }

            Thread.Sleep(100);
        }

        return true;
    }

    /// <summary>
    /// Files handed over before the batch window exists wait here, and go straight to the window
    /// once <see cref="Attach"/> connects it.
    /// </summary>
    public sealed class Inbox
    {
        private readonly ConcurrentQueue<string> _waiting = new();
        private readonly object _gate = new();
        private Action<string>? _deliver;

        public bool Accept(string path)
        {
            lock (_gate)
            {
                if (_deliver is { } deliver)
                    deliver(path);
                else
                    _waiting.Enqueue(path);
            }

            return true;
        }

        public void Attach(Action<string> deliver)
        {
            lock (_gate)
            {
                while (_waiting.TryDequeue(out var path))
                    deliver(path);
                _deliver = deliver;
            }
        }
    }
}
