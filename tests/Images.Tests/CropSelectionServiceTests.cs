using Images.Services;

namespace Images.Tests;

public sealed class CropSelectionServiceTests
{
    [Fact]
    public void Normalize_ClampsSelectionToImageBounds()
    {
        var selection = CropSelectionService.Normalize(
            new PixelSelection(-3, 2, 20, 12),
            pixelWidth: 10,
            pixelHeight: 8);

        Assert.Equal(new PixelSelection(0, 2, 10, 6), selection);
    }

    [Fact]
    public void Normalize_RejectsEmptyOrDimensionlessImages()
    {
        Assert.Null(CropSelectionService.Normalize(new PixelSelection(0, 0, 0, 4), 10, 8));
        Assert.Null(CropSelectionService.Normalize(new PixelSelection(0, 0, 4, 4), 0, 8));
        Assert.Null(CropSelectionService.Normalize(null, 10, 8));
    }

    [Fact]
    public void CreateSelection_FreeAspectMatchesRawDrag()
    {
        var selection = CropSelectionService.CreateSelection(
            new PixelCoordinate(1, 1),
            new PixelCoordinate(5, 3),
            CropSelectionService.FreeAspectPreset,
            pixelWidth: 10,
            pixelHeight: 10);

        Assert.Equal(new PixelSelection(1, 1, 5, 3), selection);
    }

    [Fact]
    public void CreateSelection_SquareAspectPreservesDragDirection()
    {
        var square = CropSelectionService.FindAspectPreset("square")!;

        var selection = CropSelectionService.CreateSelection(
            new PixelCoordinate(8, 8),
            new PixelCoordinate(3, 6),
            square,
            pixelWidth: 10,
            pixelHeight: 10);

        Assert.Equal(new PixelSelection(6, 6, 3, 3), selection);
    }

    [Fact]
    public void CreateSelection_WideAspectClampsInsideImageBounds()
    {
        var wide = CropSelectionService.FindAspectPreset("16x9")!;

        var selection = CropSelectionService.CreateSelection(
            new PixelCoordinate(8, 4),
            new PixelCoordinate(9, 9),
            wide,
            pixelWidth: 10,
            pixelHeight: 10);

        Assert.Equal(new PixelSelection(8, 4, 2, 1), selection);
    }

    [Fact]
    public void TypedFields_MoveAndResizeInsideThePictureAndKeepTheAspect()
    {
        var largest = CropSelectionService.Largest(1.5, 400, 300);
        Assert.Equal(new PixelSelection(0, 16, 400, 267), largest);
        Assert.Equal(new PixelSelection(50, 0, 300, 300), CropSelectionService.Largest(1, 400, 300));

        var resized = CropSelectionService.WithField(largest, RegionField.Width, 200, 400, 300, 1.5);
        Assert.Equal(new PixelSelection(0, 16, 200, 133), resized);
        Assert.Equal(new PixelSelection(200, 16, 200, 133), CropSelectionService.WithField(resized, RegionField.Left, 9999, 400, 300, 1.5));

        Assert.Equal(new PixelSelection(10, 250, 50, 50), CropSelectionService.WithField(new PixelSelection(10, 250, 50, 20), RegionField.Height, 500, 400, 300, 0));
        Assert.Equal(new PixelSelection(0, 0, 120, 300), CropSelectionService.WithField(null, RegionField.Width, 120, 400, 300, 0));
    }

    [Fact]
    public void ToEditParameters_UsesInvariantPixelCoordinates()
    {
        var parameters = CropSelectionService.ToEditParameters(new PixelSelection(1, 2, 3, 4));

        Assert.Equal("1", parameters["x"]);
        Assert.Equal("2", parameters["y"]);
        Assert.Equal("3", parameters["width"]);
        Assert.Equal("4", parameters["height"]);
    }
}
