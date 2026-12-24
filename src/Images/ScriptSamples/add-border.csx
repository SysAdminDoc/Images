// Adds a white border 24 pixels wide around the picture.
const int border = 24;
var width = Image.Width + border * 2;
var height = Image.Height + border * 2;
var source = Image.GetPixels();
var result = new byte[width * height * 4];
Array.Fill(result, (byte)255);
for (var y = 0; y < Image.Height; y++)
    Buffer.BlockCopy(source, y * Image.Width * 4, result, ((y + border) * width + border) * 4, Image.Width * 4);

Image.SetPixels(width, height, result);
