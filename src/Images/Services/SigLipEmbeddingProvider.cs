using System.IO;
using Images.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Images.Services;

/// <summary>
/// SigLIP 2 base (patch 16, 224 px) as a semantic search model. The int8 text and fp16 vision
/// halves come from onnx-community's export; text scores go through SigLIP's sigmoid.
/// </summary>
public sealed class SigLipEmbeddingProvider : ISemanticEmbeddingProvider, IDisposable
{
    public const string TextModelId = "siglip2-base-p16-224-text-int8";
    public const string VisionModelId = "siglip2-base-p16-224-vision-fp16";
    public const string TokenizerId = "siglip2-base-p16-224-tokenizer";
    public const string SemanticModelId = "siglip2-base-p16-224";

    private const int EmbeddingDimensions = 768;

    // logit_scale and logit_bias from google/siglip2-base-patch16-224 (commit 75de2d55) model.safetensors.
    internal const double LogitScale = 4.724453449249268;
    internal const double LogitBias = -16.771724700927734;
    private static readonly double LogitScaleExp = Math.Exp(LogitScale);

    private static readonly ILogger _log = Log.Get(nameof(SigLipEmbeddingProvider));

    private readonly InferenceSession _textSession;
    private readonly InferenceSession _visionSession;
    private readonly SigLipTokenizer _tokenizer;
    private readonly ClipImagePreprocessor _preprocessor = new([0.5f, 0.5f, 0.5f], [0.5f, 0.5f, 0.5f]);
    private readonly ReaderWriterLockSlim _sessionLock = new();
    private volatile bool _disposed;

    private SigLipEmbeddingProvider(
        InferenceSession textSession,
        InferenceSession visionSession,
        SigLipTokenizer tokenizer,
        string statusText)
    {
        _textSession = textSession;
        _visionSession = visionSession;
        _tokenizer = tokenizer;
        StatusText = statusText;
    }

    public string ProviderId => "siglip-onnx-local";
    public string ModelId => SemanticModelId;
    public int Dimensions => EmbeddingDimensions;
    public string StatusText { get; }

    /// <summary>SigLIP's pairwise sigmoid, so a score reads as how likely the text describes the photo.</summary>
    public double TextMatchScore(double cosine)
        => 1.0 / (1.0 + Math.Exp(-(cosine * LogitScaleExp + LogitBias)));

    public static SigLipEmbeddingProvider? TryCreate(ModelManagerService? modelManager = null)
    {
        var manager = modelManager ?? new ModelManagerService();
        var snapshot = manager.GetSnapshot();

        var textModel = snapshot.Models.FirstOrDefault(m => m.Definition.Id == TextModelId);
        var visionModel = snapshot.Models.FirstOrDefault(m => m.Definition.Id == VisionModelId);
        var tokenizerModel = snapshot.Models.FirstOrDefault(m => m.Definition.Id == TokenizerId);

        if (textModel?.IsReady != true || visionModel?.IsReady != true || tokenizerModel?.IsReady != true)
        {
            _log.LogWarning(
                "SigLIP provider unavailable: text={TextReady}, vision={VisionReady}, tokenizer={TokenizerReady}",
                textModel?.IsReady == true,
                visionModel?.IsReady == true,
                tokenizerModel?.IsReady == true);
            return null;
        }

        try
        {
            var tokenizer = SigLipTokenizer.Load(tokenizerModel.InstalledPath!);
            var (textSession, visionSession, runtime) = OnnxRuntimeService.CreateSessionPair(
                textModel.InstalledPath!,
                visionModel.InstalledPath!);
            return new SigLipEmbeddingProvider(textSession, visionSession, tokenizer,
                Strings.Format(nameof(Strings.SigLipReadyFormat), runtime.DetailLabel));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "SigLIP provider creation failed");
            return null;
        }
    }

    public IReadOnlyList<float> EmbedText(string query)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tensor = new DenseTensor<long>(_tokenizer.Encode(query), [1, SigLipTokenizer.ContextLength]);
        return Run(_textSession, "input_ids", NamedOnnxValue.CreateFromTensor(InputName(_textSession, "input_ids"), tensor));
    }

    public IReadOnlyList<float> EmbedImage(SemanticAssetEmbeddingInput input)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var path = input.Asset.SourcePath;
        // An online-only photo isn't downloaded to be indexed.
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || CloudFileState.IsOnlineOnly(path))
            return new float[EmbeddingDimensions];

        float[] pixels;
        try
        {
            pixels = _preprocessor.Preprocess(path);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "SigLIP image preprocessing failed for {Path}", path);
            return new float[EmbeddingDimensions];
        }

        var tensor = new DenseTensor<float>(pixels, [1, 3, ClipImagePreprocessor.ImageSize, ClipImagePreprocessor.ImageSize]);
        return Run(_visionSession, "pixel_values", NamedOnnxValue.CreateFromTensor(InputName(_visionSession, "pixel_values"), tensor));
    }

    public string DescribeAsset(CatalogAssetRecord asset)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(asset.SourcePath))
            parts.Add(Path.GetFileNameWithoutExtension(asset.SourcePath));
        if (!string.IsNullOrWhiteSpace(asset.Format))
            parts.Add(asset.Format);
        return string.Join(" | ", parts);
    }

    public void Dispose()
    {
        _sessionLock.EnterWriteLock();
        try
        {
            if (_disposed) return;
            _disposed = true;
            _textSession.Dispose();
            _visionSession.Dispose();
        }
        finally
        {
            _sessionLock.ExitWriteLock();
        }
    }

    private static string InputName(InferenceSession session, string preferred)
        => session.InputNames.Contains(preferred) ? preferred : session.InputNames[0];

    // The pooled output is SigLIP's embedding; both halves name it pooler_output.
    private float[] Run(InferenceSession session, string what, NamedOnnxValue input)
    {
        _sessionLock.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var results = session.Run([input]);
            var output = results.FirstOrDefault(r => r.Name == "pooler_output") ?? results.Last();
            var tensor = output.AsTensor<float>();
            if (tensor.Length < EmbeddingDimensions)
                throw new InvalidOperationException(Strings.FormatPlural(
                    "SigLipOutputLengthFormat", tensor.Length, what, tensor.Length, EmbeddingDimensions));

            var embedding = new float[EmbeddingDimensions];
            for (var i = 0; i < EmbeddingDimensions; i++)
                embedding[i] = tensor.GetValue(i);
            return embedding;
        }
        finally
        {
            _sessionLock.ExitReadLock();
        }
    }
}
