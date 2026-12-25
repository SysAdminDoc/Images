namespace Images.Services;

/// <summary>
/// Paths in the Win32 device namespace (<c>\\?\</c>, <c>\\.\</c>) or the NT object namespace
/// (<c>\??\</c>) count as fully qualified but reach devices and shares past the checks ordinary
/// paths get; <c>\??\UNC\host\share\x.jpg</c> is a share. The places that take a path from outside
/// refuse these before any file-system call.
/// </summary>
internal static class DevicePath
{
    public static bool IsDeviceNamespace(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;

        var span = path.AsSpan().TrimStart();
        if (span.Length < 4 || !IsSeparator(span[0]) || !IsSeparator(span[3]))
            return false;

        return (IsSeparator(span[1]) && span[2] is '?' or '.') ||
               (span[1] == '?' && span[2] == '?');
    }

    private static bool IsSeparator(char c) => c is '\\' or '/';
}
