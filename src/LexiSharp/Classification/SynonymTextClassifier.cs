using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Classification;

/// <summary>
/// <see cref="ITextClassifier"/> decorator that canonicalizes terms in both training and query
/// text using a <see cref="SynonymTokenizer"/>, so a wrapped classifier sees one form per
/// synonym group without being retrained for each alias.
/// </summary>
public sealed class SynonymTextClassifier
    : ITextClassifier, IIncrementalTextClassifier, IReinforceableTextClassifier,
      IContextualTextClassifier, ITermWeightedClassifier, IClassifierDecorator
{
    private readonly ITextClassifier _inner;
    private readonly SynonymTokenizer _tokenizer;

    /// <summary>Wraps <paramref name="inner"/> and canonicalizes text with <paramref name="tokenizer"/>.</summary>
    /// <param name="inner">The classifier to delegate to.</param>
    /// <param name="tokenizer">The synonym-aware tokenizer used to rewrite text.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public SynonymTextClassifier(ITextClassifier inner, SynonymTokenizer tokenizer)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(tokenizer);

        _inner = inner;
        _tokenizer = tokenizer;
    }

    /// <summary>Wraps <paramref name="inner"/> and canonicalizes text with a synonym tokenizer built from <paramref name="synonyms"/> and <paramref name="tokenizer"/>.</summary>
    public SynonymTextClassifier(ITextClassifier inner, ITokenizer tokenizer, SynonymMap? synonyms)
        : this(inner, new SynonymTokenizer(tokenizer, synonyms))
    {
    }

    /// <summary>Wraps <paramref name="inner"/> and canonicalizes text with a synonym tokenizer built from <paramref name="synonyms"/> using <paramref name="tokenizer"/>.</summary>
    public SynonymTextClassifier(ITextClassifier inner, SynonymMap? synonyms, ITokenizer tokenizer)
        : this(inner, new SynonymTokenizer(tokenizer, synonyms))
    {
    }

    /// <inheritdoc />
    public void Train(IEnumerable<SearchDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);

        var rewritten = new List<SearchDocument>();

        foreach (SearchDocument document in documents)
        {
            ArgumentNullException.ThrowIfNull(document);
            rewritten.Add(CanonicalizeDocument(document));
        }

        _inner.Train(rewritten);
    }

    ITextClassifier IClassifierDecorator.InnerClassifier => _inner;

    /// <inheritdoc />
    public void Learn(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        RequireIncremental().Learn(CanonicalizeDocument(document));
    }

    /// <inheritdoc />
    public void Unlearn(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        RequireIncremental().Unlearn(CanonicalizeDocument(document));
    }

    /// <inheritdoc />
    public void Reinforce(string text, string category, double weight = 1.0)
    {
        ArgumentNullException.ThrowIfNull(text);
        RequireReinforceable().Reinforce(Canonicalize(text), category, weight);
    }

    /// <inheritdoc />
    public void Unreinforce(string text, string category, double weight = 1.0)
    {
        ArgumentNullException.ThrowIfNull(text);
        RequireReinforceable().Unreinforce(Canonicalize(text), category, weight);
    }

    /// <inheritdoc />
    public void ForgetReinforcement() => RequireReinforceable().ForgetReinforcement();

    /// <inheritdoc />
    public double TermWeight(string category, string term) =>
        RequireTermWeighted().TermWeight(category, term);

    /// <inheritdoc />
    public IReadOnlyList<ClassificationResult> Predict(
        string text,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null) =>
        _inner.Predict(Canonicalize(text), limit, excludedCategories);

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

        return contextual.Predict(Canonicalize(text), context, limit, excludedCategories);
    }

    /// <inheritdoc />
    public string? PredictBest(string text, IReadOnlySet<string>? excludedCategories = null) =>
        _inner.PredictBest(Canonicalize(text), excludedCategories);

    private SearchDocument CanonicalizeDocument(SearchDocument document) =>
        new(
            document.Id,
            Canonicalize(document.Text),
            document.Fields,
            document.Category,
            document.TextFields);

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

    private string Canonicalize(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        IReadOnlyList<string> tokens = _tokenizer.Tokenize(text);
        return string.Join(' ', tokens);
    }
}
