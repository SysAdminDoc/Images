using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;

namespace Images.Services;

/// <summary>
/// Builds a TIFF's tile pyramid in one pass from the top of the picture to the bottom, so memory
/// follows its width rather than its area. Windows' TIFF decoder decodes only the strips or tiles
/// under each band of rows it is asked for. Every level keeps just the rows its current row of tiles
/// needs and hands each pair of rows, averaged two by two, to the level below, so the smaller levels
/// are box filtered from the one above instead of resized from the whole source.
/// </summary>
internal static class StreamedTiffPyramid
{
    private const int BandRows = 256;

    /// <summary>
    /// The pyramid, or null before anything is written when Windows can't decode the page, it is
    /// floating point (it needs the tone mapping the usual build applies), or it is stored turned.
    /// </summary>
    public static TilePyramidInfo? TryBuild(string sourcePath, string cacheDir, int tileSize, int overlap, int pageIndex, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
        if (Open(stream, pageIndex) is not var (source, channels))
            return null;

        var width = source.PixelWidth;
        var height = source.PixelHeight;
        var maxLevel = (int)Math.Ceiling(Math.Log2(Math.Max(width, height)));
        var levels = new LevelWriter[maxLevel + 1];
        var (levelWidth, levelHeight) = (width, height);
        for (var level = maxLevel; level >= 0; level--)
        {
            levels[level] = new LevelWriter(Path.Combine(cacheDir, level.ToString(CultureInfo.InvariantCulture)), levelWidth, levelHeight, channels, tileSize, overlap);
            (levelWidth, levelHeight) = ((levelWidth + 1) / 2, (levelHeight + 1) / 2);
        }

        for (var level = maxLevel; level > 0; level--)
            levels[level].Below = levels[level - 1];

        var stride = width * channels;
        var band = new byte[stride * Math.Min(BandRows, height)];
        for (var y = 0; y < height; y += BandRows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = Math.Min(BandRows, height - y);
            source.CopyPixels(new Int32Rect(0, y, width, rows), band, stride, 0);
            for (var row = 0; row < rows; row++)
                levels[maxLevel].AddRow(band.AsSpan(row * stride, stride));
        }

        levels[maxLevel].Finish();
        return new TilePyramidInfo(
            SourcePath: sourcePath,
            CacheDirectory: cacheDir,
            SourceWidth: width,
            SourceHeight: height,
            TileSize: tileSize,
            Overlap: overlap,
            MaxLevel: maxLevel,
            TotalTiles: levels.Sum(level => level.TilesWritten));
    }

    private static (BitmapSource Source, int Channels)? Open(Stream stream, int pageIndex)
    {
        try
        {
            var decoder = new TiffBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            if (pageIndex < 0 || pageIndex >= decoder.Frames.Count)
                return null;

            var frame = decoder.Frames[pageIndex];
            if (IsFloatingPoint(frame.Format) || IsTurned(frame))
                return null;

            var channels = HasAlpha(frame.Format) ? 4 : 3;
            return (new FormatConvertedBitmap(frame, channels == 4 ? PixelFormats.Bgra32 : PixelFormats.Bgr24, null, 0), channels);
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException or COMException or OverflowException)
        {
            return null;
        }
    }

    private static bool IsFloatingPoint(PixelFormat format)
        => format == PixelFormats.Rgba128Float || format == PixelFormats.Prgba128Float ||
           format == PixelFormats.Rgb128Float || format == PixelFormats.Gray32Float;

    private static bool HasAlpha(PixelFormat format)
        => format == PixelFormats.Bgra32 || format == PixelFormats.Pbgra32 ||
           format == PixelFormats.Rgba64 || format == PixelFormats.Prgba64;

    // The usual build turns a picture upright from its Orientation tag; this one doesn't, so it steps aside.
    private static bool IsTurned(BitmapFrame frame)
    {
        try
        {
            return frame.Metadata is BitmapMetadata metadata &&
                   metadata.GetQuery("/ifd/{ushort=274}") is ushort orientation &&
                   orientation != 1;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException or COMException)
        {
            return false;
        }
    }

    /// <summary>One level of the pyramid: the rows its current row of tiles needs, and the tiles it has written.</summary>
    private sealed class LevelWriter
    {
        private readonly string _directory;
        private readonly int _width;
        private readonly int _height;
        private readonly int _channels;
        private readonly int _tileSize;
        private readonly int _overlap;
        private readonly int _columns;
        private readonly int _rows;
        private readonly List<byte[]> _buffered = [];
        private readonly Stack<byte[]> _spare = new();
        private readonly byte[] _tile;
        private int _firstBufferedRow;
        private int _rowsReceived;
        private int _nextTileRow;
        // Pixel-pair sums of an even row and the odd row under it, and the averaged row for the level below.
        private int[]? _evenSums;
        private int[]? _oddSums;
        private byte[]? _down;
        private bool _evenWaiting;

        public LevelWriter(string directory, int width, int height, int channels, int tileSize, int overlap)
        {
            Directory.CreateDirectory(directory);
            (_directory, _width, _height, _channels, _tileSize, _overlap) = (directory, width, height, channels, tileSize, overlap);
            _columns = (width + tileSize - 1) / tileSize;
            _rows = (height + tileSize - 1) / tileSize;
            var edge = tileSize + 2 * overlap;
            _tile = new byte[edge * edge * channels];
        }

        public LevelWriter? Below { get; set; }

        public int TilesWritten { get; private set; }

        public void AddRow(ReadOnlySpan<byte> row)
        {
            var copy = _spare.Count > 0 ? _spare.Pop() : new byte[_width * _channels];
            row.CopyTo(copy);
            _buffered.Add(copy);
            HandDown(row, _rowsReceived);
            _rowsReceived++;

            while (_nextTileRow < _rows && _rowsReceived >= TileRowEnd(_nextTileRow))
            {
                WriteTileRow(_nextTileRow);
                _nextTileRow++;
                var keepFrom = _nextTileRow < _rows ? TileRowStart(_nextTileRow) : _rowsReceived;
                var drop = Math.Min(_buffered.Count, keepFrom - _firstBufferedRow);
                for (var i = 0; i < drop; i++)
                    _spare.Push(_buffered[i]);
                _buffered.RemoveRange(0, drop);
                _firstBufferedRow += drop;
            }
        }

        /// <summary>After the last row: an odd last row goes down on its own, then the level below finishes.</summary>
        public void Finish()
        {
            if (Below is not { } below)
                return;

            if (_evenWaiting)
            {
                for (var i = 0; i < _down!.Length; i++)
                    _down[i] = (byte)((_evenSums![i] + 1) / 2);
                below.AddRow(_down);
            }

            below.Finish();
        }

        private void HandDown(ReadOnlySpan<byte> row, int y)
        {
            if (Below is not { } below)
                return;

            var belowWidth = (_width + 1) / 2;
            _evenSums ??= new int[belowWidth * _channels];
            _oddSums ??= new int[belowWidth * _channels];
            _down ??= new byte[belowWidth * _channels];
            var sums = y % 2 == 0 ? _evenSums : _oddSums;
            for (var x = 0; x < belowWidth; x++)
            {
                var left = 2 * x * _channels;
                var right = 2 * x + 1 < _width ? left + _channels : left;
                for (var c = 0; c < _channels; c++)
                    sums[x * _channels + c] = row[left + c] + row[right + c];
            }

            if (y % 2 == 0)
            {
                _evenWaiting = true;
                return;
            }

            for (var i = 0; i < _down.Length; i++)
                _down[i] = (byte)((_evenSums[i] + _oddSums[i] + 2) / 4);
            _evenWaiting = false;
            below.AddRow(_down);
        }

        private int TileRowStart(int row) => Math.Max(0, row * _tileSize - (row > 0 ? _overlap : 0));

        private int TileRowEnd(int row) => Math.Min(_height, (row + 1) * _tileSize + (row < _rows - 1 ? _overlap : 0));

        private void WriteTileRow(int row)
        {
            var top = TileRowStart(row);
            var tileHeight = TileRowEnd(row) - top;
            for (var column = 0; column < _columns; column++)
            {
                var left = Math.Max(0, column * _tileSize - (column > 0 ? _overlap : 0));
                var tileWidth = Math.Min(_tileSize + (column > 0 ? _overlap : 0) + (column < _columns - 1 ? _overlap : 0), _width - left);
                if (tileWidth <= 0 || tileHeight <= 0)
                    continue;

                var tileStride = tileWidth * _channels;
                for (var y = 0; y < tileHeight; y++)
                    _buffered[top + y - _firstBufferedRow].AsSpan(left * _channels, tileStride).CopyTo(_tile.AsSpan(y * tileStride, tileStride));

                using var tile = new MagickImage();
                tile.ReadPixels(_tile, 0, (uint)(tileStride * tileHeight), new PixelReadSettings(
                    (uint)tileWidth, (uint)tileHeight, StorageType.Char, _channels == 4 ? PixelMapping.BGRA : PixelMapping.BGR));
                tile.Quality = 80;
                tile.Write(Path.Combine(_directory, $"{column}_{row}.webp"), MagickFormat.WebP);
                TilesWritten++;
            }
        }
    }
}
