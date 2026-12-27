using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class RecoveryCenterWindowTests
{
    // V140-134: a location write put back from the Recovery Center, not through Undo, moves the
    // photo back on the catalog's map at once, for a JPEG and for a photo whose sidecar holds it.
    [Fact]
    public void Restore_OfALocationWrite_PutsTheCatalogRowBackAtOnce()
        => WindowThread.Run(async () =>
        {
            using var temp = TestDirectory.Create();
            var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
            var jpeg = Path.Combine(photos, "sydney.jpg");
            File.WriteAllBytes(jpeg, JpegMetadataRewriteTests.Jpeg((0xE1, MetadataLocationTests.ExifWithLocation(littleEndian: true))));
            var png = Path.Combine(photos, "plain.png");
            using (var image = new MagickImage(MagickColors.Gold, 16, 8))
                image.Write(png);
            var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
            catalog.Rebuild([photos]);
            var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
            var writer = new MetadataWriteService(recovery, JpegMetadataRewriteTests.Backup(temp.Path), () => catalog);
            writer.Write(jpeg, MetadataLocationTests.Location("45.5, -122.6"), "Details", "jpeg");
            writer.Write(png, MetadataLocationTests.Location("45.5, -122.6"), "Details", "png");
            MetadataLocationTests.At(catalog, jpeg, 45.5, -122.6);
            MetadataLocationTests.At(catalog, png, 45.5, -122.6);

            var window = new RecoveryCenterWindow(recovery, paths => MetadataWriteService.RefreshCatalogLocations(catalog, paths));
            try
            {
                window.RecordsList.SelectedItem = window.RecordsList.Items.Cast<RecoveryActionRecord>().Single(record => record.BatchId == "jpeg");
                await window.RestoreSelectedAsync();
                MetadataLocationTests.At(catalog, jpeg, -33.856778, 151.215333);

                window.RecordsList.SelectedItem = window.RecordsList.Items.Cast<RecoveryActionRecord>().Single(record => record.BatchId == "png");
                await window.RestoreSelectedBatchAsync();
                Assert.False(File.Exists(png + ".xmp"));
                Assert.False(catalog.GetByPath(png)!.ExifFacts.HasGeo);
            }
            finally
            {
                window.Close();
            }
        });

    // V140-308: a kept backup shows the name it would go back under; the user can change it before
    // Restore, or Discard the backup instead, and the window does what they chose without asking.
    [Fact]
    public void LeftoverBackup_RestoresUnderTheTypedName_OrIsDiscarded()
        => WindowThread.Run(async () =>
        {
            using var temp = TestDirectory.Create();
            var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
            var bin = Directory.CreateDirectory(Path.Combine(temp.Path, "bin")).FullName;
            var first = Path.Combine(photos, $".images-jpegtran-backup-{Guid.NewGuid():N}.jpg");
            var second = Path.Combine(photos, $".images-jpegtran-backup-{Guid.NewGuid():N}.jpg");
            File.WriteAllText(first, "first");
            File.WriteAllText(second, "second");
            var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
            var keep = recovery.RecordLeftoverBackup(first, Path.Combine(photos, "Recovered photo 1.jpg"), "Kept", "Kept a backup.")!;
            var drop = recovery.RecordLeftoverBackup(second, Path.Combine(photos, "Recovered photo 2.jpg"), "Kept", "Kept a backup.")!;
            var discarded = new List<string>();

            var window = new RecoveryCenterWindow(recovery, _ => { }, path =>
            {
                discarded.Add(path);
                File.Move(path, Path.Combine(bin, "$R000001.jpg"));
                return RecycleBinDeleteResult.Deleted(Path.GetFileName(path), Path.Combine(bin, "$R000001.jpg"));
            });
            try
            {
                window.RecordsList.SelectedItem = window.RecordsList.Items.Cast<RecoveryActionRecord>().Single(record => record.Id == keep.Id);
                Assert.Equal(System.Windows.Visibility.Visible, window.LeftoverPanel.Visibility);
                Assert.Equal("Recovered photo 1.jpg", window.LeftoverNameBox.Text);
                window.LeftoverNameBox.Text = "Holiday";
                await window.RestoreSelectedAsync();
                Assert.Equal("first", File.ReadAllText(Path.Combine(photos, "Holiday.jpg")));
                Assert.False(File.Exists(first));

                window.RecordsList.SelectedItem = window.RecordsList.Items.Cast<RecoveryActionRecord>().Single(record => record.Id == drop.Id);
                Assert.Equal("Recovered photo 2.jpg", window.LeftoverNameBox.Text);
                await window.DiscardSelectedAsync();
                Assert.Equal([second], discarded);
                Assert.False(File.Exists(second));
                Assert.Equal(System.Windows.Visibility.Collapsed, window.LeftoverPanel.Visibility);
                Assert.Equal(["Holiday.jpg"], Directory.GetFiles(photos).Select(Path.GetFileName));
            }
            finally
            {
                window.Close();
            }
        });
}
