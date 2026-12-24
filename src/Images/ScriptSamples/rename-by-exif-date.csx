// Renames the picture to the date and time it was taken, such as 2024-07-14 18.30.05.
if (Image.Metadata.TryGetValue("DateTimeOriginal", out var taken) &&
    DateTime.TryParseExact(taken, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
{
    Image.NewName = date.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture);
}
else
{
    Image.Log($"{Image.FileName} has no date taken, so it keeps its name.");
}
