using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class EmailShareServiceTests
{
    [Fact]
    public void CreateDraftWithAttachmentCore_WritesUnsentEmlWithAttachment()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "photo.png");
        var draftFolder = Path.Combine(temp.Path, "drafts");
        File.WriteAllBytes(source, [1, 2, 3, 4, 5]);

        var result = EmailShareService.CreateDraftWithAttachmentCore(
            source,
            () => draftFolder,
            new DateTimeOffset(2026, 5, 14, 12, 30, 0, TimeSpan.Zero),
            () => Guid.Parse("11111111-1111-1111-1111-111111111111"));

        Assert.Equal("photo.png", result.AttachmentFileName);
        Assert.Equal(Path.Combine(draftFolder, "images-email-20260514-123000-11111111111111111111111111111111.eml"), result.DraftPath);
        var draft = File.ReadAllText(result.DraftPath);
        Assert.Contains("X-Unsent: 1", draft);
        Assert.Contains("Subject: Image: photo.png", draft);
        Assert.Contains("Content-Disposition: attachment; filename=\"photo.png\"", draft);
        Assert.Contains(Convert.ToBase64String([1, 2, 3, 4, 5]), draft);
    }

    [Fact]
    public void CreateDraftWithAttachmentCore_EncodesNonAsciiSubjectAndFilename()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "café français.png");
        var draftFolder = Path.Combine(temp.Path, "drafts");
        File.WriteAllBytes(source, [9, 8, 7]);

        var result = EmailShareService.CreateDraftWithAttachmentCore(
            source,
            () => draftFolder,
            new DateTimeOffset(2026, 5, 14, 12, 30, 0, TimeSpan.Zero),
            () => Guid.Parse("22222222-2222-2222-2222-222222222222"));

        var draft = File.ReadAllText(result.DraftPath);
        // Subject uses an RFC 2047 encoded word, not raw UTF-8 bytes.
        Assert.Contains("Subject: =?UTF-8?B?", draft);
        Assert.DoesNotContain("Subject: Image: café", draft, StringComparison.Ordinal);
        // Filename uses the RFC 2231 extended parameter.
        Assert.Contains("filename*=UTF-8''", draft);
        Assert.Contains("caf%C3%A9%20fran%C3%A7ais.png", draft);
        // Attachment bytes are still present and correct.
        Assert.Contains(Convert.ToBase64String([9, 8, 7]), draft);
    }

    [Fact]
    public void CreateDraftWithAttachmentCore_WhenSourceMissingThrows()
    {
        using var temp = TestDirectory.Create();

        Assert.Throws<FileNotFoundException>(() => EmailShareService.CreateDraftWithAttachmentCore(
            Path.Combine(temp.Path, "missing.png"),
            () => temp.Path,
            DateTimeOffset.Now,
            Guid.NewGuid));
    }

    [Fact]
    public void PruneOldDraftsCore_RemovesExpiredEmailDrafts()
    {
        using var temp = TestDirectory.Create();
        var draftFolder = Path.Combine(temp.Path, "drafts");
        Directory.CreateDirectory(draftFolder);
        var oldDraft = Path.Combine(draftFolder, "images-email-20260501-120000-old.eml");
        var currentDraft = Path.Combine(draftFolder, "images-email-20260513-120000-current.eml");
        var otherFile = Path.Combine(draftFolder, "notes.eml");
        File.WriteAllText(oldDraft, "old");
        File.WriteAllText(currentDraft, "current");
        File.WriteAllText(otherFile, "other");
        File.SetLastWriteTimeUtc(oldDraft, new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(currentDraft, new DateTime(2026, 5, 13, 12, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(otherFile, new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc));

        EmailShareService.PruneOldDraftsCore(
            () => draftFolder,
            new DateTimeOffset(2026, 5, 14, 12, 0, 0, TimeSpan.Zero));

        Assert.False(File.Exists(oldDraft));
        Assert.True(File.Exists(currentDraft));
        Assert.True(File.Exists(otherFile));
    }

    [Fact]
    public void CreateDraftWithAttachmentCore_LeavesTheLocalFoldersOut()
    {
        using var temp = TestDirectory.Create();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "Private Trip")).FullName;
        var source = Path.Combine(folder, "photo.png");
        File.WriteAllBytes(source, [1, 2, 3]);

        var result = EmailShareService.CreateDraftWithAttachmentCore(
            source,
            () => Path.Combine(temp.Path, "drafts"),
            DateTimeOffset.UtcNow,
            Guid.NewGuid);

        var draft = File.ReadAllText(result.DraftPath);
        Assert.Contains("photo.png", draft);
        Assert.DoesNotContain("Private Trip", draft);
        Assert.DoesNotContain(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), draft, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AGeotaggedPhoto_IsAttachedWithoutItsLocation_AndAPhotoWithoutOneGoesByteForByte()
    {
        using var temp = TestDirectory.Create();
        var drafts = Path.Combine(temp.Path, "drafts");
        var geotagged = Path.Combine(temp.Path, "venice.jpg");
        using (var image = new MagickImage(MagickColors.SlateGray, 32, 24))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.GPSLatitudeRef, "N");
            exif.SetValue(ExifTag.GPSLatitude, [new Rational(27, 1), new Rational(6, 1), new Rational(0, 1)]);
            exif.SetValue(ExifTag.GPSLongitudeRef, "W");
            exif.SetValue(ExifTag.GPSLongitude, [new Rational(82, 1), new Rational(27, 1), new Rational(0, 1)]);
            image.SetProfile(exif);
            image.Write(geotagged, MagickFormat.Jpeg);
        }
        var plain = Path.Combine(temp.Path, "plain.png");
        using (var image = new MagickImage(MagickColors.SlateGray, 32, 24))
            image.Write(plain, MagickFormat.Png);

        var stripped = EmailShareService.CreateDraftWithAttachmentCore(
            geotagged, () => drafts, DateTimeOffset.Now, Guid.NewGuid, EmailShareService.WriteCopyWithoutLocation);
        var untouched = EmailShareService.CreateDraftWithAttachmentCore(
            plain, () => drafts, DateTimeOffset.Now, Guid.NewGuid, EmailShareService.WriteCopyWithoutLocation);

        Assert.True(stripped.LocationLeftOut);
        using (var attached = new MagickImage(Attachment(stripped.DraftPath)))
            Assert.Null(attached.GetExifProfile()?.GetValue(ExifTag.GPSLatitude));
        Assert.True(File.Exists(geotagged));
        using (var original = new MagickImage(geotagged))
            Assert.NotNull(original.GetExifProfile()?.GetValue(ExifTag.GPSLatitude));

        Assert.False(untouched.LocationLeftOut);
        Assert.Equal(File.ReadAllBytes(plain), Attachment(untouched.DraftPath));
        // Only the two drafts are left; the location-free copy went once it was attached.
        Assert.Equal(2, Directory.GetFiles(drafts).Length);
    }

    [Fact]
    public void AReadThatFailsPartway_LeavesNoDraftBehind()
    {
        using var temp = TestDirectory.Create();
        var drafts = Path.Combine(temp.Path, "drafts");
        var source = Path.Combine(temp.Path, "big.png");
        File.WriteAllBytes(source, new byte[200_000]);

        Assert.Throws<IOException>(() => EmailShareService.CreateDraftWithAttachmentCore(
            source, () => drafts, DateTimeOffset.Now, Guid.NewGuid,
            openAttachment: path => new FailingStream(File.ReadAllBytes(path), failAfter: 100_000)));

        Assert.Empty(Directory.GetFiles(drafts));
    }

    private static byte[] Attachment(string draftPath)
    {
        var lines = File.ReadAllLines(draftPath);
        var start = Array.FindIndex(lines, line => line.StartsWith("Content-Disposition: attachment", StringComparison.Ordinal)) + 2;
        var end = Array.FindIndex(lines, start, string.IsNullOrEmpty);
        return Convert.FromBase64String(string.Concat(lines[start..end]));
    }

    private sealed class FailingStream(byte[] data, int failAfter) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count)
            => Position >= failAfter ? throw new IOException("The network share went away.") : base.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer)
            => Position >= failAfter ? throw new IOException("The network share went away.") : base.Read(buffer);
    }
}
