using System.Globalization;
using System.Text;

namespace LexiSharp.Benchmarking;

/// <summary>
/// One line of a TREC run file: a query, a document, the rank and score the producing system
/// wrote down, and the system's tag.
/// </summary>
/// <param name="QueryId">The query identifier, the join key with the qrels.</param>
/// <param name="DocumentId">The document identifier.</param>
/// <param name="Rank">The rank column as written. <see cref="TrecRun.RankingFor"/> does not trust it.</param>
/// <param name="Score">The relevance score; higher is better.</param>
/// <param name="Tag">The producing system's tag, or empty when the line omitted it.</param>
public sealed record TrecRunEntry(
    string QueryId,
    string DocumentId,
    int Rank,
    double Score,
    string Tag = "");

/// <summary>
/// A run in TREC format — the interchange format <c>trec_eval</c>, PyTerrier, Anserini and every
/// published IR harness speak — read, written, and turned into rankings the same way a TREC
/// reader turns them into one.
/// </summary>
/// <remarks>
/// <para>
/// The file is the shared currency between this library and the Python/Java IR ecosystem: a run
/// produced elsewhere can be scored by <see cref="TrecRunEvaluator"/> with this library's metrics,
/// tie-aware intervals and bootstrap, and a run produced here can be handed to any tool that
/// reads TREC format. Nothing in this type depends on Python.
/// </para>
/// <para>
/// <b>The rank column is not the ranking.</b> <c>trec_eval</c> ignores it, sorts by score
/// descending and breaks an exact score tie by document id descending
/// (<c>comp_sim_docno</c> in <c>form_res_rels.c</c>). <see cref="RankingFor"/> applies that same
/// reader rule, because a metric computed in any other order would not be the number the
/// published tool computes from the same file — the convention that turned an ArguAna run into
/// 0.3970 instead of 0.4005.
/// </para>
/// </remarks>
public sealed class TrecRun
{
    /// <summary>Creates a run over <paramref name="entries"/>.</summary>
    /// <param name="entries">The run's lines, in file order.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> is null.</exception>
    public TrecRun(IEnumerable<TrecRunEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        Entries = entries.ToArray();
    }

    /// <summary>The run's entries, in the order they were given or read.</summary>
    public IReadOnlyList<TrecRunEntry> Entries { get; }

    /// <summary>The distinct query ids present in the run, in first-seen order.</summary>
    public IReadOnlyCollection<string> QueryIds
    {
        get
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var ids = new List<string>();

            foreach (TrecRunEntry entry in Entries)
            {
                if (seen.Add(entry.QueryId))
                    ids.Add(entry.QueryId);
            }

            return ids;
        }
    }

    /// <summary>
    /// Parses TREC run format from <paramref name="text"/>.
    /// </summary>
    /// <remarks>
    /// Blank lines and lines starting with <c>#</c> are ignored. Each remaining line carries five
    /// columns (<c>qid Q0 docid rank score</c>) or six when the trailing tag is present; columns
    /// may be separated by spaces or tabs. The score is read with the invariant culture, as the
    /// format specifies. Non-finite scores are refused because no ordering is defined for them.
    /// </remarks>
    /// <exception cref="FormatException">A line is malformed.</exception>
    public static TrecRun Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var entries = new List<TrecRunEntry>();

        using var reader = new StringReader(text);
        int lineNumber = 0;
        string? line;

        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;

            if (string.IsNullOrWhiteSpace(line) || line.AsSpan().TrimStart().StartsWith('#'))
                continue;

            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length is < 5 or > 6)
            {
                throw new FormatException(
                    $"Line {lineNumber}: expected 'qid Q0 docid rank score [tag]', got {parts.Length} columns.");
            }

            if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rank))
                throw new FormatException($"Line {lineNumber}: rank '{parts[3]}' is not an integer.");

            if (!double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double score))
                throw new FormatException($"Line {lineNumber}: score '{parts[4]}' is not a number.");

            if (!double.IsFinite(score))
                throw new FormatException($"Line {lineNumber}: score '{parts[4]}' must be finite.");

            entries.Add(new TrecRunEntry(
                parts[0],
                parts[2],
                rank,
                score,
                parts.Length == 6 ? parts[5] : string.Empty));
        }

        return new TrecRun(entries);
    }

    /// <summary>Reads a TREC run file from <paramref name="path"/>.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="FormatException">A line is malformed.</exception>
    public static TrecRun Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Parse(File.ReadAllText(path));
    }

    /// <summary>Formats the run as TREC run format.</summary>
    public string Format()
    {
        var builder = new StringBuilder();

        foreach (TrecRunEntry entry in Entries)
        {
            builder.Append(entry.QueryId).Append(" Q0 ")
                .Append(entry.DocumentId).Append(' ')
                .Append(entry.Rank.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(entry.Score.ToString("R", CultureInfo.InvariantCulture));

            if (!string.IsNullOrEmpty(entry.Tag))
                builder.Append(' ').Append(entry.Tag);

            builder.Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>Writes the run to <paramref name="writer"/> in TREC run format.</summary>
    public void Write(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Write(Format());
    }

    /// <summary>Writes the run to a file at <paramref name="path"/>.</summary>
    public void Write(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        File.WriteAllText(path, Format());
    }

    /// <summary>
    /// Returns one query's documents in the order a TREC run reader reconstructs it: score
    /// descending, an exact score tie broken by document id descending (ordinal), and the rank
    /// column ignored.
    /// </summary>
    /// <remarks>
    /// This is <c>trec_eval</c>'s <c>comp_sim_docno</c>, the rule that makes this library and the
    /// published tool read the same run file the same way. A repeated <c>(query, document)</c>
    /// line keeps its highest score — the first after the sort.
    /// </remarks>
    /// <param name="queryId">The query to rank.</param>
    public IReadOnlyList<TrecRunEntry> RankingFor(string queryId)
    {
        ArgumentNullException.ThrowIfNull(queryId);

        var ranked = Entries
            .Where(entry => string.Equals(entry.QueryId, queryId, StringComparison.Ordinal))
            .OrderByDescending(entry => entry.Score)
            .ThenByDescending(entry => entry.DocumentId, StringComparer.Ordinal);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<TrecRunEntry>();

        foreach (TrecRunEntry entry in ranked)
        {
            if (seen.Add(entry.DocumentId))
                result.Add(entry);
        }

        return result;
    }
}
