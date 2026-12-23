namespace LexiSharp.Classification;

/// <summary>
/// Tunable knobs for <see cref="FuzzyPatternTsetlinClassifier"/>.
/// </summary>
/// <remarks>
/// The defaults were selected on a validation holdout of 20 Newsgroups. <see cref="MaxFuzzyFailures"/>
/// of 1 makes a clause strict (all-or-nothing): it votes only when every included literal matches.
/// Values above 1 restore the fuzzy failure tolerance of the Fuzzy-Pattern Tsetlin Machine, and
/// need their own tuning. Tune the options on the caller's corpus.
/// </remarks>
public sealed record FuzzyPatternTsetlinOptions
{
    /// <summary>Default options: 128 clauses per class (64 positive, 64 negative), 20 epochs, margin 14, specificity 32, 8 literals, strict clauses (1 fuzzy failure), 512 features.</summary>
    public static readonly FuzzyPatternTsetlinOptions Default = new();

    /// <summary>
    /// Total number of clauses learned for each category, split evenly between positive clauses
    /// (which add to the category's vote) and negative clauses (which subtract from it). Must be
    /// an even number of at least 2. Default: <c>128</c>.
    /// </summary>
    public int ClausesPerClass { get; init; } = 128;

    /// <summary>Passes over the training corpus. Must be at least 1. Default: <c>20</c>.</summary>
    public int Epochs { get; init; } = 20;

    /// <summary>
    /// Vote margin <c>T</c> controlling how closely a class already has to match before its clauses
    /// stop being reinforced. Must be at least 1. Default: <c>14</c>.
    /// </summary>
    public int VoteMargin { get; init; } = 14;

    /// <summary>
    /// Specificity <c>S</c>: the inverse probability of decrementing a literal state when a clause
    /// fails. Larger values move automata less often. Must be at least 1. Default: <c>32</c>.
    /// </summary>
    public int Specificity { get; init; } = 32;

    /// <summary>
    /// Maximum number of included literals in a clause, <c>L</c>. Must be at least 1. Default: <c>8</c>.
    /// </summary>
    public int MaxClauseLiterals { get; init; } = 8;

    /// <summary>
    /// Fuzzy failure tolerance <c>LF</c>: a clause still votes while at most this many of its
    /// included literals fail, and its vote is capped at the minimum of its literal count and this
    /// value. <c>1</c> is a strict all-or-nothing clause. Must be at least 1. Default: <c>1</c>.
    /// </summary>
    public int MaxFuzzyFailures { get; init; } = 1;

    /// <summary>
    /// Maximum vocabulary size retained, chosen by decreasing chi-square association with the
    /// training categories (ties by document frequency, then ordinal name). Must be at least 1.
    /// Default: <c>512</c>.
    /// </summary>
    public int MaxFeatures { get; init; } = 512;

    /// <summary>Softmax temperature used to turn clause votes into probabilities. Must be finite and positive. Default: <c>1</c>.</summary>
    public double Temperature { get; init; } = 1.0;

    /// <summary>
    /// Candidate pool for sparse feedback: 0 (default) scans every feature in the clause state
    /// arrays; a positive value updates only present features, included literals and the top
    /// <c>FeedbackCandidateLimit</c> features by document frequency. Covers all features when the
    /// limit is at least <see cref="MaxFeatures"/>. Must be non-negative.
    /// </summary>
    public int FeedbackCandidateLimit { get; init; }

    /// <summary>Seed for the epoch shuffle and clause feedback. Default: <c>7</c>.</summary>
    public int Seed { get; init; } = 7;

    /// <summary>Whether to shuffle training examples each epoch. Default: <c>true</c>.</summary>
    public bool Shuffle { get; init; } = true;

    internal bool IsValid =>
        ClausesPerClass >= 2
        && ClausesPerClass % 2 == 0
        && Epochs >= 1
        && VoteMargin >= 1
        && Specificity >= 1
        && MaxClauseLiterals >= 1
        && MaxFuzzyFailures >= 1
        && MaxFeatures >= 1
        && double.IsFinite(Temperature)
        && Temperature > 0
        && FeedbackCandidateLimit >= 0
        && Seed >= 0;
}
