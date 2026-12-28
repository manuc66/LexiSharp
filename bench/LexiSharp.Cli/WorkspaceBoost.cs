using LexiSharp.Core;

namespace LexiSharp.Cli;

/// <summary>
/// Workspace ranking adjustment: damps test files by the configured factor while leaving source
/// and documentation candidates untouched. Opt-in (factor 1.0 means no change).
/// </summary>
internal static class WorkspaceBoost
{
    public static ScoreBoost Apply(SearchResult result, double testBoost)
    {
        if (testBoost == 1.0)
            return ScoreBoost.None();

        if (result.Document.Fields is { } fields
            && fields.TryGetValue("is_test", out string? isTest)
            && string.Equals(isTest, "true", StringComparison.OrdinalIgnoreCase))
            return ScoreBoost.Factor(testBoost);

        return ScoreBoost.None();
    }
}
