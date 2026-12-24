using Images.Services;

namespace Images.Tests;

// Cluster_StaysWithinATimeBudgetForACrowdFolder takes under a second alone and over ten in
// parallel with the rest of the suite, so this class runs with the other timing tests.
[Collection("TimingSensitive")]
public sealed class FaceClusterServiceTests
{
    [Fact]
    public void Cluster_GroupsSimilarEmbeddingsAndKeepsDissimilarFaceSeparate()
    {
        var detection = new FaceDetection(0, 0, 100, 100, 0.95, []);
        FaceEmbedding[] faces =
        [
            new("a.jpg", 0, detection, FaceEmbeddingQuality.Accepted, null, [1, 0]),
            new("b.jpg", 0, detection, FaceEmbeddingQuality.Accepted, null, [0.99f, 0.05f]),
            new("c.jpg", 0, detection, FaceEmbeddingQuality.Accepted, null, [0, 1]),
        ];

        var result = FaceClusterService.Cluster(faces, similarityThreshold: 0.8);

        Assert.Equal(2, result.Clusters.Count);
        Assert.Equal(2, result.Clusters[0].Members.Count);
        Assert.Single(result.Clusters[1].Members);
    }

    [Fact]
    public void Cluster_ReportsQualityRejectedFacesWithoutVectors()
    {
        var detection = new FaceDetection(0, 0, 20, 20, 0.9, []);
        var rejected = new FaceEmbedding(
            "small.jpg", 0, detection, FaceEmbeddingQuality.FaceTooSmall, "too small", null);

        var result = FaceClusterService.Cluster([rejected]);

        Assert.Empty(result.Clusters);
        Assert.Equal(rejected, Assert.Single(result.RejectedFaces));
    }

    [Fact]
    public void Cluster_StaysWithinATimeBudgetForACrowdFolder()
    {
        // 12,000 faces is 72 million pairs if every face is compared with every other one.
        var faces = BuildDistinctFaces(12_000);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = FaceClusterService.Cluster(faces);
        watch.Stop();

        Assert.NotEmpty(result.Clusters);
        Assert.True(
            watch.Elapsed < TimeSpan.FromSeconds(4),
            $"Clustering 12,000 faces took {watch.Elapsed.TotalSeconds:F1} s.");
    }

    [Fact]
    public void Cluster_LeavesFacesPastTheLimitUngroupedAndReportsThem()
    {
        var faces = BuildDistinctFaces(FaceClusterService.MaxClusteredFaces + 25);

        var result = FaceClusterService.Cluster(faces);

        Assert.Equal(FaceClusterService.MaxClusteredFaces, result.Clusters.Sum(cluster => cluster.Members.Count));
        Assert.Equal(faces[FaceClusterService.MaxClusteredFaces..], result.FacesOverLimit);
        Assert.Empty(result.RejectedFaces);
    }

    [Fact]
    public void Cluster_BelowTheLimit_NumbersGroupsByFirstAppearanceAndReportsNothingOverLimit()
    {
        var detection = new FaceDetection(0, 0, 100, 100, 0.95, []);
        FaceEmbedding[] faces =
        [
            new("a.jpg", 0, detection, FaceEmbeddingQuality.Accepted, null, [0, 1]),
            new("b.jpg", 0, detection, FaceEmbeddingQuality.Accepted, null, [1, 0]),
            new("c.jpg", 0, detection, FaceEmbeddingQuality.Accepted, null, [0.02f, 0.99f]),
            new("d.jpg", 0, detection, FaceEmbeddingQuality.Accepted, null, [0.99f, 0.02f]),
        ];

        var result = FaceClusterService.Cluster(faces, similarityThreshold: 0.8);

        Assert.Equal(2, result.Clusters.Count);
        Assert.Equal(["a.jpg", "c.jpg"], result.Clusters[0].Members.Select(member => member.SourcePath));
        Assert.Equal(["b.jpg", "d.jpg"], result.Clusters[1].Members.Select(member => member.SourcePath));
        Assert.Equal([1, 2], result.Clusters.Select(cluster => cluster.ClusterId));
        Assert.Empty(result.FacesOverLimit);
    }

    private static FaceEmbedding[] BuildDistinctFaces(int count)
    {
        var detection = new FaceDetection(0, 0, 100, 100, 0.95, []);
        var random = new Random(20261224);
        var faces = new FaceEmbedding[count];
        for (var index = 0; index < count; index++)
        {
            var vector = new float[128];
            for (var dimension = 0; dimension < vector.Length; dimension++)
                vector[dimension] = (float)(random.NextDouble() * 2 - 1);
            faces[index] = new FaceEmbedding(
                $"photo-{index / 40:D4}.jpg", index % 40, detection, FaceEmbeddingQuality.Accepted, null, vector);
        }

        return faces;
    }
}
