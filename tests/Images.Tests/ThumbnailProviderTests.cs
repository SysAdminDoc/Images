using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Images.Services;
using Microsoft.Win32;

namespace Images.Tests;

/// <summary>Points the process's HKEY_CURRENT_USER at a scratch key, so nothing else may run alongside.</summary>
[CollectionDefinition("ThumbnailProviderRegistry", DisableParallelization = true)]
public sealed class ThumbnailProviderRegistryCollection;

[Collection("ThumbnailProviderRegistry")]
public sealed class ThumbnailProviderTests
{
    private const string ClsidText = "{D9F3348D-983A-41F2-9EF7-5EF418A4D2A4}";
    private const string HandlerKey = @"ShellEx\{e357fccd-a995-4576-b01f-234630154e96}";
    private const string ForeignHandler = "{11111111-2222-3333-4444-555555555555}";
    private static readonly IntPtr HkeyCurrentUser = unchecked((IntPtr)(int)0x80000001);

    // The handler starts the Images.DecodeHost.exe in its own folder, as it does in an install, so
    // the copy built beside the tests is run from the decode host's build folder.
    private static readonly Lazy<string?> ProviderBesideHost = new(() =>
    {
        var built = Path.Combine(AppContext.BaseDirectory, "Images.ThumbnailProvider.dll");
        if (!File.Exists(built))
            return null;
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Release";
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Images.sln")))
            root = root.Parent;
        var hostDirectory = Path.Combine(
            root?.FullName ?? throw new DirectoryNotFoundException("Could not locate the Images repository root."),
            "src", "Images.DecodeHost", "bin", configuration, "net10.0-windows10.0.22621.0");
        Assert.True(File.Exists(Path.Combine(hostDirectory, DecodeHostPool.HostFileName)), $"The decode host was not built in {hostDirectory}.");
        var target = Path.Combine(hostDirectory, "Images.ThumbnailProvider.dll");
        File.Copy(built, target, overwrite: true);
        // The decoder runs in the offline container, which can read only what Images opened to it in
        // its program folder; Images does this for a portable copy the first time it starts a decoder.
        OfflineSandbox.AllowProgramFolder(Path.Combine(hostDirectory, DecodeHostPool.HostFileName), AppStorage.PortableDataFolderName,
            System.Security.AccessControl.FileSystemRights.ReadAndExecute);
        return target;
    });

    private static string DllPath => ProviderBesideHost.Value
        ?? throw new InvalidOperationException("Images.ThumbnailProvider.dll wasn't built.");

    [Fact]
    public void RegistrationClaimsOnlyUnhandledExtensionsAndRemovalPutsTheRegistryBack()
    {
        var install = Export<DllInstallFunction>("DllInstall");
        var scratchName = @"Software\Images.Tests\" + Guid.NewGuid().ToString("N");
        try
        {
            using var scratch = Registry.CurrentUser.CreateSubKey(scratchName);
            // Another program already makes .psd thumbnails here, so both steps must leave it alone.
            using (var foreign = scratch.CreateSubKey(@"Software\Classes\.psd\" + HandlerKey))
                foreign.SetValue("", ForeignHandler);
            var before = Snapshot(scratch);

            Assert.Equal(0, RegOverridePredefKey(HkeyCurrentUser, scratch.Handle.DangerousGetHandle()));
            List<string> claimed;
            try
            {
                Assert.Equal(0, install(1, "user"));

                using var classes = scratch.OpenSubKey(@"Software\Classes")!;
                claimed = classes.GetSubKeyNames()
                    .Where(name => name.StartsWith('.') &&
                        string.Equals(classes.OpenSubKey($@"{name}\{HandlerKey}")?.GetValue("") as string, ClsidText, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                Assert.Equal(ForeignHandler, classes.OpenSubKey($@".psd\{HandlerKey}")?.GetValue(""));
                Assert.Equal(DllPath, classes.OpenSubKey($@"CLSID\{ClsidText}\InprocServer32")?.GetValue("") as string, ignoreCase: true);
                Assert.Equal("Apartment", classes.OpenSubKey($@"CLSID\{ClsidText}\InprocServer32")?.GetValue("ThreadingModel"));

                Assert.Equal(0, install(0, "user"));
            }
            finally
            {
                RegOverridePredefKey(HkeyCurrentUser, IntPtr.Zero);
            }

            // .psb has no codec or handler on a stock Windows, so it is always one of them.
            Assert.Contains(".psb", claimed);
            Assert.DoesNotContain(".psd", claimed);
            Assert.Equal(before, WithoutAssociationChangeCounter(Snapshot(scratch)));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(scratchName, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void ThumbnailIsTheDecodeHostsPictureAndABrokenFileFailsWithoutStallingTheNext()
    {
        var psd = Path.Combine(AppContext.BaseDirectory, "Fixtures", "codec-corpus", "20110626_213900.psd");
        var expected = DecodeHostServer.Decode(new DecodeHostRequest(psd, 256, 0));

        var first = GetThumbnail(psd, 256);
        Assert.Equal(0, first.Result);
        Assert.Equal((expected.Width, expected.Height), (first.Width, first.Height));
        Assert.Equal(expected.Pixels, first.Pixels);

        var broken = Path.Combine(Path.GetTempPath(), $"images-thumb-{Guid.NewGuid():N}.psd");
        File.WriteAllBytes(broken, Enumerable.Range(0, 4096).Select(i => (byte)(i * 37)).ToArray());
        try
        {
            var watch = Stopwatch.StartNew();
            var failed = GetThumbnail(broken, 256);
            Assert.True(failed.Result < 0, $"A broken file gave 0x{failed.Result:X8}.");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"A broken file took {watch.Elapsed}.");
        }
        finally
        {
            File.Delete(broken);
        }

        var again = GetThumbnail(psd, 128);
        Assert.Equal(0, again.Result);
        Assert.Equal(128, Math.Max(again.Width, again.Height));
    }

    // V140-251: PostScript named .tga (a claimed extension) gets no thumbnail, a claimed format still
    // does, and the decoder child's job lets it start no process of its own.
    [Fact]
    public void PostScriptNamedAsAClaimedFormat_GetsNoThumbnail_AndTheDecoderMayStartNoProcess()
    {
        var disguised = Path.Combine(Path.GetTempPath(), $"images-thumb-{Guid.NewGuid():N}.tga");
        File.WriteAllText(disguised, "%!PS-Adobe-3.0\n0 0 moveto 100 100 lineto stroke showpage\n");
        try
        {
            var refused = GetThumbnail(disguised, 128);
            Assert.True(refused.Result < 0, $"PostScript named .tga gave 0x{refused.Result:X8}.");
        }
        finally
        {
            File.Delete(disguised);
        }

        var psd = Path.Combine(AppContext.BaseDirectory, "Fixtures", "codec-corpus", "20110626_213900.psd");
        Assert.Equal(0, GetThumbnail(psd, 64).Result);

        // The provider keeps its child between thumbnails, so its job is open in this process now.
        var jobs = DecodeHostJobLimits();
        Assert.NotEmpty(jobs);
        Assert.All(jobs, job =>
        {
            Assert.True((job.Flags & JobLimitActiveProcess) != 0, $"A decoder job has limit flags 0x{job.Flags:X}.");
            Assert.Equal(1u, job.ActiveProcessLimit);
        });
    }

    // V140-322: the provider's decoder runs in Images' offline AppContainer with no capabilities.
    [Fact]
    public void ProvidersDecoderRunsInTheOfflineContainer_WithNoCapabilities()
    {
        var psd = Path.Combine(AppContext.BaseDirectory, "Fixtures", "codec-corpus", "20110626_213900.psd");
        var hostFolder = Path.GetDirectoryName(DllPath)!;
        // Other tests' pools start decoders from the same folder, a slide host outside the container
        // among them. End this process's, so the one left after the thumbnail is the provider's own:
        // it starts its child again when the old one is gone.
        foreach (var id in OwnDecodeHosts(hostFolder))
        {
            try
            {
                using var stray = Process.GetProcessById(id);
                stray.Kill();
                stray.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            {
            }
        }

        Assert.Equal(0, GetThumbnail(psd, 64).Result);

        var hosts = OwnDecodeHosts(hostFolder)
            .Select(id => (Id: id, Token: ContainerToken(id)))
            .Where(host => host.Token is not null)
            .ToList();
        Assert.NotEmpty(hosts);
        Assert.All(hosts, host =>
        {
            var token = host.Token!.Value;
            Assert.True(token.IsAppContainer, $"Decoder {host.Id} isn't in an AppContainer.");
            Assert.Equal(0, token.Capabilities);
        });
    }

    private static (string ImagePath, bool IsAppContainer, int Capabilities)? ContainerToken(int processId)
    {
        const uint queryLimitedInformation = 0x1000, tokenQuery = 0x0008;
        const int tokenCapabilities = 30, tokenIsAppContainer = 29;
        var process = OpenProcess(queryLimitedInformation, false, processId);
        if (process == IntPtr.Zero)
            return null;
        try
        {
            var path = new char[1024];
            var length = path.Length;
            if (!QueryFullProcessImageName(process, 0, path, ref length) || !OpenProcessToken(process, tokenQuery, out var token))
                return null;
            try
            {
                var flag = new byte[4];
                var groups = new byte[4096];
                if (!GetTokenInformation(token, tokenIsAppContainer, flag, flag.Length, out _) ||
                    !GetTokenInformation(token, tokenCapabilities, groups, groups.Length, out _))
                    return null;
                return (new string(path, 0, length), BitConverter.ToInt32(flag) != 0, BitConverter.ToInt32(groups));
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, char[] name, ref int size);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, byte[] information, int length, out int returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private const uint JobLimitActiveProcess = 0x00000008;

    /// <summary>
    /// The limits of every job this process holds a handle to that has an Images.DecodeHost.exe in
    /// it: the provider's, and those of any decode host pool a test left running.
    /// </summary>
    private static List<(uint Flags, uint ActiveProcessLimit)> DecodeHostJobLimits()
    {
        const int basicProcessIdList = 3, extendedLimitInformation = 9;
        var found = new List<(uint, uint)>();
        var ids = new byte[8 + 8 * 64];
        var limits = new byte[144];
        // Handle values are multiples of four; asking a handle of another type for job information fails.
        for (var value = 4; value < 1 << 20; value += 4)
        {
            var handle = (IntPtr)value;
            if (!QueryInformationJobObject(handle, basicProcessIdList, ids, (uint)ids.Length, out _))
                continue;
            var count = Math.Min(BitConverter.ToInt32(ids, 4), 64);
            var holdsDecodeHost = Enumerable.Range(0, count)
                .Select(index => (int)BitConverter.ToInt64(ids, 8 + index * 8))
                .Any(IsDecodeHost);
            if (holdsDecodeHost && QueryInformationJobObject(handle, extendedLimitInformation, limits, (uint)limits.Length, out _))
                found.Add((BitConverter.ToUInt32(limits, 16), BitConverter.ToUInt32(limits, 40)));
        }

        return found;
    }

    // The decoders from folder that sit in a job this process holds, which only this process started.
    private static List<int> OwnDecodeHosts(string folder)
    {
        const int basicProcessIdList = 3;
        var found = new List<int>();
        var ids = new byte[8 + 8 * 64];
        for (var value = 4; value < 1 << 20; value += 4)
        {
            if (!QueryInformationJobObject((IntPtr)value, basicProcessIdList, ids, (uint)ids.Length, out _))
                continue;
            var count = Math.Min(BitConverter.ToInt32(ids, 4), 64);
            found.AddRange(Enumerable.Range(0, count)
                .Select(index => (int)BitConverter.ToInt64(ids, 8 + index * 8))
                .Where(id => IsDecodeHost(id) && ContainerToken(id) is { } token &&
                    string.Equals(Path.GetDirectoryName(token.ImagePath), folder, StringComparison.OrdinalIgnoreCase)));
        }

        return found.Distinct().ToList();
    }

    private static bool IsDecodeHost(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return string.Equals(process.ProcessName, Path.GetFileNameWithoutExtension(DecodeHostPool.HostFileName), StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static (int Result, int Width, int Height, byte[] Pixels) GetThumbnail(string path, uint size)
    {
        var getClassObject = Export<DllGetClassObjectFunction>("DllGetClassObject");
        var clsid = new Guid(ClsidText);
        var factoryId = typeof(IClassFactory).GUID;
        Assert.Equal(0, getClassObject(ref clsid, ref factoryId, out var factoryPointer));
        var factory = (IClassFactory)Marshal.GetObjectForIUnknown(factoryPointer);
        Marshal.Release(factoryPointer);

        var initializeId = typeof(IInitializeWithStream).GUID;
        Assert.Equal(0, factory.CreateInstance(IntPtr.Zero, ref initializeId, out var providerPointer));
        var provider = Marshal.GetObjectForIUnknown(providerPointer);
        Marshal.Release(providerPointer);

        Assert.Equal(0, SHCreateStreamOnFileEx(path, StgmReadDenyWrite, 0, false, IntPtr.Zero, out var stream));
        try
        {
            Assert.Equal(0, ((IInitializeWithStream)provider).Initialize(stream, 0));
        }
        finally
        {
            Marshal.Release(stream);
        }

        var result = ((IThumbnailProvider)provider).GetThumbnail(size, out var bitmap, out _);
        Marshal.ReleaseComObject(provider);
        if (result < 0)
            return (result, 0, 0, []);

        try
        {
            var info = new BitmapInfo();
            Assert.NotEqual(0, GetObject(bitmap, Marshal.SizeOf<BitmapInfo>(), ref info));
            var height = Math.Abs(info.Height);
            var pixels = new byte[info.WidthBytes * height];
            Marshal.Copy(info.Bits, pixels, 0, pixels.Length);
            return (result, info.Width, height, pixels);
        }
        finally
        {
            DeleteObject(bitmap);
        }
    }

    private static T Export<T>(string name) where T : Delegate
    {
        if (ProviderBesideHost.Value is null)
            Assert.Skip("Images.ThumbnailProvider.dll wasn't built; it needs the MSVC x64 tools.");
        return Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(NativeLibrary.Load(DllPath), name));
    }

    private static List<string> Snapshot(RegistryKey key)
    {
        var lines = new List<string>();
        void Walk(RegistryKey current, string path)
        {
            foreach (var value in current.GetValueNames().Order(StringComparer.OrdinalIgnoreCase))
                lines.Add($"{path}|{value}={current.GetValue(value)}");
            foreach (var name in current.GetSubKeyNames().Order(StringComparer.OrdinalIgnoreCase))
            {
                lines.Add($"{path}\\{name}");
                using var child = current.OpenSubKey(name)!;
                Walk(child, $"{path}\\{name}");
            }
        }

        Walk(key, "");
        return lines;
    }

    private const string ExplorerKey = @"\Software\Microsoft\Windows\CurrentVersion\Explorer";

    // Install and removal call SHChangeNotify(SHCNE_ASSOCCHANGED) so Explorer rereads the handlers,
    // and Windows counts each call in HKCU's Explorer\GlobalAssocChangedCounter. That value is
    // Windows' own, so it and the keys made only to hold it are left out; any other key or value the
    // provider leaves still fails the comparison.
    private static List<string> WithoutAssociationChangeCounter(List<string> lines)
    {
        var kept = lines
            .Where(line => !line.StartsWith(ExplorerKey + "|GlobalAssocChangedCounter=", StringComparison.OrdinalIgnoreCase))
            .ToList();
        for (var key = ExplorerKey; key.LastIndexOf('\\') > 0; key = key[..key.LastIndexOf('\\')])
        {
            var holdsMore = kept.Any(line => line.Length > key.Length &&
                line.StartsWith(key, StringComparison.OrdinalIgnoreCase) &&
                line[key.Length] is '\\' or '|');
            if (holdsMore)
                break;
            kept.RemoveAll(line => string.Equals(line, key, StringComparison.OrdinalIgnoreCase));
        }
        return kept;
    }

    private const uint StgmReadDenyWrite = 0x20;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DllInstallFunction(int install, [MarshalAs(UnmanagedType.LPWStr)] string commandLine);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DllGetClassObjectFunction(ref Guid clsid, ref Guid iid, out IntPtr factory);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public IntPtr Bits;
    }

    [DllImport("advapi32.dll")]
    private static extern int RegOverridePredefKey(IntPtr key, IntPtr newKey);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(IntPtr job, int informationClass, byte[] information, uint length, out uint returnLength);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateStreamOnFileEx(string file, uint mode, uint attributes, bool create, IntPtr template, out IntPtr stream);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static extern int GetObject(IntPtr handle, int size, ref BitmapInfo info);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IClassFactory
    {
        [PreserveSig]
        int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance);

        [PreserveSig]
        int LockServer(bool lockServer);
    }

    [ComImport, Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IInitializeWithStream
    {
        [PreserveSig]
        int Initialize(IntPtr stream, uint mode);
    }

    [ComImport, Guid("e357fccd-a995-4576-b01f-234630154e96"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IThumbnailProvider
    {
        [PreserveSig]
        int GetThumbnail(uint size, out IntPtr bitmap, out int alphaType);
    }
}
