using System.Text;

namespace LexiSharp.StaticEmbeddings;

/// <summary>The tokenization model applied to each pre-tokenized piece.</summary>
internal abstract class StaticTokenizerModel
{
    public abstract int UnknownId { get; }

    public abstract int MaxVocabularyId { get; }

    public abstract bool ContainsToken(string token);

    public abstract int[] VocabularyTokenLengths();

    public abstract void Tokenize(string piece, List<int> ids);
}

internal sealed class WordPieceTokenizerModel : StaticTokenizerModel
{
    private readonly Dictionary<string, int> _vocabulary;
    private readonly int _unknownId;
    private readonly string _continuingPrefix;
    private readonly int _maxInputCharsPerWord;
    private readonly int _maxVocabularyId;

    public WordPieceTokenizerModel(
        Dictionary<string, int> vocabulary,
        int unknownId,
        string continuingPrefix,
        int maxInputCharsPerWord,
        int maxVocabularyId)
    {
        _vocabulary = vocabulary;
        _unknownId = unknownId;
        _continuingPrefix = continuingPrefix;
        _maxInputCharsPerWord = maxInputCharsPerWord;
        _maxVocabularyId = maxVocabularyId;
    }

    public Dictionary<string, int> Vocabulary => _vocabulary;

    public string ContinuingPrefix => _continuingPrefix;

    public int MaxInputCharsPerWord => _maxInputCharsPerWord;

    public override int UnknownId => _unknownId;

    public override int MaxVocabularyId => _maxVocabularyId;

    public override bool ContainsToken(string token) => _vocabulary.ContainsKey(token);

    public override int[] VocabularyTokenLengths()
    {
        var lengths = new int[_vocabulary.Count];
        int index = 0;

        foreach (string token in _vocabulary.Keys)
            lengths[index++] = TokenizerText.CountRunes(token);

        return lengths;
    }

    public override void Tokenize(string piece, List<int> ids)
    {
        if (piece.Length == 0)
            return;

        var boundaries = new List<int> { 0 };
        int position = 0;

        while (position < piece.Length)
        {
            if (Rune.DecodeFromUtf16(piece.AsSpan(position), out _, out int consumed) != System.Buffers.OperationStatus.Done)
                consumed = 1;

            position += consumed;
            boundaries.Add(position);
        }

        int runeCount = boundaries.Count - 1;

        if (runeCount > _maxInputCharsPerWord)
        {
            ids.Add(_unknownId);
            return;
        }

        var pieces = new List<int>();
        int start = 0;

        while (start < runeCount)
        {
            int end = runeCount;
            int found = -1;

            while (start < end)
            {
                int startChar = boundaries[start];
                int endChar = boundaries[end];
                string slice = piece.Substring(startChar, endChar - startChar);
                string candidate = start == 0 ? slice : _continuingPrefix + slice;

                if (_vocabulary.TryGetValue(candidate, out int id))
                {
                    found = id;
                    break;
                }

                end--;
            }

            if (found < 0)
            {
                // The reference WordPiece emits a single unknown token for the whole word, so
                // pieces matched before the failure are discarded.
                ids.Add(_unknownId);
                return;
            }

            pieces.Add(found);
            start = end;
        }

        ids.AddRange(pieces);
    }
}

internal sealed class WordLevelTokenizerModel : StaticTokenizerModel
{
    private readonly Dictionary<string, int> _vocabulary;
    private readonly int _unknownId;
    private readonly int _maxVocabularyId;

    public WordLevelTokenizerModel(Dictionary<string, int> vocabulary, int unknownId, int maxVocabularyId)
    {
        _vocabulary = vocabulary;
        _unknownId = unknownId;
        _maxVocabularyId = maxVocabularyId;
    }

    public override int UnknownId => _unknownId;

    public override int MaxVocabularyId => _maxVocabularyId;

    public override bool ContainsToken(string token) => _vocabulary.ContainsKey(token);

    public override int[] VocabularyTokenLengths()
    {
        var lengths = new int[_vocabulary.Count];
        int index = 0;

        foreach (string token in _vocabulary.Keys)
            lengths[index++] = TokenizerText.CountRunes(token);

        return lengths;
    }

    public override void Tokenize(string piece, List<int> ids)
    {
        if (piece.Length == 0)
            return;

        ids.Add(_vocabulary.TryGetValue(piece, out int id) ? id : _unknownId);
    }
}

internal sealed class UnigramTokenizerModel : StaticTokenizerModel
{
    private const double UnknownPenalty = 10.0;

    private readonly ByteTrie _trie;
    private readonly double[] _scores;
    private readonly int _unknownId;
    private readonly double _unknownScore;
    private readonly bool _byteFallback;
    private readonly int[] _byteIds;
    private readonly int _maxVocabularyId;
    private readonly int[] _tokenLengths;

    private struct BestPath
    {
        public double Score;
        public int StartsAt;
        public int TokenId;
    }

    public UnigramTokenizerModel(
        Dictionary<string, int> tokenIds,
        double[] scores,
        int unknownId,
        bool byteFallback)
    {
        _scores = scores;
        _unknownId = unknownId;
        _byteFallback = byteFallback;
        _maxVocabularyId = scores.Length - 1;

        double minScore = double.PositiveInfinity;

        foreach (double score in scores)
        {
            if (score < minScore)
                minScore = score;
        }

        _unknownScore = minScore - UnknownPenalty;

        _byteIds = new int[256];
        Array.Fill(_byteIds, -1);

        for (int value = 0; value < 256; value++)
        {
            if (tokenIds.TryGetValue($"<0x{value:X2}>", out int id))
                _byteIds[value] = id;
        }

        _tokenLengths = new int[tokenIds.Count];
        var keys = new string[tokenIds.Count];
        var ids = new int[tokenIds.Count];
        int index = 0;

        foreach (KeyValuePair<string, int> entry in tokenIds)
        {
            keys[index] = entry.Key;
            ids[index] = entry.Value;
            _tokenLengths[index] = TokenizerText.CountRunes(entry.Key);
            index++;
        }

        _trie = new ByteTrie(keys, ids);
    }

    public override int UnknownId => _unknownId;

    public override int MaxVocabularyId => _maxVocabularyId;

    public override bool ContainsToken(string token)
    {
        Span<byte> stack = stackalloc byte[64];
        int byteCount = Encoding.UTF8.GetByteCount(token);

        if (byteCount <= stack.Length)
        {
            Encoding.UTF8.GetBytes(token, stack);
            return _trie.TryGetToken(stack[..byteCount], out _);
        }

        return _trie.TryGetToken(Encoding.UTF8.GetBytes(token), out _);
    }

    public override int[] VocabularyTokenLengths() => (int[])_tokenLengths.Clone();

    public override void Tokenize(string piece, List<int> ids)
    {
        if (piece.Length == 0)
            return;

        byte[] bytes = Encoding.UTF8.GetBytes(piece);
        int size = bytes.Length;

        if (size == 0)
            return;

        var best = new BestPath[size + 1];

        for (int i = 0; i <= size; i++)
            best[i].TokenId = -1;

        best[0].StartsAt = 0;

        int startsAt = 0;

        while (startsAt < size)
        {
            double scoreTillHere = best[startsAt].Score;
            int charLength = Utf8Length(bytes[startsAt]);
            bool hasSingleNode = false;
            int node = 0;
            int end = startsAt;

            while (end < size)
            {
                int child = _trie.Child(node, bytes[end]);

                if (child < 0)
                    break;

                node = child;
                end++;
                int token = _trie.Token[node];

                if (token >= 0)
                {
                    double candidate = scoreTillHere + _scores[token];
                    ref BestPath target = ref best[end];

                    if (target.TokenId < 0 || candidate > target.Score)
                    {
                        target.Score = candidate;
                        target.StartsAt = startsAt;
                        target.TokenId = token;
                    }

                    if (end - startsAt == charLength)
                        hasSingleNode = true;
                }
            }

            if (!hasSingleNode)
            {
                int targetIndex = startsAt + charLength;
                double candidate = scoreTillHere + _unknownScore;
                ref BestPath target = ref best[targetIndex];

                if (target.TokenId < 0 || candidate > target.Score)
                {
                    target.Score = candidate;
                    target.StartsAt = startsAt;
                    target.TokenId = _unknownId;
                }
            }

            startsAt += charLength;
        }

        var reversed = new List<(int Start, int End, int TokenId)>();

        int endsAt = size;

        while (endsAt > 0)
        {
            BestPath path = best[endsAt];

            if (path.TokenId < 0)
                throw new InvalidOperationException("Unigram Viterbi path is incomplete.");

            reversed.Add((path.StartsAt, endsAt, path.TokenId));
            endsAt = path.StartsAt;
        }

        reversed.Reverse();

        int cursor = 0;

        while (cursor < reversed.Count)
        {
            (int start, int end, int tokenId) = reversed[cursor];

            if (tokenId != _unknownId)
            {
                ids.Add(tokenId);
                cursor++;
                continue;
            }

            int runEnd = end;
            int next = cursor + 1;

            while (next < reversed.Count && reversed[next].TokenId == _unknownId)
            {
                runEnd = reversed[next].End;
                next++;
            }

            ResolveUnknownRun(bytes.AsSpan(start, runEnd - start), ids);
            cursor = next;
        }
    }

    private void ResolveUnknownRun(ReadOnlySpan<byte> run, List<int> ids)
    {
        if (_trie.TryGetToken(run, out int id))
        {
            ids.Add(id);
            return;
        }

        if (_byteFallback)
        {
            bool allAvailable = true;

            foreach (byte value in run)
            {
                if (_byteIds[value] < 0)
                {
                    allAvailable = false;
                    break;
                }
            }

            if (allAvailable)
            {
                foreach (byte value in run)
                    ids.Add(_byteIds[value]);

                return;
            }
        }

        ids.Add(_unknownId);
    }

    private static int Utf8Length(byte lead) => lead switch
    {
        <= 0x7F => 1,
        <= 0xDF => 2,
        <= 0xEF => 3,
        _ => 4,
    };

    /// <summary>A byte-labelled trie with sorted children, storing one token id per terminal node.</summary>
    private sealed class ByteTrie
    {
        private readonly int[] _token;
        private readonly int[] _childStart;
        private readonly byte[] _edgeByte;
        private readonly int[] _childNode;

        public ByteTrie(string[] keys, int[] tokenIds)
        {
            int count = keys.Length;
            var encoded = new (byte[] Key, int TokenId)[count];

            for (int i = 0; i < count; i++)
                encoded[i] = (Encoding.UTF8.GetBytes(keys[i]), tokenIds[i]);

            Array.Sort(encoded, static (left, right) => CompareBytes(left.Key, right.Key));

            var firstChild = new List<int> { -1 };
            var lastChild = new List<int> { -1 };
            var nextSibling = new List<int> { -1 };
            var token = new List<int> { -1 };
            var label = new List<byte> { 0 };
            var path = new List<int> { 0 };
            byte[] previous = Array.Empty<byte>();

            foreach ((byte[] key, int tokenId) in encoded)
            {
                if (key.Length == 0)
                    continue;

                int lcp = 0;
                int max = Math.Min(previous.Length, key.Length);

                while (lcp < max && previous[lcp] == key[lcp])
                    lcp++;

                int keep = lcp + 1;

                if (path.Count > keep)
                    path.RemoveRange(keep, path.Count - keep);

                for (int depth = lcp; depth < key.Length; depth++)
                {
                    int parent = path[depth];
                    int child = label.Count;
                    label.Add(key[depth]);
                    token.Add(-1);
                    firstChild.Add(-1);
                    lastChild.Add(-1);
                    nextSibling.Add(-1);

                    if (firstChild[parent] < 0)
                        firstChild[parent] = child;
                    else
                        nextSibling[lastChild[parent]] = child;

                    lastChild[parent] = child;
                    path.Add(child);
                }

                token[path[key.Length]] = tokenId;
                previous = key;
            }

            int nodeCount = label.Count;
            _token = token.ToArray();
            _childStart = new int[nodeCount + 1];

            for (int node = 0; node < nodeCount; node++)
            {
                int children = 0;

                for (int child = firstChild[node]; child >= 0; child = nextSibling[child])
                    children++;

                _childStart[node + 1] = _childStart[node] + children;
            }

            int edgeCount = _childStart[nodeCount];
            _edgeByte = new byte[edgeCount];
            _childNode = new int[edgeCount];

            for (int node = 0; node < nodeCount; node++)
            {
                int edge = _childStart[node];

                for (int child = firstChild[node]; child >= 0; child = nextSibling[child])
                {
                    _edgeByte[edge] = label[child];
                    _childNode[edge] = child;
                    edge++;
                }
            }
        }

        public int[] Token => _token;

        public int Child(int node, byte value)
        {
            int low = _childStart[node];
            int high = _childStart[node + 1] - 1;

            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                byte candidate = _edgeByte[mid];

                if (candidate == value)
                    return _childNode[mid];

                if (candidate < value)
                    low = mid + 1;
                else
                    high = mid - 1;
            }

            return -1;
        }

        public bool TryGetToken(ReadOnlySpan<byte> key, out int tokenId)
        {
            int node = 0;

            foreach (byte value in key)
            {
                node = Child(node, value);

                if (node < 0)
                {
                    tokenId = -1;
                    return false;
                }
            }

            tokenId = _token[node];

            if (tokenId < 0)
                return false;

            return true;
        }

        private static int CompareBytes(byte[] left, byte[] right)
        {
            int length = Math.Min(left.Length, right.Length);

            for (int i = 0; i < length; i++)
            {
                int comparison = left[i].CompareTo(right[i]);

                if (comparison != 0)
                    return comparison;
            }

            return left.Length.CompareTo(right.Length);
        }
    }
}
