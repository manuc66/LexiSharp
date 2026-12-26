using System.Buffers;
using System.Text;
using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Classification;

/// <summary>
/// <see cref="ITextClassifier"/> decorator that corrects selected unknown terms before
/// classifying, predicting on both the original and the corrected text and keeping the corrected
/// result only when it gains enough confidence.
/// </summary>
/// <remarks>
/// <para>
/// Unknown does not mean misspelled. By default only alphabetic tokens of at least
/// <c>minimumLength</c> characters are candidates, and a token embedded in a path, URL or
/// identifier (adjacent to <c>/ \ ~ . : - _</c>) is left alone. A caller with a domain-specific
/// notion of "correctable" can supply its own predicate.
/// </para>
/// <para>
/// Corrections replace the token at its source span, so punctuation, separators and casing of the
/// rest of the text are preserved. The corrected prediction must beat the original by
/// <c>minimumGain</c> (default 0.05) to be used.
/// </para>
/// </remarks>
public sealed class CorrectingTextClassifier
    : ITextClassifier, IIncrementalTextClassifier, IReinforceableTextClassifier,
      IContextualTextClassifier, ITermWeightedClassifier, IClassifierDecorator
{
    private static readonly SearchValues<char> IdentifierSeparators =
        SearchValues.Create("/\\~.:-_");

    private readonly ITextClassifier _inner;
    private readonly ITermCorrector _corrector;
    private readonly ISpanTokenizer _tokenizer;
    private readonly IReadOnlySet<string> _vocabulary;
    private readonly Func<string, bool>? _correctable;
    private readonly double _minimumGain;
    private readonly int _minimumLength;
    private readonly bool _excludeIdentifiers;

    /// <summary>Wraps <paramref name="inner"/> with correction over <paramref name="vocabulary"/>.</summary>
    public CorrectingTextClassifier(
        ITextClassifier inner,
        ITermCorrector corrector,
        IEnumerable<string> vocabulary,
        ISpanTokenizer? tokenizer = null,
        int minimumLength = 4,
        double minimumGain = 0.05,
        Func<string, bool>? correctable = null,
        bool excludeIdentifiers = true)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(corrector);
        ArgumentNullException.ThrowIfNull(vocabulary);
        if (minimumLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumLength), minimumLength, "Must be positive.");
        }

        if (!double.IsFinite(minimumGain) || minimumGain < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumGain), minimumGain, "Must be non-negative.");
        }

        _inner = inner;
        _corrector = corrector;
        _tokenizer = tokenizer ?? Tokenizer.Default;
        _vocabulary = new HashSet<string>(vocabulary, StringComparer.Ordinal);
        _correctable = correctable;
        _minimumGain = minimumGain;
        _minimumLength = minimumLength;
        _excludeIdentifiers = excludeIdentifiers;
    }

    /// <inheritdoc />
    public void Train(IEnumerable<SearchDocument> documents) => _inner.Train(documents);

    ITextClassifier IClassifierDecorator.InnerClassifier => _inner;

    /// <inheritdoc />
    public void Learn(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        RequireIncremental().Learn(document);
    }

    /// <inheritdoc />
    public void Unlearn(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        RequireIncremental().Unlearn(document);
    }

    /// <inheritdoc />
    public void Reinforce(string text, string category, double weight = 1.0) =>
        RequireReinforceable().Reinforce(text, category, weight);

    /// <inheritdoc />
    public void Unreinforce(string text, string category, double weight = 1.0) =>
        RequireReinforceable().Unreinforce(text, category, weight);

    /// <inheritdoc />
    public void ForgetReinforcement() => RequireReinforceable().ForgetReinforcement();

    /// <inheritdoc />
    public double TermWeight(string category, string term) =>
        RequireTermWeighted().TermWeight(category, term);

    /// <inheritdoc />
    public IReadOnlyList<ClassificationResult> Predict(
        string text,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        return PredictCore(
            text,
            limit,
            excludedCategories,
            candidate => _inner.Predict(candidate, limit, excludedCategories));
    }

    /// <inheritdoc />
    public IReadOnlyList<ClassificationResult> Predict(
        string text,
        BlendContext context,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(context);

        if (!ClassifierCapabilities.IsContextual(_inner)
            || _inner is not IContextualTextClassifier contextual)
        {
            throw new NotSupportedException(
                $"{_inner.GetType().Name} does not implement {nameof(IContextualTextClassifier)}.");
        }

        return PredictCore(
            text,
            limit,
            excludedCategories,
            candidate => contextual.Predict(candidate, context, limit, excludedCategories));
    }

    /// <inheritdoc />
    public string? PredictBest(string text, IReadOnlySet<string>? excludedCategories = null)
    {
        IReadOnlyList<ClassificationResult> results = Predict(text, limit: 1, excludedCategories);
        return results.Count > 0 ? results[0].Category : null;
    }

    private IReadOnlyList<ClassificationResult> PredictCore(
        string text,
        int limit,
        IReadOnlySet<string>? excludedCategories,
        Func<string, IReadOnlyList<ClassificationResult>> predict)
    {
        (string corrected, bool changed) = Correct(text);
        if (!changed)
        {
            return predict(text);
        }

        IReadOnlyList<ClassificationResult> originalResults = predict(text);
        IReadOnlyList<ClassificationResult> correctedResults = predict(corrected);

        if (correctedResults.Count == 0)
        {
            return originalResults;
        }

        if (originalResults.Count == 0)
        {
            return correctedResults;
        }

        return correctedResults[0].Probability >= originalResults[0].Probability + _minimumGain
            ? correctedResults
            : originalResults;
    }

    private IIncrementalTextClassifier RequireIncremental()
    {
        if (ClassifierCapabilities.IsIncremental(_inner)
            && _inner is IIncrementalTextClassifier incremental)
        {
            return incremental;
        }

        throw new NotSupportedException(
            $"{_inner.GetType().Name} does not implement {nameof(IIncrementalTextClassifier)}.");
    }

    private IReinforceableTextClassifier RequireReinforceable()
    {
        if (ClassifierCapabilities.IsReinforceable(_inner)
            && _inner is IReinforceableTextClassifier reinforceable)
        {
            return reinforceable;
        }

        throw new NotSupportedException(
            $"{_inner.GetType().Name} does not implement {nameof(IReinforceableTextClassifier)}.");
    }

    private ITermWeightedClassifier RequireTermWeighted()
    {
        if (ClassifierCapabilities.IsTermWeighted(_inner)
            && _inner is ITermWeightedClassifier weighted)
        {
            return weighted;
        }

        throw new NotSupportedException(
            $"{_inner.GetType().Name} does not implement {nameof(ITermWeightedClassifier)}.");
    }

    private (string Text, bool Changed) Correct(string text)
    {
        IReadOnlyList<TokenSpan> spans = _tokenizer.TokenizeWithSpans(text);
        StringBuilder? builder = null;
        int cursor = 0;

        for (int i = 0; i < spans.Count; i++)
        {
            TokenSpan span = spans[i];

            // N-gram tokenizers emit overlapping spans; only a span that starts at or after the
            // cursor can be replaced without rewriting text an earlier span already covered.
            if (span.Start < cursor)
            {
                continue;
            }

            string? replacement = ResolveReplacement(text, span);

            if (replacement is null)
            {
                // Nothing to rewrite here. Keep the cursor moving so a later span can replace its
                // own slice, but do not materialize a builder for text that is returned unchanged.
                builder?.Append(text, cursor, span.Start - cursor + span.Length);
                cursor = span.Start + span.Length;
                continue;
            }

            builder ??= new StringBuilder(text.Length);
            builder.Append(text, cursor, span.Start - cursor);
            builder.Append(replacement);
            cursor = span.Start + span.Length;
        }

        if (builder is null)
        {
            return (text, false);
        }

        builder.Append(text, cursor, text.Length - cursor);
        return (builder.ToString(), true);
    }

    /// <summary>
    /// Returns the case-preserving replacement for one span, or null when the term is known, not
    /// correctable, embedded in an identifier, or the corrector has nothing different to offer.
    /// </summary>
    private string? ResolveReplacement(string text, TokenSpan span)
    {
        if (_vocabulary.Contains(span.Term) || !IsCorrectable(span.Term))
        {
            return null;
        }

        if (_excludeIdentifiers && IsEmbeddedInIdentifier(text, span))
        {
            return null;
        }

        IReadOnlyList<(string Term, double Weight)> candidates = _corrector.Correct(span.Term);
        if (candidates.Count == 0
            || string.Equals(candidates[0].Term, span.Term, StringComparison.Ordinal))
        {
            return null;
        }

        return ApplyCase(text.AsSpan(span.Start, span.Length), candidates[0].Term);
    }

    private bool IsCorrectable(string term)
    {
        if (_correctable is not null)
        {
            return _correctable(term);
        }

        if (term.Length < _minimumLength)
        {
            return false;
        }

        foreach (char c in term)
        {
            if (!char.IsLetter(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsEmbeddedInIdentifier(string text, TokenSpan span)
    {
        int before = span.Start - 1;
        int after = span.Start + span.Length;

        return (before >= 0 && IdentifierSeparators.Contains(text[before]))
            || (after < text.Length && IdentifierSeparators.Contains(text[after]));
    }

    private static string ApplyCase(ReadOnlySpan<char> original, string replacement)
    {
        if (original.Length == 0 || replacement.Length == 0)
        {
            return replacement;
        }

        bool allUpper = true;
        foreach (char c in original)
        {
            if (char.IsLetter(c) && !char.IsUpper(c))
            {
                allUpper = false;
                break;
            }
        }

        if (allUpper && original.Length > 1)
        {
            return replacement.ToUpperInvariant();
        }

        if (char.IsUpper(original[0]))
        {
            return string.Create(replacement.Length, replacement, static (destination, source) =>
            {
                destination[0] = char.ToUpperInvariant(source[0]);
                source.AsSpan(1).CopyTo(destination[1..]);
            });
        }

        return replacement;
    }
}
