using System.IO;
using System.Runtime.InteropServices;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// The OpenSlide C library from the optional Lab Pack bundle (Codecs\OpenSlide). Only the decode
/// host loads it: the viewer asks the host for slide tiles and never maps the DLL itself.
/// Functions are bound by address from the staged file, so nothing is found by DLL search order.
/// </summary>
internal sealed class OpenSlideLibrary
{
    public const string FileName = "libopenslide-1.dll";
    public const string BundleFolder = "Codecs\\OpenSlide";

    private static readonly object LoadSync = new();
    private static OpenSlideLibrary? _loaded;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr StringOfPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Int32OfSlide(IntPtr slide);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Dimensions0(IntPtr slide, out long width, out long height);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void LevelDimensions(IntPtr slide, int level, out long width, out long height);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate double LevelDownsample(IntPtr slide, int level);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int BestLevel(IntPtr slide, double downsample);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReadRegionFunction(IntPtr slide, IntPtr destination, long x, long y, int level, long width, long height);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SlideAction(IntPtr slide);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr StringOfSlide(IntPtr slide);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr Property(IntPtr slide, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr Version();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AssociatedDimensions(IntPtr slide, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, out long width, out long height);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReadAssociated(IntPtr slide, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, IntPtr destination);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long ProfileSize(IntPtr slide);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReadProfile(IntPtr slide, IntPtr destination);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long AssociatedProfileSize(IntPtr slide, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReadAssociatedProfile(IntPtr slide, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, IntPtr destination);

    private readonly StringOfPath _open;
    private readonly Int32OfSlide _levelCount;
    private readonly Dimensions0 _level0Dimensions;
    private readonly LevelDimensions _levelDimensions;
    private readonly LevelDownsample _levelDownsample;
    private readonly BestLevel _bestLevel;
    private readonly ReadRegionFunction _readRegion;
    private readonly SlideAction _close;
    private readonly StringOfSlide _error;
    private readonly Property _property;
    private readonly StringOfSlide _associatedNames;
    private readonly AssociatedDimensions _associatedDimensions;
    private readonly ReadAssociated _readAssociated;
    private readonly ProfileSize _iccSize;
    private readonly ReadProfile _readIcc;
    private readonly AssociatedProfileSize _associatedIccSize;
    private readonly ReadAssociatedProfile _readAssociatedIcc;

    private OpenSlideLibrary(IntPtr module)
    {
        _open = Bind<StringOfPath>(module, "openslide_open");
        _levelCount = Bind<Int32OfSlide>(module, "openslide_get_level_count");
        _level0Dimensions = Bind<Dimensions0>(module, "openslide_get_level0_dimensions");
        _levelDimensions = Bind<LevelDimensions>(module, "openslide_get_level_dimensions");
        _levelDownsample = Bind<LevelDownsample>(module, "openslide_get_level_downsample");
        _bestLevel = Bind<BestLevel>(module, "openslide_get_best_level_for_downsample");
        _readRegion = Bind<ReadRegionFunction>(module, "openslide_read_region");
        _close = Bind<SlideAction>(module, "openslide_close");
        _error = Bind<StringOfSlide>(module, "openslide_get_error");
        _property = Bind<Property>(module, "openslide_get_property_value");
        _associatedNames = Bind<StringOfSlide>(module, "openslide_get_associated_image_names");
        _associatedDimensions = Bind<AssociatedDimensions>(module, "openslide_get_associated_image_dimensions");
        _readAssociated = Bind<ReadAssociated>(module, "openslide_read_associated_image");
        _iccSize = Bind<ProfileSize>(module, "openslide_get_icc_profile_size");
        _readIcc = Bind<ReadProfile>(module, "openslide_read_icc_profile");
        _associatedIccSize = Bind<AssociatedProfileSize>(module, "openslide_get_associated_image_icc_profile_size");
        _readAssociatedIcc = Bind<ReadAssociatedProfile>(module, "openslide_read_associated_image_icc_profile");
        VersionText = Marshal.PtrToStringUTF8(Bind<Version>(module, "openslide_get_version")()) ?? "";
    }

    public string VersionText { get; }

    /// <summary>Where the bundle puts the DLL for an app in <paramref name="baseDirectory"/>.</summary>
    public static string BundledPath(string baseDirectory)
        => Path.Combine(baseDirectory, BundleFolder, FileName);

    /// <summary>The library beside this process, loaded once. Throws when the bundle isn't staged.</summary>
    public static OpenSlideLibrary Load()
    {
        lock (LoadSync)
        {
            if (_loaded is not null)
                return _loaded;

            var path = BundledPath(AppContext.BaseDirectory);
            if (!File.Exists(path))
                throw new FileNotFoundException(Strings.OpenSlidePackMissing, path);

            _loaded = new OpenSlideLibrary(NativeLibrary.Load(path));
            return _loaded;
        }
    }

    /// <summary>An open slide, or null when OpenSlide doesn't recognize the file.</summary>
    public IntPtr Open(string path) => _open(path);

    public int LevelCount(IntPtr slide) => _levelCount(slide);

    public (long Width, long Height) Level0Dimensions(IntPtr slide)
    {
        _level0Dimensions(slide, out var width, out var height);
        return (width, height);
    }

    public (long Width, long Height) Dimensions(IntPtr slide, int level)
    {
        _levelDimensions(slide, level, out var width, out var height);
        return (width, height);
    }

    public double Downsample(IntPtr slide, int level) => _levelDownsample(slide, level);

    public int BestLevelForDownsample(IntPtr slide, double downsample) => _bestLevel(slide, downsample);

    /// <summary>Premultiplied ARGB, one uint per pixel (B, G, R, A in memory), into <paramref name="destination"/>.</summary>
    public void ReadRegion(IntPtr slide, uint[] destination, long x, long y, int level, long width, long height)
    {
        if (destination.LongLength < width * height)
            throw new ArgumentException(Strings.OpenSlideBufferTooSmall, nameof(destination));

        var pin = GCHandle.Alloc(destination, GCHandleType.Pinned);
        try
        {
            _readRegion(slide, pin.AddrOfPinnedObject(), x, y, level, width, height);
        }
        finally
        {
            pin.Free();
        }
    }

    public string? Error(IntPtr slide) => Marshal.PtrToStringUTF8(_error(slide));

    public string? PropertyValue(IntPtr slide, string name) => Marshal.PtrToStringUTF8(_property(slide, name));

    public void Close(IntPtr slide) => _close(slide);

    /// <summary>The names of the slide's associated images (label, macro, thumbnail and the like).</summary>
    public IReadOnlyList<string> AssociatedImageNames(IntPtr slide)
    {
        var names = new List<string>();
        var array = _associatedNames(slide);
        if (array == IntPtr.Zero)
            return names;

        for (var i = 0; ; i++)
        {
            var item = Marshal.ReadIntPtr(array, i * IntPtr.Size);
            if (item == IntPtr.Zero)
                break;
            if (Marshal.PtrToStringUTF8(item) is { Length: > 0 } name)
                names.Add(name);
        }

        return names;
    }

    public (long Width, long Height) AssociatedImageDimensions(IntPtr slide, string name)
    {
        _associatedDimensions(slide, name, out var width, out var height);
        return (width, height);
    }

    /// <summary>Premultiplied ARGB like <see cref="ReadRegion"/>, the whole associated image.</summary>
    public void ReadAssociatedImage(IntPtr slide, string name, uint[] destination)
    {
        var pin = GCHandle.Alloc(destination, GCHandleType.Pinned);
        try
        {
            _readAssociated(slide, name, pin.AddrOfPinnedObject());
        }
        finally
        {
            pin.Free();
        }
    }

    /// <summary>The slide's ICC profile, or null when it has none.</summary>
    public byte[]? IccProfile(IntPtr slide)
        => ReadProfileBytes(_iccSize(slide), destination => _readIcc(slide, destination));

    /// <summary>An associated image's ICC profile, or null when it has none.</summary>
    public byte[]? AssociatedImageIccProfile(IntPtr slide, string name)
        => ReadProfileBytes(_associatedIccSize(slide, name), destination => _readAssociatedIcc(slide, name, destination));

    // OpenSlide reports 0 for no profile and -1 after an error, which the caller then reads.
    private static byte[]? ReadProfileBytes(long size, Action<IntPtr> read)
    {
        if (size <= 0 || size > DecodeHostProtocol.MaxProfileBytes)
            return null;

        var bytes = new byte[size];
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            read(pin.AddrOfPinnedObject());
        }
        finally
        {
            pin.Free();
        }

        return bytes;
    }

    private static T Bind<T>(IntPtr module, string name) where T : Delegate
        => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
}
