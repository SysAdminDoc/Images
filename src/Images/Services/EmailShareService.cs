using System.Globalization;
using System.IO;
using System.Text;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <param name="LocationLeftOut">The attachment is a copy with the photo's location taken out.</param>
public sealed record EmailDraftResult(string DraftPath, string AttachmentFileName, bool LocationLeftOut = false);

/// <summary>The photo has a location that can't be taken out of this file type, so no draft was made.</summary>
public sealed class EmailLocationNotRemovedException(string message, Exception? inner = null) : Exception(message, inner);

public static class EmailShareService
{
    private const int MaxBase64LineLength = 76;
    private const int BinaryReadChunkSize = 57 * 1024;
    private static readonly TimeSpan DraftRetention = TimeSpan.FromDays(7);

    // A draft and the copies it attaches sit here; anything left over from a crash goes with the old drafts.
    private static readonly string[] DraftFilePatterns = ["images-email-*.eml", "images-email-*.partial", ".images-email-*"];

    /// <summary>
    /// Writes an unsent draft with the photo attached. Unless <paramref name="keepLocation"/> is
    /// set, a photo that carries a location is attached as a copy without it, the same as the web
    /// gallery does, since an email travels further than the user can see.
    /// </summary>
    public static EmailDraftResult CreateDraftWithAttachment(string imagePath, bool keepLocation = false)
        => CreateDraftWithAttachmentCore(
            imagePath,
            DraftDirectory,
            DateTimeOffset.Now,
            Guid.NewGuid,
            keepLocation ? null : WriteCopyWithoutLocation);

    public static void PruneOldDrafts()
        => PruneOldDraftsCore(DraftDirectory, DateTimeOffset.Now);

    private static string DraftDirectory()
        => AppStorage.TryGetAppDirectory("email-drafts") ?? Path.Combine(Path.GetTempPath(), "Images", "email-drafts");

    /// <summary>
    /// Writes a copy of the photo without its location when the file itself carries one. False when
    /// there is nothing to take out (a location kept only in a sidecar never travels), so the
    /// original goes byte for byte.
    /// </summary>
    internal static bool WriteCopyWithoutLocation(string sourcePath, string copyPath)
    {
        if (!GpxMatchService.ReadFacts(sourcePath).HasLocation)
            return false;

        File.Copy(sourcePath, copyPath, overwrite: true);
        File.SetAttributes(copyPath, FileAttributes.Normal);
        try
        {
            return MetadataEditService.StripMetadata(copyPath, MetadataStripCategory.Gps).RemovedCount > 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or MagickException)
        {
            throw new EmailLocationNotRemovedException(Strings.EmailLocationNotRemoved, ex);
        }
    }

    internal static void PruneOldDraftsCore(
        Func<string?> getDraftDirectory,
        DateTimeOffset now)
    {
        try
        {
            var draftDirectory = getDraftDirectory();
            if (string.IsNullOrWhiteSpace(draftDirectory))
                return;

            Directory.CreateDirectory(draftDirectory);
            PruneOldDraftFiles(draftDirectory, now);
        }
        catch
        {
            // Draft cleanup is opportunistic; failure should not affect startup.
        }
    }

    /// <param name="writeCopyWithoutLocation">Writes a location-free copy at the second path and
    /// says whether it did; null attaches the original.</param>
    /// <param name="openAttachment">Opens the file to attach; tests use it to fail partway.</param>
    internal static EmailDraftResult CreateDraftWithAttachmentCore(
        string imagePath,
        Func<string?> getDraftDirectory,
        DateTimeOffset now,
        Func<Guid> newGuid,
        Func<string, string, bool>? writeCopyWithoutLocation = null,
        Func<string, Stream>? openAttachment = null)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            throw new ArgumentException(Strings.AdjustImagePathRequired, nameof(imagePath));

        var sourcePath = Path.GetFullPath(imagePath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException(Strings.ShareImageFileNotFound, sourcePath);

        var draftDirectory = getDraftDirectory()
            ?? throw new InvalidOperationException(Strings.EmailDraftFolderFailed);
        Directory.CreateDirectory(draftDirectory);

        PruneOldDraftFiles(draftDirectory, now);

        var fileName = Path.GetFileName(sourcePath);
        var draftName = $"images-email-{now:yyyyMMdd-HHmmss}-{newGuid():N}.eml";
        var draftPath = Path.Combine(draftDirectory, draftName);
        var boundary = "----=_Images_" + newGuid().ToString("N");
        // The draft is written under another name and renamed when whole, so a read that fails
        // partway never leaves a truncated draft for the mail app to pick up.
        var partialPath = Path.ChangeExtension(draftPath, ".partial");
        var copyPath = Path.Combine(draftDirectory, $".images-email-{newGuid():N}{Path.GetExtension(sourcePath)}");
        var locationLeftOut = false;
        try
        {
            var attachmentPath = sourcePath;
            if (writeCopyWithoutLocation is not null && writeCopyWithoutLocation(sourcePath, copyPath))
            {
                attachmentPath = copyPath;
                locationLeftOut = true;
            }

            using (var writer = new StreamWriter(partialPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                WriteDraft(writer, fileName, boundary, attachmentPath, openAttachment ?? File.OpenRead);
            File.Move(partialPath, draftPath);
        }
        finally
        {
            TryDelete(partialPath);
            TryDelete(copyPath);
        }

        return new EmailDraftResult(draftPath, fileName, locationLeftOut);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Pruning clears it with the old drafts.
        }
    }

    private static void WriteDraft(StreamWriter writer, string fileName, string boundary, string attachmentPath, Func<string, Stream> openAttachment)
    {
        writer.NewLine = "\r\n";
        writer.WriteLine("X-Unsent: 1");
        writer.WriteLine("To:");
        writer.WriteLine("Subject: " + EncodeHeaderValue(Strings.Format(nameof(Strings.EmailSubjectFormat), fileName)));
        writer.WriteLine("MIME-Version: 1.0");
        writer.WriteLine($"Content-Type: multipart/mixed; boundary=\"{boundary}\"");
        writer.WriteLine();
        writer.WriteLine($"--{boundary}");
        writer.WriteLine("Content-Type: text/plain; charset=utf-8");
        writer.WriteLine("Content-Transfer-Encoding: quoted-printable");
        writer.WriteLine();
        writer.WriteLine(EncodeQuotedPrintable(Strings.EmailBody));
        writer.WriteLine();
        writer.WriteLine($"--{boundary}");
        writer.WriteLine($"Content-Type: application/octet-stream; {EncodeFileNameParameter("name", fileName)}");
        writer.WriteLine("Content-Transfer-Encoding: base64");
        writer.WriteLine($"Content-Disposition: attachment; {EncodeFileNameParameter("filename", fileName)}");
        writer.WriteLine();
        WriteAttachmentBase64(attachmentPath, writer, openAttachment);
        writer.WriteLine();
        writer.WriteLine($"--{boundary}--");
    }

    private static void WriteAttachmentBase64(string sourcePath, TextWriter writer, Func<string, Stream> openAttachment)
    {
        using var stream = openAttachment(sourcePath);
        var buffer = new byte[BinaryReadChunkSize];
        int read;
        // ReadAtLeast fills the buffer across short reads (permitted by the
        // Stream contract on network/SMB files); encoding a partial buffer
        // whose length isn't a multiple of 3 would emit '=' padding mid-stream
        // and corrupt the attachment.
        while ((read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)) > 0)
        {
            var encoded = Convert.ToBase64String(buffer, 0, read);
            for (var offset = 0; offset < encoded.Length; offset += MaxBase64LineLength)
                writer.WriteLine(encoded.Substring(offset, Math.Min(MaxBase64LineLength, encoded.Length - offset)));

            if (read < buffer.Length)
                break;
        }
    }

    private static void PruneOldDraftFiles(string draftDirectory, DateTimeOffset now)
    {
        try
        {
            var cutoff = now - DraftRetention;
            foreach (var file in DraftFilePatterns.SelectMany(pattern => Directory.EnumerateFiles(draftDirectory, pattern)))
            {
                var info = new FileInfo(file);
                if (info.LastWriteTimeUtc < cutoff.UtcDateTime)
                    info.Delete();
            }
        }
        catch
        {
            // Draft cleanup is opportunistic; failure should not block creating the requested email.
        }
    }

    private static string StripCrlf(string value)
        => value.Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal);

    private static bool IsAscii(string value)
    {
        foreach (var c in value)
        {
            if (c > '\x7F')
                return false;
        }

        return true;
    }

    /// <summary>
    /// RFC 2047 encoded-word for a header value. ASCII values pass through so
    /// clients render them verbatim; non-ASCII values are B-encoded in UTF-8,
    /// chunked so each encoded word stays within the 75-char limit and folded
    /// with continuation whitespace.
    /// </summary>
    private static string EncodeHeaderValue(string value)
    {
        value = StripCrlf(value);
        if (IsAscii(value))
            return value;

        var sb = new StringBuilder();
        var chunk = new List<byte>(48);

        void FlushChunk()
        {
            if (chunk.Count == 0)
                return;
            if (sb.Length > 0)
                sb.Append("\r\n "); // folding whitespace between encoded words
            sb.Append("=?UTF-8?B?").Append(Convert.ToBase64String(chunk.ToArray())).Append("?=");
            chunk.Clear();
        }

        Span<byte> runeBytes = stackalloc byte[4];
        foreach (var rune in value.EnumerateRunes())
        {
            var written = rune.EncodeToUtf8(runeBytes);
            // Keep the base64 payload (chunk*4/3) under ~63 chars so the whole
            // encoded word fits in 75; never split a UTF-8 rune across words.
            if (chunk.Count + written > 45)
                FlushChunk();
            for (var i = 0; i < written; i++)
                chunk.Add(runeBytes[i]);
        }

        FlushChunk();
        return sb.ToString();
    }

    /// <summary>
    /// Emits a MIME parameter (name=/filename=). ASCII values use a normal
    /// quoted-string; non-ASCII values use the RFC 2231 extended syntax
    /// (<c>name*=UTF-8''pct-encoded</c>) so mail clients decode them correctly.
    /// </summary>
    private static string EncodeFileNameParameter(string parameter, string value)
    {
        value = StripCrlf(value);
        if (IsAscii(value) && !value.Contains('"', StringComparison.Ordinal))
            return $"{parameter}=\"{value}\"";

        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            // RFC 2231 attribute-char set: keep unreserved token chars literal.
            if ((b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z') || (b >= '0' && b <= '9') ||
                b is (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~')
                sb.Append((char)b);
            else
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }

        return $"{parameter}*=UTF-8''{sb}";
    }

    /// <summary>
    /// Quoted-printable encoding for a text-body line, with soft line breaks so
    /// no line exceeds 76 characters (RFC 2045). The body declares
    /// quoted-printable, so non-ASCII source paths must actually be encoded.
    /// </summary>
    private static string EncodeQuotedPrintable(string text)
    {
        text = StripCrlf(text);
        var sb = new StringBuilder();
        var lineLength = 0;

        void Emit(string token)
        {
            if (lineLength + token.Length > 75)
            {
                sb.Append("=\r\n");
                lineLength = 0;
            }

            sb.Append(token);
            lineLength += token.Length;
        }

        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            if (b is >= 33 and <= 126 && b != (byte)'=')
                Emit(((char)b).ToString());
            else if (b is (byte)' ' or (byte)'\t')
                Emit(((char)b).ToString());
            else
                Emit("=" + b.ToString("X2", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }
}
