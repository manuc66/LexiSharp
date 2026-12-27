using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;

namespace LexiSharp.Core;

/// <summary>
/// A boolean filter over <see cref="SearchDocument.Fields"/>: comparisons, field ranges, and
/// <c>AND</c> / <c>OR</c> / <c>NOT</c> combinations. Assign it to <see cref="SearchOptions.Filter"/>
/// to gate documents before scoring.
/// </summary>
/// <remarks>
/// <para>
/// Leaves are <see cref="MetadataFilter"/> comparisons and <see cref="FieldRange"/> bounds; the
/// tree evaluates with C# short-circuit boolean semantics, including <see cref="Not"/> over a
/// document that lacks the field (the leaf is false, so its negation is true). An empty
/// <see cref="And"/> is true and an empty <see cref="Or"/> is false.
/// </para>
/// <para>
/// <see cref="For{T}"/> translates
/// a deliberately small expression subset: <c>&amp;&amp;</c>, <c>||</c>, <c>!</c>, comparisons
/// (<c>==</c>, <c>!=</c>, <c>&gt;</c>, <c>&gt;=</c>, <c>&lt;</c>, <c>&lt;=</c>), and string
/// <c>Contains</c>. One side of a comparison must be a property path on the lambda parameter; the
/// other must be a constant or a captured value. Property names become field names by default; pass
/// the <c>fieldNames</c> argument to <see cref="For{T}"/> to map a property path to its stored
/// field explicitly.
/// </para>
/// </remarks>
public sealed class FilterExpression
{
    private readonly FilterNode _root;

    private FilterExpression(FilterNode root) => _root = root;

    internal FilterNode Root => _root;

    /// <summary>Whether <paramref name="document"/> satisfies this expression.</summary>
    /// <param name="document">The document whose <see cref="SearchDocument.Fields"/> are tested.</param>
    /// <returns><c>true</c> when the document passes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
    public bool Matches(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return _root.Matches(document);
    }

    /// <summary>An expression that matches every document.</summary>
    public static FilterExpression MatchAll { get; } = new(new AllFilterNode());

    /// <summary>An expression that matches no document.</summary>
    public static FilterExpression MatchNone { get; } = new(new NoneFilterNode());

    /// <summary>Wraps one <see cref="MetadataFilter"/> leaf as an expression.</summary>
    /// <param name="filter">The comparison to evaluate.</param>
    /// <returns>A leaf expression.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filter"/> is null.</exception>
    public static FilterExpression Compare(MetadataFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return new FilterExpression(new ComparisonFilterNode(filter));
    }

    /// <summary>Builds one field comparison leaf.</summary>
    /// <param name="field">Field name in <see cref="SearchDocument.Fields"/>.</param>
    /// <param name="operator">Comparison operator.</param>
    /// <param name="value">Value to compare against.</param>
    /// <param name="fieldType">Shape of the field value; defaults to <see cref="FieldType.String"/>.</param>
    /// <param name="arrayDelimiter">Delimiter for <see cref="FieldType.StringArray"/>; defaults to <c>|</c>.</param>
    /// <returns>A leaf expression.</returns>
    public static FilterExpression Compare(
        string field,
        MetadataFilterOperator @operator,
        string value,
        FieldType fieldType = FieldType.String,
        char arrayDelimiter = '|') =>
        Compare(new MetadataFilter(field, @operator, value, fieldType, arrayDelimiter));

    /// <summary>Wraps a <see cref="FieldRange"/> leaf as an expression.</summary>
    /// <param name="range">The range to evaluate; a prohibited range is negated.</param>
    /// <returns>A leaf expression.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="range"/> is null.</exception>
    public static FilterExpression Range(FieldRange range)
    {
        ArgumentNullException.ThrowIfNull(range);

        if (range.Operator == QueryTermOperator.Prohibited)
            return Not(new FilterExpression(new RangeFilterNode(range with { Operator = QueryTermOperator.None })));

        return new FilterExpression(new RangeFilterNode(range));
    }

    /// <summary>Builds one field range leaf with inclusive or exclusive bounds; null is an open bound.</summary>
    /// <param name="field">Field name in <see cref="SearchDocument.Fields"/>.</param>
    /// <param name="lower">Lower bound, or <c>null</c> when open.</param>
    /// <param name="upper">Upper bound, or <c>null</c> when open.</param>
    /// <param name="includeLower">Whether the lower bound is inclusive.</param>
    /// <param name="includeUpper">Whether the upper bound is inclusive.</param>
    /// <returns>A leaf expression.</returns>
    public static FilterExpression Range(
        string field,
        string? lower,
        string? upper,
        bool includeLower = true,
        bool includeUpper = true) =>
        Range(new FieldRange(field, lower, upper, includeLower, includeUpper));

    /// <summary>Combines expressions with logical AND; empty is <see cref="MatchAll"/>.</summary>
    /// <param name="expressions">Operands.</param>
    /// <returns>The combined expression.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="expressions"/> or an operand is null.</exception>
    public static FilterExpression And(params FilterExpression[] expressions) =>
        Combine(expressions, and: true);

    /// <summary>Combines expressions with logical OR; empty is <see cref="MatchNone"/>.</summary>
    /// <param name="expressions">Operands.</param>
    /// <returns>The combined expression.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="expressions"/> or an operand is null.</exception>
    public static FilterExpression Or(params FilterExpression[] expressions) =>
        Combine(expressions, and: false);

    /// <summary>Negates an expression.</summary>
    /// <param name="expression">The operand.</param>
    /// <returns>Its logical negation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="expression"/> is null.</exception>
    public static FilterExpression Not(FilterExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        return expression._root switch
        {
            AllFilterNode => MatchNone,
            NoneFilterNode => MatchAll,
            NotFilterNode not => new FilterExpression(not.Operand),
            FilterNode node => new FilterExpression(new NotFilterNode(node)),
        };
    }

    /// <summary>Logical AND operator, equivalent to <see cref="And"/>.</summary>
    public static FilterExpression operator &(FilterExpression left, FilterExpression right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return And(left, right);
    }

    /// <summary>Logical OR operator, equivalent to <see cref="Or"/>.</summary>
    public static FilterExpression operator |(FilterExpression left, FilterExpression right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return Or(left, right);
    }

    /// <summary>Logical NOT operator, equivalent to <see cref="Not"/>.</summary>
    public static FilterExpression operator !(FilterExpression expression) => Not(expression);

    /// <summary>
    /// Translates a simple boolean lambda into a filter expression over <see cref="SearchDocument.Fields"/>.
    /// </summary>
    /// <remarks>
    /// Supported syntax is intentionally limited: <c>&amp;&amp;</c>, <c>||</c>, <c>!</c>,
    /// comparisons (including <c>== null</c> / <c>!= null</c>), <c>string.Contains</c>, collection
    /// <c>Contains</c> and <c>Any</c> with an equality or <c>Contains</c> element predicate. A
    /// captured variable or constant may sit on either side of a comparison.
    /// <para>
    /// When <paramref name="fieldNames"/> is supplied, every property path used must have an entry
    /// mapping it to the field name; without it the property path itself (for example
    /// <c>Address.City</c>) is the field name. Collection membership reads the field as
    /// <see cref="FieldType.StringArray"/> with <c>|</c> as the delimiter by default; entries in
    /// <paramref name="arrayDelimiters"/> override it, keyed by property path or mapped field name.
    /// </para>
    /// </remarks>
    /// <typeparam name="T">The mapped document type.</typeparam>
    /// <param name="predicate">The predicate to translate.</param>
    /// <param name="fieldNames">Optional property-path to field-name map.</param>
    /// <param name="arrayDelimiters">Optional per-field delimiter for collection membership.</param>
    /// <returns>The equivalent filter expression.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="predicate"/> is null.</exception>
    /// <exception cref="NotSupportedException">The expression uses an unsupported construct or a member without a mapping.</exception>
    public static FilterExpression For<T>(
        Expression<Func<T, bool>> predicate,
        IReadOnlyDictionary<string, string>? fieldNames = null,
        IReadOnlyDictionary<string, char>? arrayDelimiters = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        if (predicate.Parameters.Count != 1)
            throw new NotSupportedException("A filter predicate must have exactly one parameter.");

        var builder = new ExpressionBuilder(predicate.Parameters[0], fieldNames, arrayDelimiters);
        return new FilterExpression(builder.BuildBoolean(predicate.Body, depth: 0));
    }

    /// <inheritdoc />
    public override string ToString() => FilterString.Print(this);

    private static FilterExpression Combine(FilterExpression[] expressions, bool and)
    {
        ArgumentNullException.ThrowIfNull(expressions);

        for (int i = 0; i < expressions.Length; i++)
            ArgumentNullException.ThrowIfNull(expressions[i]);

        var nodes = new List<FilterNode>(expressions.Length);

        for (int i = 0; i < expressions.Length; i++)
        {
            foreach (FilterNode node in Flatten(expressions[i]._root, and))
            {
                if (node is AllFilterNode)
                {
                    if (and)
                        continue;

                    return MatchAll;
                }

                if (node is NoneFilterNode)
                {
                    if (!and)
                        continue;

                    return MatchNone;
                }

                nodes.Add(node);
            }
        }

        if (nodes.Count == 0)
            return and ? MatchAll : MatchNone;

        if (nodes.Count == 1)
            return new FilterExpression(nodes[0]);

        return new FilterExpression(and ? new AndFilterNode(nodes) : new OrFilterNode(nodes));
    }

    private static IEnumerable<FilterNode> Flatten(FilterNode node, bool and)
    {
        if (and && node is AndFilterNode andNode)
        {
            foreach (FilterNode child in andNode.Operands)
                yield return child;
            yield break;
        }

        if (!and && node is OrFilterNode orNode)
        {
            foreach (FilterNode child in orNode.Operands)
                yield return child;
            yield break;
        }

        yield return node;
    }

    private sealed class ExpressionBuilder(
        ParameterExpression parameter,
        IReadOnlyDictionary<string, string>? fieldNames,
        IReadOnlyDictionary<string, char>? arrayDelimiters)
    {
        private const int MaxDepth = 64;

        public FilterNode BuildBoolean(Expression expression, int depth)
        {
            if (depth > MaxDepth)
                throw new NotSupportedException("The filter expression is nested too deeply.");

            expression = StripQuotes(expression);

            if (expression is BinaryExpression binary)
            {
                switch (binary.NodeType)
                {
                    case ExpressionType.AndAlso:
                    case ExpressionType.And:
                        return new AndFilterNode(
                        [
                            BuildBoolean(binary.Left, depth + 1),
                            BuildBoolean(binary.Right, depth + 1),
                        ]);

                    case ExpressionType.OrElse:
                    case ExpressionType.Or:
                        return new OrFilterNode(
                        [
                            BuildBoolean(binary.Left, depth + 1),
                            BuildBoolean(binary.Right, depth + 1),
                        ]);

                    case ExpressionType.Equal:
                    case ExpressionType.NotEqual:
                    case ExpressionType.GreaterThan:
                    case ExpressionType.GreaterThanOrEqual:
                    case ExpressionType.LessThan:
                    case ExpressionType.LessThanOrEqual:
                        return BuildComparison(binary, depth);
                }
            }

            if (expression is UnaryExpression { NodeType: ExpressionType.Not } not)
                return new NotFilterNode(BuildBoolean(not.Operand, depth + 1));

            if (expression is UnaryExpression unary
                && unary.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked
                && unary.Type == typeof(bool))
            {
                return BuildBoolean(unary.Operand, depth + 1);
            }

            if (expression is MethodCallExpression call && TryBuildMethodCall(call, depth, out FilterNode? callNode))
                return callNode!;

            if (expression is ConstantExpression { Value: bool constant })
                return constant ? new AllFilterNode() : new NoneFilterNode();

            throw new NotSupportedException(
                $"Unsupported filter expression node '{expression.NodeType}'. Supported: &&, ||, !, comparisons, string/collection Contains and Any.");
        }

        private FilterNode BuildComparison(BinaryExpression binary, int depth)
        {
            bool leftIsField = TryReadFieldPath(binary.Left, out string? leftPath);
            bool rightIsField = TryReadFieldPath(binary.Right, out string? rightPath);

            if (leftIsField == rightIsField)
            {
                throw new NotSupportedException(
                    "A filter comparison needs exactly one side to be a property on the lambda parameter and the other to be a constant or captured value.");
            }

            string path = leftIsField ? leftPath! : rightPath!;
            Expression valueExpression = leftIsField ? binary.Right : binary.Left;
            object? value = EvaluateConstant(valueExpression);

            if (value is null)
            {
                if (binary.NodeType is not (ExpressionType.Equal or ExpressionType.NotEqual))
                {
                    throw new NotSupportedException(
                        "Only == and != can compare a field with null.");
                }

                var exists = new RangeFilterNode(new FieldRange(MapField(path), null, null));
                return binary.NodeType == ExpressionType.Equal ? new NotFilterNode(exists) : exists;
            }

            MetadataFilterOperator @operator = binary.NodeType switch
            {
                ExpressionType.Equal => MetadataFilterOperator.Equal,
                ExpressionType.NotEqual => MetadataFilterOperator.NotEqual,
                ExpressionType.GreaterThan => MetadataFilterOperator.GreaterThan,
                ExpressionType.GreaterThanOrEqual => MetadataFilterOperator.GreaterThanOrEqual,
                ExpressionType.LessThan => MetadataFilterOperator.LessThan,
                ExpressionType.LessThanOrEqual => MetadataFilterOperator.LessThanOrEqual,
                _ => throw new NotSupportedException($"Unsupported comparison '{binary.NodeType}'."),
            };

            if (!leftIsField)
                @operator = Reverse(@operator);

            return new ComparisonFilterNode(new MetadataFilter(
                MapField(path),
                @operator,
                FormatValue(value)));
        }

        private bool TryBuildMethodCall(MethodCallExpression call, int _depth, out FilterNode? node)
        {
            node = null;

            if (call.Method.Name == nameof(string.Contains))
            {
                if (call.Object is not null
                    && call.Arguments.Count == 1
                    && call.Object.Type == typeof(string)
                    && TryReadFieldPath(call.Object, out string? path))
                {
                    string text = RequireString(EvaluateConstant(call.Arguments[0]), "string.Contains");
                    node = new ComparisonFilterNode(new MetadataFilter(MapField(path!), MetadataFilterOperator.Contains, text));
                    return true;
                }

                Expression? source = null;
                Expression? valueExpression = null;

                if (call.Object is not null && call.Arguments.Count == 1)
                {
                    source = call.Object;
                    valueExpression = call.Arguments[0];
                }
                else if (call.Object is null && call.Arguments.Count == 2)
                {
                    source = call.Arguments[0];
                    valueExpression = call.Arguments[1];
                }

                if (source is not null
                    && TryStringCollectionSource(source, out Expression? collection))
                {
                    source = collection;
                }
                else
                {
                    source = null;
                }

                if (source is not null
                    && TryReadFieldPath(source, out string? collectionPath))
                {
                    string text = RequireString(EvaluateConstant(valueExpression!), "collection Contains");
                    string field = MapField(collectionPath!);
                    node = new ComparisonFilterNode(new MetadataFilter(
                        field,
                        MetadataFilterOperator.Equal,
                        text,
                        FieldType.StringArray,
                        DelimiterFor(collectionPath!, field)));
                    return true;
                }
            }

            if (call.Method.Name == nameof(Enumerable.Any)
                && call.Object is null
                && call.Method.DeclaringType == typeof(Enumerable)
                && call.Arguments.Count == 2
                && IsStringCollection(call.Arguments[0].Type)
                && TryReadFieldPath(call.Arguments[0], out string? anyPath))
            {
                LambdaExpression? lambda = StripQuotes(call.Arguments[1]) as LambdaExpression;

                if (lambda is null || lambda.Parameters.Count != 1)
                {
                    throw new NotSupportedException(
                        "Any needs a single-parameter lambda over a collection of strings.");
                }

                string field = MapField(anyPath!);
                node = BuildAnyPredicate(lambda.Body, lambda.Parameters[0], field, DelimiterFor(anyPath!, field), _depth);
                return true;
            }

            return false;
        }

        private FilterNode BuildAnyPredicate(
            Expression body,
            ParameterExpression element,
            string field,
            char delimiter,
            int depth)
        {
            if (depth > MaxDepth)
                throw new NotSupportedException("The filter expression is nested too deeply.");

            body = StripConvert(body);

            if (body is BinaryExpression { NodeType: ExpressionType.OrElse or ExpressionType.Or } orExpression)
            {
                return new OrFilterNode(
                [
                    BuildAnyPredicate(orExpression.Left, element, field, delimiter, depth + 1),
                    BuildAnyPredicate(orExpression.Right, element, field, delimiter, depth + 1),
                ]);
            }

            if (body is BinaryExpression { NodeType: ExpressionType.Equal } equal)
            {
                Expression left = StripConvert(equal.Left);
                Expression right = StripConvert(equal.Right);

                if (left == element && right != element)
                    return new ComparisonFilterNode(new MetadataFilter(
                        field, MetadataFilterOperator.Equal, RequireString(EvaluateConstant(right), "Any equality"), FieldType.StringArray, delimiter));

                if (right == element && left != element)
                    return new ComparisonFilterNode(new MetadataFilter(
                        field, MetadataFilterOperator.Equal, RequireString(EvaluateConstant(left), "Any equality"), FieldType.StringArray, delimiter));
            }

            if (body is MethodCallExpression contains
                && contains.Method.Name == nameof(string.Contains)
                && contains.Object is not null
                && StripConvert(contains.Object) == element
                && contains.Arguments.Count == 1)
            {
                return new ComparisonFilterNode(new MetadataFilter(
                    field,
                    MetadataFilterOperator.Contains,
                    RequireString(EvaluateConstant(contains.Arguments[0]), "Any Contains"),
                    FieldType.StringArray,
                    delimiter));
            }

            throw new NotSupportedException(
                "Any supports an equality or string.Contains predicate on the element, optionally joined by ||.");
        }

        private static string RequireString(object? value, string context) =>
            value as string ?? throw new NotSupportedException($"{context} requires a string argument in a filter expression.");

        private static bool IsStringCollection(Type type) =>
            type != typeof(string) && typeof(IEnumerable<string>).IsAssignableFrom(type);

        private static bool TryStringCollectionSource(Expression expression, out Expression? collection)
        {
            collection = null;
            expression = StripConvert(expression);

            if (IsStringCollection(expression.Type))
            {
                collection = expression;
                return true;
            }

            // .NET 10 binds array.Contains(value) to MemoryExtensions.Contains(ReadOnlySpan<string>, string),
            // with an op_Implicit conversion from the array around the member expression.
            if (expression is MethodCallExpression
                {
                    Method.Name: "op_Implicit",
                    Arguments.Count: 1,
                    Type: var resultType,
                } conversion
                && resultType == typeof(ReadOnlySpan<string>))
            {
                collection = StripConvert(conversion.Arguments[0]);
                return IsStringCollection(collection.Type);
            }

            return false;
        }

        private char DelimiterFor(string path, string field)
        {
            if (arrayDelimiters is null)
                return '|';

            if (arrayDelimiters.TryGetValue(path, out char delimiter) ||
                arrayDelimiters.TryGetValue(field, out delimiter))
            {
                return delimiter;
            }

            return '|';
        }

        private bool TryReadFieldPath(Expression expression, out string? path)
        {
            path = null;
            expression = StripConvert(expression);

            var parts = new List<string>();

            while (expression is MemberExpression member)
            {
                if (member.Expression == parameter)
                {
                    parts.Insert(0, member.Member.Name);
                    path = string.Join('.', parts);
                    return true;
                }

                if (member.Expression is null)
                    return false;

                parts.Insert(0, member.Member.Name);
                expression = StripConvert(member.Expression);
            }

            return false;
        }

        private object? EvaluateConstant(Expression expression)
        {
            expression = StripConvert(expression);

            switch (expression)
            {
                case ConstantExpression constant:
                    return constant.Value;

                case MemberExpression member:
                {
                    object? target = member.Expression is null ? null : EvaluateConstant(member.Expression);

                    return member.Member switch
                    {
                        FieldInfo field => field.GetValue(target),
                        PropertyInfo property => property.GetValue(target),
                        _ => throw new NotSupportedException($"Unsupported member '{member.Member.Name}' in a filter value."),
                    };
                }

                case UnaryExpression { NodeType: ExpressionType.Not } not:
                {
                    object? operand = EvaluateConstant(not.Operand);
                    return operand is bool flag ? !flag : throw new NotSupportedException("Unsupported unary value in a filter expression.");
                }

                default:
                    throw new NotSupportedException(
                        "The value side of a filter comparison must be a constant or a captured variable.");
            }
        }

        private string MapField(string path)
        {
            if (fieldNames is null)
                return path;

            if (fieldNames.TryGetValue(path, out string? field))
                return field;

            throw new NotSupportedException(
                $"No field mapping for member '{path}'. Add it to fieldNames.");
        }

        private static Expression StripQuotes(Expression expression)
        {
            while (expression is UnaryExpression { NodeType: ExpressionType.Quote } quote)
                expression = quote.Operand;

            return expression;
        }

        private static Expression StripConvert(Expression expression)
        {
            while (expression is UnaryExpression
                   { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
            {
                expression = convert.Operand;
            }

            return expression;
        }

        private static MetadataFilterOperator Reverse(MetadataFilterOperator @operator) => @operator switch
        {
            MetadataFilterOperator.GreaterThan => MetadataFilterOperator.LessThan,
            MetadataFilterOperator.GreaterThanOrEqual => MetadataFilterOperator.LessThanOrEqual,
            MetadataFilterOperator.LessThan => MetadataFilterOperator.GreaterThan,
            MetadataFilterOperator.LessThanOrEqual => MetadataFilterOperator.GreaterThanOrEqual,
            _ => @operator,
        };

        private static string FormatValue(object value) => value switch
        {
            string text => text,
            bool flag => flag ? "true" : "false",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };
    }
}

internal abstract record FilterNode
{
    public abstract bool Matches(SearchDocument document);
}

internal sealed record AllFilterNode : FilterNode
{
    public override bool Matches(SearchDocument document) => true;
}

internal sealed record NoneFilterNode : FilterNode
{
    public override bool Matches(SearchDocument document) => false;
}

internal sealed record ComparisonFilterNode(MetadataFilter Filter) : FilterNode
{
    public override bool Matches(SearchDocument document) => Filter.Matches(document);
}

internal sealed record RangeFilterNode(FieldRange Range) : FilterNode
{
    public override bool Matches(SearchDocument document) => Range.Matches(document);
}

internal sealed record AndFilterNode(IReadOnlyList<FilterNode> Operands) : FilterNode
{
    public override bool Matches(SearchDocument document)
    {
        for (int i = 0; i < Operands.Count; i++)
        {
            if (!Operands[i].Matches(document))
                return false;
        }

        return true;
    }
}

internal sealed record OrFilterNode(IReadOnlyList<FilterNode> Operands) : FilterNode
{
    public override bool Matches(SearchDocument document)
    {
        for (int i = 0; i < Operands.Count; i++)
        {
            if (Operands[i].Matches(document))
                return true;
        }

        return false;
    }
}

internal sealed record NotFilterNode(FilterNode Operand) : FilterNode
{
    public override bool Matches(SearchDocument document) => !Operand.Matches(document);
}
