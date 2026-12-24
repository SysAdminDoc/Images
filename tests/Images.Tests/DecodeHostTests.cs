using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

// Each test starts real Images.DecodeHost.exe children, built beside this project by its reference.
[Collection("TimingSensitive")]
public sealed class DecodeHostTests
{
    [Fact]
    public void Decode_GivesThePixelsReadingInProcessWould()
    {
        using var temp = TestDirectory.Create();
        var path = WritePicture(temp.Path, "pattern.png", 300, 200);
        using var pool = new DecodeHostPool(HostPath());

        var decoded = pool.Decode(path, 128);

        var expected = ReadInProcess(path, 128);
        Assert.Equal((128, 85), (decoded.Width, decoded.Height));
        Assert.Equal(expected, decoded.Bgra);
    }

    // The app host alone can't start: the SDK copies it, its deps and runtimeconfig beside a project
    // that references the host without its assembly, and every thumbnail then failed.
    [Theory]
    [InlineData("Images.DecodeHost.exe")]
    [InlineData("Images.DecodeHost.exe", "Images.DecodeHost.deps.json", "Images.DecodeHost.runtimeconfig.json")]
    [InlineData("Images.DecodeHost.exe", "Images.DecodeHost.dll", "Images.DecodeHost.deps.json")]
    public void FindHost_IgnoresACopyThatCannotStart(params string[] files)
    {
        using var temp = TestDirectory.Create();
        foreach (var file in files)
            File.WriteAllBytes(Path.Combine(temp.Path, file), [0]);

        Assert.Null(DecodeHostPool.FindHost(temp.Path));
    }

    [Fact]
    public void FindHost_UsesACompleteCopy()
    {
        using var temp = TestDirectory.Create();
        foreach (var file in new[] { "Images.DecodeHost.exe", "Images.DecodeHost.dll", "Images.DecodeHost.runtimeconfig.json" })
            File.WriteAllBytes(Path.Combine(temp.Path, file), [0]);

        Assert.Equal(Path.Combine(temp.Path, DecodeHostPool.HostFileName), DecodeHostPool.FindHost(temp.Path));
    }

    [Fact]
    public void Child_RunsAtLowIntegrity_AndEndsWithThePool()
    {
        using var temp = TestDirectory.Create();
        var path = WritePicture(temp.Path, "small.png", 16, 16);
        var pool = new DecodeHostPool(HostPath());
        var pid = 0;
        pool.RequestSent += id => pid = id;

        pool.Decode(path, 16);
        using var child = Process.GetProcessById(pid);

        Assert.Equal(LowIntegrity, IntegrityLevelOf(child));
        pool.Dispose();
        Assert.True(child.WaitForExit(5000), "The child outlived its pool.");
    }

    [Fact]
    public void OneChild_ServesPictureAfterPicture_AndSurvivesOneItCantDecode()
    {
        using var temp = TestDirectory.Create();
        var first = WritePicture(temp.Path, "first.png", 40, 30);
        var second = WritePicture(temp.Path, "second.png", 30, 40);
        var broken = temp.WriteFile("broken.png", "not a picture");
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);
        var children = new HashSet<int>();
        pool.RequestSent += id => children.Add(id);

        pool.Decode(first, 64);
        Assert.Throws<DecodeHostException>(() => pool.Decode(broken, 64));
        Assert.Throws<IOException>(() => pool.Decode(Path.Combine(temp.Path, "missing.png"), 64));
        var decoded = pool.Decode(second, 64);

        Assert.Equal((30, 40), (decoded.Width, decoded.Height));
        Assert.Single(children);
    }

    [Fact]
    public void KillingTheChildMidDecode_FailsThatPicture_AndANewChildTakesTheNext()
    {
        using var temp = TestDirectory.Create();
        var small = WritePicture(temp.Path, "small.png", 16, 16);
        var large = WriteLargePng(temp.Path, "large.png", 4000, 3000);
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);
        var children = new List<int>();
        var killNext = false;
        pool.RequestSent += id =>
        {
            children.Add(id);
            if (killNext)
                Process.GetProcessById(id).Kill();
        };
        pool.Decode(small, 16);

        killNext = true;
        var failure = Assert.Throws<DecodeHostException>(() => pool.Decode(large, 256));
        killNext = false;
        pool.Decode(small, 16);

        Assert.Contains("stopped", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, children.Count);
        Assert.Equal(children[0], children[1]);
        Assert.NotEqual(children[1], children[2]);
    }

    [Fact]
    public void ADecodePastTheDeadline_IsStopped()
    {
        using var temp = TestDirectory.Create();
        var large = WriteLargePng(temp.Path, "large.png", 4000, 3000);
        using var pool = new DecodeHostPool(HostPath(), deadline: TimeSpan.FromMilliseconds(1));

        var failure = Assert.Throws<DecodeHostException>(() => pool.Decode(large, 256));

        Assert.Contains("took longer", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Job_CapsMemory_AndStartsNoFurtherProcess()
    {
        using var job = ChildProcessJob.Create(256L * 1024 * 1024);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
                     "Start-Sleep -Milliseconds 500; " +
                     "try { $a = New-Object byte[] (512MB); 'allocated' } catch { 'refused memory' }; " +
                     "try { [Diagnostics.Process]::Start('cmd.exe', '/c exit') | Out-Null; 'started' } catch { 'refused process' }" })
            start.ArgumentList.Add(argument);

        using var child = job.Start(start);
        var output = child.StandardOutput.ReadToEnd();
        Assert.True(child.Process.WaitForExit(60_000));

        Assert.Contains("refused memory", output, StringComparison.Ordinal);
        Assert.Contains("refused process", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Thumbnail_FromTheChild_IsTheSameFileAsOneReadInProcess()
    {
        using var temp = TestDirectory.Create();
        var path = WritePicture(temp.Path, "photo.png", 640, 480);
        using var pool = new DecodeHostPool(HostPath());
        var inChild = new ThumbnailCache(Path.Combine(temp.Path, "child"), pool);
        var inProcess = new ThumbnailCache(Path.Combine(temp.Path, "here"), ThumbnailCache.DefaultThumbSize, ThumbnailCache.DefaultDiskCapBytes);

        var fromChild = inChild.GenerateAndCache(path);
        var fromHere = inProcess.GenerateAndCache(path);

        Assert.NotNull(fromChild);
        Assert.NotNull(fromHere);
        Assert.Equal(File.ReadAllBytes(fromHere), File.ReadAllBytes(fromChild));
    }

    [Fact]
    public void Thumbnail_WhoseChildIsKilled_HasNoPicture_AndTheNextFileStillGetsOne()
    {
        using var temp = TestDirectory.Create();
        var large = WriteLargePng(temp.Path, "large.png", 4000, 3000);
        var small = WritePicture(temp.Path, "small.png", 64, 48);
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);
        var requests = 0;
        pool.RequestSent += id =>
        {
            if (++requests == 1)
                Process.GetProcessById(id).Kill();
        };
        var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), pool);

        Assert.Null(cache.GetOrCreateImageSource(large));
        Assert.NotNull(cache.GetOrCreateImageSource(small));
        // The file that stopped a decoder isn't tried again.
        Assert.Null(cache.GetOrCreateImageSource(large));
        Assert.Equal(2, requests);
    }

    private const int LowIntegrity = 0x1000;

    private static string HostPath()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Release";
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;

        var path = Path.Combine(
            directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate the Images repository root."),
            "src", "Images.DecodeHost", "bin", configuration, "net10.0-windows10.0.22621.0", DecodeHostPool.HostFileName);
        return File.Exists(path) ? path : throw new FileNotFoundException("The decode host was not built.", path);
    }

    // Pixels with a different value in every channel, built directly so no coder is involved.
    private static string WritePicture(string directory, string name, int width, int height)
    {
        var pixels = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var i = (y * width + x) * 3;
            pixels[i] = (byte)(x * 255 / Math.Max(1, width - 1));
            pixels[i + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
            pixels[i + 2] = (byte)((x + y) % 256);
        }

        CodecRuntime.Configure();
        using var image = new MagickImage();
        image.ReadPixels(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGB));
        var path = Path.Combine(directory, name);
        image.Write(path, MagickFormat.Png);
        return path;
    }

    // A plain grey PNG written row by row, so a large picture costs this process almost nothing.
    private static string WriteLargePng(string directory, string name, int width, int height)
    {
        var path = Path.Combine(directory, name);
        using var file = File.Create(path);
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // bit depth
        header[9] = 2; // truecolour
        WriteChunk(file, "IHDR"u8, header);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            Array.Fill(row, (byte)128, 1, width * 3);
            for (var y = 0; y < height; y++)
                zlib.Write(row);
        }

        WriteChunk(file, "IDAT"u8, compressed.ToArray());
        WriteChunk(file, "IEND"u8, []);
        return path;
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, byte[] data)
    {
        var length = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);
        var typed = new byte[4 + data.Length];
        type.CopyTo(typed);
        data.CopyTo(typed, 4);
        stream.Write(typed);
        var crc = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(typed));
        stream.Write(crc);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        return ~crc;
    }

    private static byte[] ReadInProcess(string path, int maxEdge)
    {
        using var frames = MagickSafeReader.ReadCollection(path, new MagickReadSettings { FrameIndex = 0, FrameCount = 1, BackgroundColor = MagickColors.White });
        var image = frames[0];
        image.Resize(new MagickGeometry((uint)maxEdge, (uint)maxEdge) { Greater = true });
        using var pixels = image.GetPixels();
        return pixels.ToByteArray(PixelMapping.BGRA)!;
    }

    private static int IntegrityLevelOf(Process process)
    {
        const uint TokenQuery = 0x0008;
        const int TokenIntegrityLevel = 25;

        if (!OpenProcessToken(process.Handle, TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var length);
            var buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, length, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                var sid = Marshal.ReadIntPtr(buffer);
                var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, IntPtr information, uint length, out uint returnLength);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
