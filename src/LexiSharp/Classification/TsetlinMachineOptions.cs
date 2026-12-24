namespace LexiSharp.Classification;

/// <summary>Tunable knobs for <see cref="TsetlinMachineClassifier"/>.</summary>
public sealed record TsetlinMachineOptions
{
    /// <summary>
    /// Defaults measured on the 20 Newsgroups validation holdout: 256 clauses per class, 20
    /// epochs, vote margin 50, specificity 32, at most 8 literals per clause and 512 chi-square
    /// features.
    /// </summary>
    public static readonly TsetlinMachineOptions Default = new();

    /// <summary>
    /// Number of clauses per category, split by parity between positive (even indexes) and
    /// negative (odd indexes) clauses. Must be at least 2 and even. Default: <c>256</c>.
    /// </summary>
    public int ClausesPerClass { get; init; } = 256;

    /// <summary>Passes over the training corpus. Must be at least 1. Default: <c>20</c>.</summary>
    public int Epochs { get; init; } = 20;

    /// <summary>Vote margin <c>T</c>; category scores are clamped to [-T, T]. Must be at least 1. Default: <c>50</c>.</summary>
    public int VoteMargin { get; init; } = 50;

    /// <summary>Specificity <c>S</c> used by the random literal-feedback stream. Must be at least 1. Default: <c>32</c>.</summary>
    public int Specificity { get; init; } = 32;

    /// <summary>Upper bound on included literals used by Type Ia feedback. Must be at least 1. Default: <c>8</c>.</summary>
    public int MaxClauseLiterals { get; init; } = 8;

    /// <summary>Maximum vocabulary size retained, chosen by chi-square. Must be at least 1. Default: <c>512</c>.</summary>
    public int MaxFeatures { get; init; } = 512;

    /// <summary>Softmax temperature used to turn clamped votes into probabilities. Default: <c>1</c>.</summary>
    public double Temperature { get; init; } = 1.0;

    /// <summary>Seed for shuffling and stochastic feedback. Default: <c>7</c>.</summary>
    public int Seed { get; init; } = 7;

    /// <summary>Whether to shuffle training examples each epoch. Default: <c>true</c>.</summary>
    public bool Shuffle { get; init; } = true;

    /// <summary>
    /// Whether negated literals (the feature-is-absent literal) may ever enter a clause during
    /// training. Default: <c>true</c>. Setting it to <c>false</c> leaves the negation automata
    /// fixed excluded, so clauses contain only feature-present literals.
    /// </summary>
    public bool AllowNegatedLiterals { get; init; } = true;

    /// <summary>
    /// Maximum number of negated literals a single clause may include during training.
    /// <see cref="int.MaxValue"/> (default) imposes no cap; <c>0</c> excludes negated literals.
    /// Must be non-negative. A negated literal already included counts toward the cap.
    /// </summary>
    public int MaxNegatedLiteralsPerClause { get; init; } = int.MaxValue;

    internal bool IsValid =>
        ClausesPerClass >= 2
        && ClausesPerClass % 2 == 0
        && Epochs >= 1
        && VoteMargin >= 1
        && Specificity >= 1
        && MaxClauseLiterals >= 1
        && MaxFeatures >= 1
        && double.IsFinite(Temperature)
        && Temperature > 0
        && MaxNegatedLiteralsPerClause >= 0
        && Seed >= 0;
}
