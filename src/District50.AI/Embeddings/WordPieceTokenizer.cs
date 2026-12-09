using System.Globalization;
using System.Text;

namespace District50.AI.Embeddings;

public sealed record TokenizedSequence(
    long[] InputIds,
    long[] AttentionMask,
    long[] TokenTypeIds);

/// <summary>
/// Pure C# BERT / Nomic WordPiece tokenizer reading standard HuggingFace vocab.txt (zero external dependencies).
/// Produces [CLS] ... [SEP] token IDs, attention mask, and token type IDs up to maxSequenceLength (512).
/// </summary>
public sealed class WordPieceTokenizer
{
    public const int DefaultMaxSequenceLength = 512;
    private const string ClsToken = "[CLS]";
    private const string SepToken = "[SEP]";
    private const string UnkToken = "[UNK]";
    private const int MaxWordChars = 100;

    private readonly Dictionary<string, long> _vocab;
    private readonly long _clsId;
    private readonly long _sepId;
    private readonly long _unkId;

    public WordPieceTokenizer(IReadOnlyDictionary<string, long> vocab)
    {
        ArgumentNullException.ThrowIfNull(vocab);
        _vocab = new Dictionary<string, long>(vocab, StringComparer.Ordinal);
        _clsId = _vocab.TryGetValue(ClsToken, out var cls) ? cls : 101;
        _sepId = _vocab.TryGetValue(SepToken, out var sep) ? sep : 102;
        _unkId = _vocab.TryGetValue(UnkToken, out var unk) ? unk : 100;
    }

    public int VocabularySize => _vocab.Count;

    public static WordPieceTokenizer FromVocabFile(string vocabFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vocabFilePath);
        if (!File.Exists(vocabFilePath))
        {
            throw new FileNotFoundException($"WordPiece vocab.txt not found at '{vocabFilePath}'.", vocabFilePath);
        }

        var lines = File.ReadAllLines(vocabFilePath, Encoding.UTF8);
        var vocab = new Dictionary<string, long>(lines.Length, StringComparer.Ordinal);
        for (var i = 0; i < lines.Length; i++)
        {
            var token = lines[i].Trim();
            if (!string.IsNullOrEmpty(token))
            {
                vocab.TryAdd(token, i);
            }
        }

        return new WordPieceTokenizer(vocab);
    }

    public TokenizedSequence Encode(string text, int maxSequenceLength = DefaultMaxSequenceLength)
    {
        if (maxSequenceLength < 3)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSequenceLength), maxSequenceLength, "Max sequence length must be at least 3.");
        }

        var ids = new List<long>(Math.Min(64, maxSequenceLength)) { _clsId };
        var maxContentTokens = maxSequenceLength - 2; // reserve [CLS] and [SEP]

        foreach (var word in SplitBasicTokens(text ?? string.Empty))
        {
            if (ids.Count - 1 >= maxContentTokens)
            {
                break;
            }

            foreach (var subTokenId in EncodeWordPiece(word))
            {
                if (ids.Count - 1 >= maxContentTokens)
                {
                    break;
                }

                ids.Add(subTokenId);
            }
        }

        ids.Add(_sepId);

        var count = ids.Count;
        var inputIds = ids.ToArray();
        var attentionMask = new long[count];
        Array.Fill(attentionMask, 1L);
        var tokenTypeIds = new long[count]; // all zeros for single-segment embedding

        return new TokenizedSequence(inputIds, attentionMask, tokenTypeIds);
    }

    private List<long> EncodeWordPiece(string word)
    {
        if (word.Length > MaxWordChars)
        {
            return [_unkId];
        }

        var subTokens = new List<long>(4);
        var start = 0;
        while (start < word.Length)
        {
            var end = word.Length;
            long? matchedId = null;

            while (start < end)
            {
                var substr = start > 0
                    ? "##" + word[start..end]
                    : word[start..end];

                if (_vocab.TryGetValue(substr, out var id))
                {
                    matchedId = id;
                    break;
                }

                end--;
            }

            if (!matchedId.HasValue)
            {
                return [_unkId];
            }

            subTokens.Add(matchedId.Value);
            start = end;
        }

        return subTokens;
    }

    private static IEnumerable<string> SplitBasicTokens(string text)
    {
        var lower = text.ToLowerInvariant();
        var current = new StringBuilder();

        foreach (var ch in lower)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }

                continue;
            }

            if (IsPunctuation(ch))
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }

                yield return ch.ToString();
                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    private static bool IsPunctuation(char ch)
    {
        var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
        return cat is UnicodeCategory.ConnectorPunctuation
            or UnicodeCategory.DashPunctuation
            or UnicodeCategory.OpenPunctuation
            or UnicodeCategory.ClosePunctuation
            or UnicodeCategory.InitialQuotePunctuation
            or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OtherPunctuation
            or UnicodeCategory.MathSymbol
            or UnicodeCategory.CurrencySymbol
            or UnicodeCategory.ModifierSymbol
            or UnicodeCategory.OtherSymbol;
    }
}
