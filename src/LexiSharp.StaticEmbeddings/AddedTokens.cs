namespace LexiSharp.StaticEmbeddings;

/// <summary>An added token from <c>tokenizer.json</c>, with its matching flags.</summary>
internal sealed class AddedToken
{
    public AddedToken(string content, int id, bool singleWord, bool lstrip, bool rstrip, bool normalized, bool special)
    {
        Content = content;
        Id = id;
        SingleWord = singleWord;
        Lstrip = lstrip;
        Rstrip = rstrip;
        Normalized = normalized;
        Special = special;
    }

    public string Content { get; }

    public int Id { get; }

    public bool SingleWord { get; }

    public bool Lstrip { get; }

    public bool Rstrip { get; }

    public bool Normalized { get; }

    public bool Special { get; }
}

/// <summary>A piece of input split around added-token matches.</summary>
internal readonly record struct AddedSegment(int TokenIndex, string Text, bool StartsAtOriginalStart);

/// <summary>
/// A compact trie over UTF-16 strings returning the longest added-token pattern starting at a
/// position, reproducing the leftmost-longest matching of the reference tokenizer.
/// </summary>
internal sealed class AddedTokenMatcher
{
    private readonly int[] _token;
    private readonly int[] _childStart;
    private readonly char[] _childChar;
    private readonly int[] _childNode;

    public AddedTokenMatcher(IReadOnlyList<(string Pattern, int TokenIndex)> patterns)
    {
        var sorted = new List<(string Pattern, int TokenIndex)>(patterns);
        sorted.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Pattern, right.Pattern));

        var firstChild = new List<int> { -1 };
        var lastChild = new List<int> { -1 };
        var nextSibling = new List<int> { -1 };
        var token = new List<int> { -1 };
        var label = new List<char> { '\0' };
        var path = new List<int> { 0 };
        string previous = string.Empty;

        foreach ((string pattern, int tokenIndex) in sorted)
        {
            if (pattern.Length == 0)
                continue;

            int lcp = 0;
            int max = Math.Min(previous.Length, pattern.Length);

            while (lcp < max && previous[lcp] == pattern[lcp])
                lcp++;

            int keep = lcp + 1;

            if (path.Count > keep)
                path.RemoveRange(keep, path.Count - keep);

            for (int depth = lcp; depth < pattern.Length; depth++)
            {
                int parent = path[depth];
                int child = label.Count;
                label.Add(pattern[depth]);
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

            token[path[pattern.Length]] = tokenIndex;
            previous = pattern;
        }

        int nodeCount = label.Count;
        _token = token.ToArray();
        _childStart = new int[nodeCount + 1];

        for (int node = 0; node < nodeCount; node++)
        {
            int count = 0;

            for (int child = firstChild[node]; child >= 0; child = nextSibling[child])
                count++;

            _childStart[node + 1] = _childStart[node] + count;
        }

        int edgeCount = _childStart[nodeCount];
        _childChar = new char[edgeCount];
        _childNode = new int[edgeCount];

        for (int node = 0; node < nodeCount; node++)
        {
            int edge = _childStart[node];

            for (int child = firstChild[node]; child >= 0; child = nextSibling[child])
            {
                _childChar[edge] = label[child];
                _childNode[edge] = child;
                edge++;
            }
        }
    }

    public bool FindLongest(string text, int start, out int tokenIndex, out int end)
    {
        int node = 0;
        int bestToken = -1;
        int bestEnd = start;
        int index = start;

        while (index < text.Length)
        {
            int child = FindChild(node, text[index]);

            if (child < 0)
                break;

            node = child;
            index++;

            if (_token[node] >= 0)
            {
                bestToken = _token[node];
                bestEnd = index;
            }
        }

        tokenIndex = bestToken;
        end = bestEnd;
        return bestToken >= 0;
    }

    private int FindChild(int node, char value)
    {
        int low = _childStart[node];
        int high = _childStart[node + 1] - 1;

        while (low <= high)
        {
            int mid = low + ((high - low) >> 1);
            char candidate = _childChar[mid];

            if (candidate == value)
                return _childNode[mid];

            if (candidate < value)
                low = mid + 1;
            else
                high = mid - 1;
        }

        return -1;
    }
}

/// <summary>The added tokens participating in one matching pass (normalized or not).</summary>
internal sealed class AddedTokenSet
{
    private readonly AddedTokenMatcher? _matcher;

    public AddedTokenSet(List<AddedToken> tokens, Func<AddedToken, string> patternSelector)
    {
        Tokens = tokens.ToArray();

        if (Tokens.Length > 0)
        {
            var patterns = new List<(string Pattern, int TokenIndex)>(Tokens.Length);

            for (int i = 0; i < Tokens.Length; i++)
                patterns.Add((patternSelector(Tokens[i]), i));

            _matcher = new AddedTokenMatcher(patterns);
        }
    }

    public AddedToken[] Tokens { get; }

    public List<AddedSegment> Split(string text)
    {
        var segments = new List<AddedSegment>();

        if (text.Length == 0)
            return segments;

        if (_matcher is null)
        {
            segments.Add(new AddedSegment(-1, text, StartsAtOriginalStart: true));
            return segments;
        }

        int startOffset = 0;
        int position = 0;

        while (position < text.Length)
        {
            if (!_matcher.FindLongest(text, position, out int tokenIndex, out int matchEnd))
            {
                position += TokenizerText.TryReadRune(text, position, out _, out int consumed) ? consumed : 1;
                continue;
            }

            AddedToken matched = Tokens[tokenIndex];
            int start = position;
            int stop = matchEnd;

            if (matched.SingleWord)
            {
                bool startSpace = start == 0 || !TokenizerText.EndsWithWord(text, start);
                bool stopSpace = stop == text.Length || !TokenizerText.StartsWithWord(text, stop);

                if (!startSpace || !stopSpace)
                {
                    position = matchEnd;
                    continue;
                }
            }

            if (matched.Lstrip)
            {
                int newStart = TokenizerText.WalkBackWhitespace(text, start);
                start = Math.Max(newStart, startOffset);
            }

            if (matched.Rstrip)
                stop = TokenizerText.WalkForwardWhitespace(text, stop);

            if (startOffset < start)
                segments.Add(new AddedSegment(-1, text[startOffset..start], startOffset == 0));

            segments.Add(new AddedSegment(tokenIndex, string.Empty, StartsAtOriginalStart: false));
            startOffset = stop;
            position = matchEnd;
        }

        if (startOffset < text.Length)
            segments.Add(new AddedSegment(-1, text[startOffset..], startOffset == 0));

        return segments;
    }
}
