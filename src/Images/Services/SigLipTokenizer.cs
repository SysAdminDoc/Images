using System.Globalization;
using System.IO;
using Microsoft.ML.Tokenizers;

namespace Images.Services;

/// <summary>
/// SigLIP 2's Gemma SentencePiece tokenizer: lowercased text, no start token, one end token,
/// padded with zeros to the 64 positions the text model was trained on.
/// </summary>
public sealed class SigLipTokenizer
{
    public const int ContextLength = 64;
    public const int PadId = 0;
    public const int EndOfTextId = 1;

    private readonly SentencePieceTokenizer _tokenizer;

    private SigLipTokenizer(SentencePieceTokenizer tokenizer) => _tokenizer = tokenizer;

    public static SigLipTokenizer Load(string modelPath)
    {
        using var stream = File.OpenRead(modelPath);
        return new SigLipTokenizer(SentencePieceTokenizer.Create(stream, addBeginningOfSentence: false, addEndOfSentence: false));
    }

    public long[] Encode(string text)
    {
        // The model was trained on lowercased captions.
        var ids = _tokenizer.EncodeToIds(
            (text ?? string.Empty).ToLower(CultureInfo.InvariantCulture),
            addBeginningOfSentence: false,
            addEndOfSentence: false);

        var tokens = new long[ContextLength];
        var count = Math.Min(ids.Count, ContextLength - 1);
        for (var i = 0; i < count; i++)
            tokens[i] = ids[i];
        tokens[count] = EndOfTextId;
        return tokens;
    }
}
