using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record FaceClusterMember(
    string SourcePath,
    int FaceIndex,
    FaceDetection Detection);

public sealed record FaceCluster(
    int ClusterId,
    IReadOnlyList<FaceClusterMember> Members);

public sealed record FaceClusterResult(
    IReadOnlyList<FaceCluster> Clusters,
    IReadOnlyList<FaceEmbedding> RejectedFaces)
{
    /// <summary>
    /// Usable faces left out of grouping because the batch held more than
    /// <see cref="FaceClusterService.MaxClusteredFaces"/>. Empty for an ordinary batch.
    /// </summary>
    public IReadOnlyList<FaceEmbedding> FacesOverLimit { get; init; } = [];
}

public static class FaceClusterService
{
    // OpenCV's SFace model card publishes 0.363 cosine similarity as the LFW same-identity
    // operating threshold. Keep it visible and caller-adjustable instead of hiding a magic gate.
    public const double DefaultSimilarityThreshold = 0.363;

    // Grouping compares every face with every other one, so the work grows with the square of
    // the count. 2,000 faces is about two million comparisons (around a second); a folder of
    // crowd photos can hold far more. Faces past the limit are returned in FacesOverLimit, in
    // input order, instead of being grouped.
    public const int MaxClusteredFaces = 2_000;

    private static readonly ILogger Log = Images.Services.Log.Get(nameof(FaceClusterService));

    public static FaceClusterResult Cluster(
        IEnumerable<FaceEmbedding> embeddings,
        double similarityThreshold = DefaultSimilarityThreshold)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        if (similarityThreshold is < -1 or > 1)
            throw new ArgumentOutOfRangeException(nameof(similarityThreshold));

        var all = embeddings.ToArray();
        var usable = all.Where(face => face.IsAccepted).ToArray();
        var accepted = usable.Length > MaxClusteredFaces ? usable[..MaxClusteredFaces] : usable;
        var overLimit = usable.Length > MaxClusteredFaces ? usable[MaxClusteredFaces..] : [];
        if (overLimit.Length > 0)
        {
            Log.LogWarning(
                "Face grouping considered the first {Limit} of {Total} faces; {Skipped} were left ungrouped",
                MaxClusteredFaces,
                usable.Length,
                overLimit.Length);
        }

        var parents = Enumerable.Range(0, accepted.Length).ToArray();
        for (var left = 0; left < accepted.Length; left++)
        {
            for (var right = left + 1; right < accepted.Length; right++)
            {
                if (FaceRecognitionService.CosineSimilarity(
                        accepted[left].Vector!,
                        accepted[right].Vector!) >= similarityThreshold)
                {
                    Union(parents, left, right);
                }
            }
        }

        var groups = accepted
            .Select((face, index) => (Face: face, Index: index, Root: Find(parents, index)))
            .GroupBy(item => item.Root)
            .OrderBy(group => group.Min(item => item.Index))
            .Select((group, clusterIndex) => new FaceCluster(
                clusterIndex + 1,
                group.Select(item => new FaceClusterMember(
                    item.Face.SourcePath,
                    item.Face.FaceIndex,
                    item.Face.Detection)).ToArray()))
            .ToArray();

        return new FaceClusterResult(groups, all.Where(face => !face.IsAccepted).ToArray())
        {
            FacesOverLimit = overLimit,
        };
    }

    private static int Find(int[] parents, int value)
    {
        while (parents[value] != value)
        {
            parents[value] = parents[parents[value]];
            value = parents[value];
        }
        return value;
    }

    private static void Union(int[] parents, int left, int right)
    {
        var leftRoot = Find(parents, left);
        var rightRoot = Find(parents, right);
        if (leftRoot != rightRoot)
            parents[rightRoot] = leftRoot;
    }
}
