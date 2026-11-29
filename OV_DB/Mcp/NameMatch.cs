using System;
using System.Linq;
using System.Linq.Expressions;

namespace OV_DB.Mcp;

/// <summary>
/// The one place name matching is decided, for <c>resolve</c> and every name filter. Lower-casing
/// both sides makes it case-insensitive on any provider (MariaDB's collation already is; Postgres
/// and the in-memory test provider are not), so the choice the Postgres migration still has to
/// make — ICU collation, ILike, unaccent — changes here and nowhere else.
/// </summary>
public static class NameMatch
{
    /// <summary><c>row => selector(row) != null &amp;&amp; selector(row).ToLower().Contains(query.ToLower())</c></summary>
    public static Expression<Func<T, bool>> Contains<T>(Expression<Func<T, string>> selector, string query) =>
        Build(selector, query, nameof(string.Contains));

    /// <summary>The same, for the whole value rather than a part of it.</summary>
    public static Expression<Func<T, bool>> Is<T>(Expression<Func<T, string>> selector, string query) =>
        Build(selector, query, nameof(string.Equals));

    /// <summary>Whether any of several columns contains the query.</summary>
    public static Expression<Func<T, bool>> AnyContains<T>(string query, params Expression<Func<T, string>>[] selectors)
    {
        var parameter = Expression.Parameter(typeof(T), "row");
        Expression body = null;
        foreach (var selector in selectors)
        {
            var one = new ReplaceParameter(selector.Parameters[0], parameter).Visit(Contains(selector, query).Body);
            body = body == null ? one : Expression.OrElse(body, one);
        }
        return Expression.Lambda<Func<T, bool>>(body ?? Expression.Constant(false), parameter);
    }

    /// <summary>The in-memory counterpart, for values that are not columns (an operator's list of names).</summary>
    public static bool Contains(string value, string query) =>
        value != null && value.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);

    private static Expression<Func<T, bool>> Build<T>(Expression<Func<T, string>> selector, string query, string method)
    {
        var needle = Expression.Constant(query.Trim().ToLowerInvariant());
        var lowered = Expression.Call(selector.Body, typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!);
        var test = Expression.Call(lowered, typeof(string).GetMethod(method, [typeof(string)])!, needle);
        var notNull = Expression.NotEqual(selector.Body, Expression.Constant(null, typeof(string)));
        return Expression.Lambda<Func<T, bool>>(Expression.AndAlso(notNull, test), selector.Parameters);
    }

    private sealed class ReplaceParameter(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
