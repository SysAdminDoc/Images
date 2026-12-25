using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Images.SlideshowPlayer;

/// <summary>
/// Plays the pictures full screen in order. Escape closes it; the arrow keys, Page Up and Page Down,
/// Home and End, or a click (right-click goes back) move between pictures.
/// </summary>
internal sealed class PlayerForm : Form
{
    private const int HintMs = 4000;
    private const int CursorIdleMs = 2000;

    private readonly SlideshowPackage _package;
    private readonly Timer _advance = new();
    private readonly Timer _hintTimer = new();
    private readonly Timer _cursorIdle = new();
    private Bitmap? _picture;
    private int _index = -1;
    private Task<Bitmap?>? _prefetch;
    private int _prefetchIndex = -1;
    private bool _showHint;
    private bool _cursorHidden;
    private bool _displayHeld;
    private Point _lastMouse;

    public PlayerForm(SlideshowPackage package)
    {
        _package = package;
        Text = "Slideshow";
        BackColor = Color.Black;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = Screen.FromPoint(Cursor.Position).Bounds;
        WindowState = FormWindowState.Maximized;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        _showHint = package.Hint.Length > 0;

        _advance.Interval = package.IntervalMs;
        _advance.Tick += (_, _) => Step(1, fromTimer: true);
        _hintTimer.Interval = HintMs;
        _hintTimer.Tick += (_, _) =>
        {
            _hintTimer.Stop();
            _showHint = false;
            Invalidate();
        };
        _cursorIdle.Interval = CursorIdleMs;
        _cursorIdle.Tick += (_, _) =>
        {
            _cursorIdle.Stop();
            SetCursorHidden(true);
        };
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ShowPicture(0);
        if (_showHint)
            _hintTimer.Start();
        _cursorIdle.Start();
        Activate();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Escape:
                Close();
                return true;
            case Keys.Right:
            case Keys.Down:
            case Keys.PageDown:
                Step(1, fromTimer: false);
                return true;
            case Keys.Left:
            case Keys.Up:
            case Keys.PageUp:
                Step(-1, fromTimer: false);
                return true;
            case Keys.Home:
                ShowPicture(0);
                return true;
            case Keys.End:
                ShowPicture(_package.Count - 1);
                return true;
            default:
                return base.ProcessCmdKey(ref msg, keyData);
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left)
            Step(1, fromTimer: false);
        else if (e.Button == MouseButtons.Right)
            Step(-1, fromTimer: false);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        // Windows sends a move when the cursor is hidden or the picture changes; only a real one shows it.
        if (e.Location == _lastMouse)
            return;

        _lastMouse = e.Location;
        SetCursorHidden(false);
        _cursorIdle.Stop();
        _cursorIdle.Start();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Color.Black);
        var area = ClientRectangle;
        if (_picture is { } picture)
        {
            var size = FitWithin(picture.Size, area.Size);
            var dest = new Rectangle(area.X + (area.Width - size.Width) / 2, area.Y + (area.Height - size.Height) / 2, size.Width, size.Height);
            if (size == picture.Size)
            {
                g.DrawImage(picture, dest);
            }
            else
            {
                // The window changed size after the picture was scaled for it.
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(picture, dest);
            }
        }
        else if (_index >= 0)
        {
            DrawCaption(g, area, _package.Unreadable);
        }

        if (_showHint)
            DrawCaption(g, area, _package.Hint);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _advance.Stop();
        _hintTimer.Stop();
        _cursorIdle.Stop();
        KeepDisplayAwake(false);
        SetCursorHidden(false);
        DropPrefetch();
        _picture?.Dispose();
        _picture = null;
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _advance.Dispose();
            _hintTimer.Dispose();
            _cursorIdle.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Step(int delta, bool fromTimer)
    {
        var next = NextIndex(_index, delta);
        if (next < 0)
        {
            // The last picture stays up when the slideshow doesn't start over.
            if (fromTimer)
            {
                _advance.Stop();
                KeepDisplayAwake(false);
            }

            return;
        }

        ShowPicture(next);
    }

    private int NextIndex(int index, int delta)
    {
        var next = index + delta;
        if (next >= _package.Count)
            return _package.Loop ? 0 : -1;
        if (next < 0)
            return _package.Loop ? _package.Count - 1 : -1;
        return next;
    }

    private void ShowPicture(int index)
    {
        Bitmap? next = null;
        if (_prefetch is not null && _prefetchIndex == index)
        {
            next = _prefetch.Result;
            _prefetch = null;
            _prefetchIndex = -1;
        }
        else
        {
            DropPrefetch();
            next = Decode(index, ClientSize);
        }

        var old = _picture;
        _picture = next;
        old?.Dispose();
        _index = index;
        Invalidate();

        _advance.Stop();
        if (_package.Count > 1 && (_package.Loop || index < _package.Count - 1))
            _advance.Start();
        KeepDisplayAwake(_advance.Enabled);

        var following = NextIndex(index, 1);
        if (following >= 0 && following != index)
        {
            var target = ClientSize;
            _prefetchIndex = following;
            _prefetch = Task.Run(() => Decode(following, target));
        }
    }

    private void DropPrefetch()
    {
        if (_prefetch is { } dropped)
            dropped.ContinueWith(task => task.Result?.Dispose(), TaskScheduler.Default);
        _prefetch = null;
        _prefetchIndex = -1;
    }

    /// <summary>Decodes a picture and scales it to fit the screen, so painting it is a plain copy.</summary>
    private Bitmap? Decode(int index, Size target)
    {
        try
        {
            using var stream = new MemoryStream(_package.ReadPicture(index));
            using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
            var size = target.Width > 0 && target.Height > 0 ? FitWithin(image.Size, target) : image.Size;
            var scaled = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
            using var g = Graphics.FromImage(scaled);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            using var attributes = new ImageAttributes();
            // Keeps the scaler from blending the edge pixels with the transparent outside.
            attributes.SetWrapMode(WrapMode.TileFlipXY);
            g.DrawImage(image, new Rectangle(Point.Empty, size), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attributes);
            return scaled;
        }
        catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException or ExternalException or IOException)
        {
            return null;
        }
    }

    // Fills the screen in one direction and keeps the picture's shape.
    private static Size FitWithin(Size picture, Size area)
    {
        if (picture.Width <= 0 || picture.Height <= 0 || area.Width <= 0 || area.Height <= 0)
            return picture;

        var scale = Math.Min(area.Width / (double)picture.Width, area.Height / (double)picture.Height);
        return new Size(
            Math.Max(1, (int)Math.Round(picture.Width * scale)),
            Math.Max(1, (int)Math.Round(picture.Height * scale)));
    }

    private void DrawCaption(Graphics g, Rectangle area, string text)
    {
        using var font = new Font("Segoe UI", 13f, FontStyle.Regular, GraphicsUnit.Point);
        var flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        var textSize = TextRenderer.MeasureText(g, text, font, Size.Empty, flags);
        var padding = textSize.Height / 2;
        var box = new Rectangle(
            area.X + (area.Width - textSize.Width) / 2 - padding,
            area.Bottom - (area.Height / 12) - textSize.Height - padding,
            textSize.Width + (padding * 2),
            textSize.Height + padding);
        using (var fill = new SolidBrush(Color.FromArgb(190, 17, 17, 27)))
            g.FillRectangle(fill, box);
        TextRenderer.DrawText(g, text, font, box, Color.White, flags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    private void SetCursorHidden(bool hidden)
    {
        if (hidden == _cursorHidden)
            return;

        _cursorHidden = hidden;
        if (hidden)
            Cursor.Hide();
        else
            Cursor.Show();
    }

    // Windows blanks the screen on its idle timer unless it's told the display is in use. The
    // request is held while pictures are still to come and dropped once the show has ended.
    private void KeepDisplayAwake(bool keep)
    {
        if (keep == _displayHeld)
            return;

        _displayHeld = keep;
        const uint Continuous = 0x80000000;
        const uint DisplayRequired = 0x00000002;
        SetThreadExecutionState(keep ? Continuous | DisplayRequired : Continuous);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint SetThreadExecutionState(uint flags);
}
