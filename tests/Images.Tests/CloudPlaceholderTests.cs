using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

/// <summary>
/// The cloud-file rules against files Windows itself marks online only. The test registers its
/// own Cloud Files sync root in a temp folder, the same machinery OneDrive uses, and plays the
/// sync provider: every download Windows asks for is counted and then served.
/// </summary>
public sealed class CloudPlaceholderTests
{
    [Fact]
    public void RealPlaceholder_StaysInTheCloudDuringBackgroundWork_AndDownloadsWhenOpened()
    {
        using var temp = TestDirectory.Create();
        byte[] jpeg;
        using (var image = new MagickImage(MagickColors.Teal, 48, 64))
        {
            image.Format = MagickFormat.Jpeg;
            jpeg = image.ToByteArray();
        }

        using var cloud = CloudFolder.Create(Path.Combine(temp.Path, "synced"));
        var album = cloud.AddFolder("album");
        var photo = cloud.AddFile(album, "beach.jpg", jpeg);

        // What Images.exe sees. Its manifest names Windows 10, so Windows doesn't disguise a
        // placeholder: the folder and the file are both reparse points.
        Assert.True((File.GetAttributes(album) & FileAttributes.ReparsePoint) != 0, "The cloud folder isn't a reparse point.");
        Assert.True((File.GetAttributes(photo) & FileAttributes.ReparsePoint) != 0, "The cloud file isn't a reparse point.");
        Assert.False(FolderWalker.IsLink(new DirectoryInfo(album)));
        Assert.True(CloudFileState.IsOnlineOnly(photo));

        // The walk goes into the cloud folder and lists the file.
        Assert.Equal([photo], FolderWalker.EnumerateFiles(cloud.Root).ToArray());
        Assert.Equal([photo], WorkflowSourceCollector.Collect([cloud.Root]).Files);

        // Every scan finds it, counts it and leaves it alone.
        var duplicates = new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine")).Scan([cloud.Root]);
        Assert.Equal((0, 1), (duplicates.FailedCount, duplicates.LeftInCloudCount));

        var health = new FileHealthScanService().Scan([cloud.Root]);
        Assert.Equal((0, 1), (health.FailedCount, health.LeftInCloudCount));

        var inbox = new ImportInboxService().BuildInbox([cloud.Root], Path.Combine(temp.Path, "library"));
        Assert.Equal((0, 1), (inbox.FailedCount, inbox.LeftInCloudCount));

        var rebuilt = new CatalogService(Path.Combine(temp.Path, "catalog.db")).Rebuild([cloud.Root]);
        Assert.Equal((0, 0, 1), (rebuilt.IndexedCount, rebuilt.FailedCount, rebuilt.LeftInCloudCount));

        // Thumbnails ask Windows for one it already has (the real call, on a real placeholder).
        var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), 256, 64L * 1024 * 1024);
        Assert.Null(cache.GenerateAndCache(photo));
        cache.GetOrCreateImageSource(photo);

        var probed = new ConcurrentBag<string>();
        using (var preload = new PreloadService(path =>
        {
            probed.Add(path);
            return PreloadProbeResult.Skip("test probe");
        }))
        {
            preload.Enqueue(photo);
            Assert.Null(preload.TryGetInFlight(photo));
        }

        Assert.Empty(probed);
        Assert.Equal(0, cloud.Downloads);
        Assert.True(CloudFileState.IsOnlineOnly(photo));

        // Opening it by hand downloads it and shows it.
        var opened = ImageLoader.Load(photo);
        Assert.Equal((48, 64), (opened.PixelWidth, opened.PixelHeight));
        Assert.True(cloud.Downloads > 0, "Opening the picture didn't ask the provider for it.");
        Assert.False(CloudFileState.IsOnlineOnly(photo));
    }

    /// <summary>A temp folder registered as a Cloud Files sync root, with this process as its provider.</summary>
    private sealed class CloudFolder : IDisposable
    {
        private const sbyte ExposePlaceholders = 2;
        private const uint FetchData = 0;
        private const uint NoMoreCallbacks = 0xFFFFFFFF;
        private const uint TransferData = 0;

        private readonly ConcurrentDictionary<int, byte[]> _contents = new();
        private readonly CfCallback _onFetch;
        private readonly sbyte _earlierMode;
        private long _connection;
        private int _downloads;
        private int _nextId;

        private CloudFolder(string root)
        {
            Root = root;
            _onFetch = OnFetch;
            _earlierMode = RtlSetProcessPlaceholderCompatibilityMode(ExposePlaceholders);
        }

        public string Root { get; }

        public int Downloads => Volatile.Read(ref _downloads);

        public static CloudFolder Create(string root)
        {
            Directory.CreateDirectory(root);
            var folder = new CloudFolder(root);

            var registration = new SyncRegistration
            {
                StructSize = (uint)Marshal.SizeOf<SyncRegistration>(),
                ProviderName = "Images tests",
                ProviderVersion = "1.0",
                ProviderId = new Guid("5d1f0c1e-7c58-4f0b-9a3e-2f6b1c1b7a10"),
            };
            var policies = new SyncPolicies
            {
                StructSize = (uint)Marshal.SizeOf<SyncPolicies>(),
                HydrationPrimary = 2,   // full: the first read brings the whole file down
                PopulationPrimary = 3,  // always full: folders never ask to be listed
            };
            var registered = CfRegisterSyncRoot(root, in registration, in policies, 0);
            if (registered < 0)
            {
                folder.RestoreMode();
                Assert.Skip($"This PC can't register a Cloud Files sync root (0x{registered:X8}).");
            }

            var table = new[]
            {
                new CallbackRegistration { Type = FetchData, Callback = Marshal.GetFunctionPointerForDelegate(folder._onFetch) },
                new CallbackRegistration { Type = NoMoreCallbacks },
            };
            Marshal.ThrowExceptionForHR(CfConnectSyncRoot(root, table, IntPtr.Zero, 0, out folder._connection));
            return folder;
        }

        public string AddFolder(string name)
        {
            Place(Root, name, FileAttributes.Directory, null);
            return Path.Combine(Root, name);
        }

        public string AddFile(string folder, string name, byte[] content)
        {
            Place(folder, name, FileAttributes.Normal, content);
            return Path.Combine(folder, name);
        }

        public void Dispose()
        {
            if (_connection != 0)
                CfDisconnectSyncRoot(_connection);
            CfUnregisterSyncRoot(Root);
            RestoreMode();
            GC.KeepAlive(_onFetch);
        }

        private void RestoreMode()
        {
            if (_earlierMode >= 0)
                RtlSetProcessPlaceholderCompatibilityMode(_earlierMode);
        }

        private void Place(string folder, string name, FileAttributes attributes, byte[]? content)
        {
            var id = Interlocked.Increment(ref _nextId);
            if (content is not null)
                _contents[id] = content;

            var now = DateTime.UtcNow.ToFileTimeUtc();
            var namePointer = Marshal.StringToCoTaskMemUni(name);
            var identity = Marshal.AllocCoTaskMem(sizeof(int));
            try
            {
                Marshal.WriteInt32(identity, id);
                var info = new PlaceholderCreateInfo
                {
                    RelativeFileName = namePointer,
                    CreationTime = now,
                    LastAccessTime = now,
                    LastWriteTime = now,
                    ChangeTime = now,
                    FileAttributes = (uint)attributes,
                    FileSize = content?.LongLength ?? 0,
                    FileIdentity = identity,
                    FileIdentityLength = sizeof(int),
                    Flags = 0x1 | 0x2,  // children are all here already; marked in sync
                };
                Marshal.ThrowExceptionForHR(CfCreatePlaceholders(folder, ref info, 1, 0, out _));
                Marshal.ThrowExceptionForHR(info.Result);
            }
            finally
            {
                Marshal.FreeCoTaskMem(namePointer);
                Marshal.FreeCoTaskMem(identity);
            }
        }

        // Windows calls this on its own thread when something reads an online-only file.
        private void OnFetch(IntPtr callbackInfo, IntPtr callbackParameters)
        {
            Interlocked.Increment(ref _downloads);
            var info = Marshal.PtrToStructure<CallbackInfo>(callbackInfo);
            var content = _contents[Marshal.ReadInt32(info.FileIdentity)];
            var offset = Marshal.ReadInt64(callbackParameters, 16);
            var pinned = GCHandle.Alloc(content, GCHandleType.Pinned);
            try
            {
                var operation = new OperationInfo
                {
                    StructSize = (uint)Marshal.SizeOf<OperationInfo>(),
                    Type = TransferData,
                    ConnectionKey = info.ConnectionKey,
                    TransferKey = info.TransferKey,
                    RequestKey = info.RequestKey,
                };
                var transfer = new TransferParameters
                {
                    ParamSize = (uint)Marshal.SizeOf<TransferParameters>(),
                    Buffer = pinned.AddrOfPinnedObject() + (int)offset,
                    Offset = offset,
                    Length = content.LongLength - offset,
                };
                CfExecute(in operation, ref transfer);
            }
            finally
            {
                pinned.Free();
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void CfCallback(IntPtr callbackInfo, IntPtr callbackParameters);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SyncRegistration
        {
            public uint StructSize;
            [MarshalAs(UnmanagedType.LPWStr)] public string ProviderName;
            [MarshalAs(UnmanagedType.LPWStr)] public string ProviderVersion;
            public IntPtr SyncRootIdentity;
            public uint SyncRootIdentityLength;
            public IntPtr FileIdentity;
            public uint FileIdentityLength;
            public Guid ProviderId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SyncPolicies
        {
            public uint StructSize;
            public ushort HydrationPrimary;
            public ushort HydrationModifier;
            public ushort PopulationPrimary;
            public ushort PopulationModifier;
            public uint InSync;
            public uint HardLink;
            public uint PlaceholderManagement;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PlaceholderCreateInfo
        {
            public IntPtr RelativeFileName;
            public long CreationTime;
            public long LastAccessTime;
            public long LastWriteTime;
            public long ChangeTime;
            public uint FileAttributes;
            public long FileSize;
            public IntPtr FileIdentity;
            public uint FileIdentityLength;
            public uint Flags;
            public int Result;
            public long CreateUsn;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CallbackRegistration
        {
            public uint Type;
            public IntPtr Callback;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CallbackInfo
        {
            public uint StructSize;
            public long ConnectionKey;
            public IntPtr CallbackContext;
            public IntPtr VolumeGuidName;
            public IntPtr VolumeDosName;
            public uint VolumeSerialNumber;
            public long SyncRootFileId;
            public IntPtr SyncRootIdentity;
            public uint SyncRootIdentityLength;
            public long FileId;
            public long FileSize;
            public IntPtr FileIdentity;
            public uint FileIdentityLength;
            public IntPtr NormalizedPath;
            public long TransferKey;
            public byte PriorityHint;
            public IntPtr CorrelationVector;
            public IntPtr ProcessInfo;
            public long RequestKey;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct OperationInfo
        {
            public uint StructSize;
            public uint Type;
            public long ConnectionKey;
            public long TransferKey;
            public IntPtr CorrelationVector;
            public IntPtr SyncStatus;
            public long RequestKey;
        }

        // CF_OPERATION_PARAMETERS with its TransferData member: the union starts at offset 8.
        [StructLayout(LayoutKind.Explicit, Size = 40)]
        private struct TransferParameters
        {
            [FieldOffset(0)] public uint ParamSize;
            [FieldOffset(8)] public uint Flags;
            [FieldOffset(12)] public int CompletionStatus;
            [FieldOffset(16)] public IntPtr Buffer;
            [FieldOffset(24)] public long Offset;
            [FieldOffset(32)] public long Length;
        }

        [DllImport("cldapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int CfRegisterSyncRoot(string syncRootPath, in SyncRegistration registration, in SyncPolicies policies, uint flags);

        [DllImport("cldapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int CfUnregisterSyncRoot(string syncRootPath);

        [DllImport("cldapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int CfConnectSyncRoot(string syncRootPath, [In] CallbackRegistration[] callbackTable, IntPtr callbackContext, uint connectFlags, out long connectionKey);

        [DllImport("cldapi.dll", ExactSpelling = true)]
        private static extern int CfDisconnectSyncRoot(long connectionKey);

        [DllImport("cldapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int CfCreatePlaceholders(string baseDirectoryPath, ref PlaceholderCreateInfo placeholder, uint count, uint createFlags, out uint entriesProcessed);

        [DllImport("cldapi.dll", ExactSpelling = true)]
        private static extern int CfExecute(in OperationInfo operation, ref TransferParameters parameters);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern sbyte RtlSetProcessPlaceholderCompatibilityMode(sbyte mode);
    }
}
