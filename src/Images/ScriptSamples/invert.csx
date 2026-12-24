// Inverts the colours of the picture and keeps its transparency.
var pixels = Image.GetPixels();
for (var i = 0; i < pixels.Length; i += 4)
{
    pixels[i] = (byte)(255 - pixels[i]);
    pixels[i + 1] = (byte)(255 - pixels[i + 1]);
    pixels[i + 2] = (byte)(255 - pixels[i + 2]);
}

Image.SetPixels(Image.Width, Image.Height, pixels);
