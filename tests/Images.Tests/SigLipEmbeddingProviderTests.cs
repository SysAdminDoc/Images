using System.IO;
using Images.Services;

namespace Images.Tests;

/// <summary>
/// SigLIP 2 against its real files. Set IMAGES_TEST_SEMANTIC_MODELS to a folder holding the
/// SigLIP 2 and CLIP files under their Model Manager file names; the tests import them once
/// into a model root inside that folder.
/// </summary>
public sealed class SigLipEmbeddingProviderTests
{
    // Each photo in Fixtures/semantic-labelled and the caption that should find it.
    private static readonly (string File, string Caption)[] Labelled =
    [
        ("airplane.jpg", "a photo of an airplane"),
        ("beach.jpg", "a photo of a beach"),
        ("bicycle.jpg", "a photo of a bicycle"),
        ("bridge.jpg", "a photo of a bridge"),
        ("car.jpg", "a photo of a car"),
        ("cat.jpg", "a photo of a cat"),
        ("clock.jpg", "a photo of a clock"),
        ("coffee.jpg", "a photo of a cup of coffee"),
        ("dog.jpg", "a photo of a dog"),
        ("forest.jpg", "a photo of a forest"),
        ("goldfish.jpg", "a photo of a goldfish"),
        ("guitar.jpg", "a photo of a guitar"),
        ("horse.jpg", "a photo of a horse"),
        ("mountain.jpg", "a photo of a mountain"),
        ("parrot.jpg", "a photo of a parrot"),
        ("pizza.jpg", "a photo of a pizza"),
        ("sailboat.jpg", "a photo of a sailboat"),
        ("skyline.jpg", "a photo of a city skyline"),
        ("sunflower.jpg", "a photo of a sunflower"),
        ("train.jpg", "a photo of a train"),
    ];

    [Fact]
    public void Tokenizer_MatchesSentencePiece()
    {
        var folder = ModelFolder();
        var tokenizer = SigLipTokenizer.Load(Path.Combine(folder, "siglip2-base-p16-224-tokenizer.model"));

        // Expected ids come from Google's sentencepiece 0.2.3 reading the same tokenizer.model.
        AssertTokens([235250, 2686, 576, 476, 5929], tokenizer.Encode("A Photo of a DOG"));
        AssertTokens([78231, 140, 3533, 139, 1175, 8318], tokenizer.Encode("sunset   over  the beach"));
        AssertTokens([19485, 235372, 201249], tokenizer.Encode("東京の夜景"));

        var longText = tokenizer.Encode(string.Join(' ', Enumerable.Repeat("photo", 200)));
        Assert.Equal(SigLipTokenizer.ContextLength, longText.Length);
        Assert.Equal(SigLipTokenizer.EndOfTextId, longText[^1]);
        Assert.DoesNotContain(SigLipTokenizer.PadId, longText);
    }

    [Fact]
    public void LabelledPhotos_RankAtLeastAsWellAsClip()
    {
        var manager = ImportedModels(ModelFolder());
        using var siglip = SigLipEmbeddingProvider.TryCreate(manager);
        using var clip = ClipEmbeddingProvider.TryCreate(manager);
        Assert.NotNull(siglip);
        Assert.NotNull(clip);

        var siglipHits = TopOneHits(siglip, siglip.TextMatchScore);
        var clipHits = TopOneHits(clip, cosine => cosine);
        TestContext.Current.TestOutputHelper?.WriteLine($"Top-1 on {Labelled.Length} photos: SigLIP 2 {siglipHits}, CLIP {clipHits}");

        Assert.True(siglipHits >= clipHits, $"SigLIP 2 found {siglipHits} of {Labelled.Length}, CLIP {clipHits}.");
        Assert.True(siglipHits >= Labelled.Length - 1, $"SigLIP 2 found only {siglipHits} of {Labelled.Length}.");
    }

    private static int TopOneHits(ISemanticEmbeddingProvider provider, Func<double, double> score)
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "semantic-labelled");
        var photos = Labelled
            .Select(item => Normalize(provider.EmbedImage(new SemanticAssetEmbeddingInput(Asset(Path.Combine(fixtures, item.File))))))
            .ToArray();
        Assert.All(photos, vector => Assert.Contains(vector, value => value != 0));

        var hits = 0;
        for (var i = 0; i < Labelled.Length; i++)
        {
            var text = Normalize(provider.EmbedText(Labelled[i].Caption));
            var best = Enumerable.Range(0, photos.Length).MaxBy(j => score(Dot(text, photos[j])));
            if (best == i)
                hits++;
            else
                TestContext.Current.TestOutputHelper?.WriteLine($"{provider.ModelId}: '{Labelled[i].Caption}' ranked {Labelled[best].File} first");
        }

        return hits;
    }

    private static CatalogAssetRecord Asset(string path)
    {
        var info = new FileInfo(path);
        return new CatalogAssetRecord(path, path, info.Length, info.CreationTimeUtc, info.LastWriteTimeUtc, 0, 0, "jpg", "jpeg", null, [], null, null, DateTimeOffset.UtcNow);
    }

    private static ModelManagerService ImportedModels(string folder)
    {
        var manager = new ModelManagerService(getModelRoot: () => Path.Combine(folder, "root"));
        var wanted = new[]
        {
            SigLipEmbeddingProvider.TextModelId, SigLipEmbeddingProvider.VisionModelId, SigLipEmbeddingProvider.TokenizerId,
            ClipEmbeddingProvider.TextModelId, ClipEmbeddingProvider.VisionModelId, ClipEmbeddingProvider.TokenizerId, ClipEmbeddingProvider.PreprocessorId
        };
        foreach (var model in manager.GetSnapshot().Models.Where(model => wanted.Contains(model.Definition.Id) && !model.IsReady))
        {
            var result = manager.ImportLocalModel(model.Definition.Id, Path.Combine(folder, model.Definition.FileName));
            Assert.Equal(LocalModelImportStatus.Imported, result.Status);
        }

        return manager;
    }

    private static string ModelFolder()
    {
        var folder = Environment.GetEnvironmentVariable("IMAGES_TEST_SEMANTIC_MODELS");
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            Assert.Skip("Set IMAGES_TEST_SEMANTIC_MODELS to a folder with the SigLIP 2 and CLIP model files to run these.");
        return folder;
    }

    private static void AssertTokens(long[] expected, long[] actual)
    {
        Assert.Equal(SigLipTokenizer.ContextLength, actual.Length);
        Assert.Equal(expected.Append(SigLipTokenizer.EndOfTextId), actual.Take(expected.Length + 1));
        Assert.All(actual.Skip(expected.Length + 1), id => Assert.Equal(SigLipTokenizer.PadId, id));
    }

    private static float[] Normalize(IReadOnlyList<float> vector)
    {
        var length = Math.Sqrt(vector.Sum(value => (double)value * value));
        return vector.Select(value => (float)(value / length)).ToArray();
    }

    private static double Dot(float[] a, float[] b)
    {
        var sum = 0.0;
        for (var i = 0; i < a.Length; i++)
            sum += a[i] * b[i];
        return sum;
    }
}
