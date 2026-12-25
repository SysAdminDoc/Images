using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Images.SlideshowPlayer;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var check = args.Length == 1 && args[0] == "--check";
        SlideshowPackage package;
        try
        {
            package = SlideshowPackage.Open(Application.ExecutablePath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or OverflowException)
        {
            if (check)
            {
                using var output = OpenOutput();
                output.WriteLine("error=" + ex.Message);
                return 2;
            }

            MessageBox.Show("This slideshow can't be played. " + ex.Message, "Slideshow", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }

        using (package)
        {
            if (check)
                return Check(package);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new PlayerForm(package));
        }

        return 0;
    }

    /// <summary>
    /// Decodes every picture the way the player does and prints what it found, without opening a
    /// window. Images' tests run an exported slideshow this way.
    /// </summary>
    private static int Check(SlideshowPackage package)
    {
        using var output = OpenOutput();
        output.WriteLine("pictures=" + package.Count.ToString(CultureInfo.InvariantCulture));
        output.WriteLine("interval-ms=" + package.IntervalMs.ToString(CultureInfo.InvariantCulture));
        output.WriteLine("loop=" + (package.Loop ? "true" : "false"));
        output.WriteLine("hint=" + package.Hint);
        var failed = 0;
        for (var i = 0; i < package.Count; i++)
        {
            try
            {
                using var stream = new MemoryStream(package.ReadPicture(i));
                using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
                output.WriteLine("picture=" + image.Width.ToString(CultureInfo.InvariantCulture) + "x" + image.Height.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException or ExternalException or IOException)
            {
                failed++;
                output.WriteLine("picture=unreadable");
            }
        }

        return failed == 0 ? 0 : 3;
    }

    // A windowed exe has no console; a caller that redirects stdout still gets these lines.
    private static StreamWriter OpenOutput()
        => new(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
}
