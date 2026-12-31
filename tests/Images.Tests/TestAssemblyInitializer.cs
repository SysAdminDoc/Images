using System.IO;
using System.Runtime.CompilerServices;
using Images.Services;

namespace Images.Tests;

internal static class TestAssemblyInitializer
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        DecodeHostPool.AllowInProcessDecodeForTests = true;
        IsolateAppData();
        CodecRuntime.Configure();
    }

    // Tests build real windows and services. Without this they'd rewrite the settings, catalog and
    // recovery log of an Images install on the same account.
    private static void IsolateAppData()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("IMAGES_DATA_ROOT")))
            return;

        var parent = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Images.Tests.Data"));
        foreach (var old in parent.GetDirectories().Where(dir => dir.CreationTimeUtc < DateTime.UtcNow.AddDays(-1)))
        {
            try { old.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var root = parent.CreateSubdirectory($"{Environment.ProcessId}-{DateTime.UtcNow.Ticks}");
        Environment.SetEnvironmentVariable("IMAGES_DATA_ROOT", root.FullName);
    }
}
