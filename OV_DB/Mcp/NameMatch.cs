using System;
using System.Collections.Generic;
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

    /// <summary>Whether one column contains any of several queries: a name and its other spellings.</summary>
    public static Expression<Func<T, bool>> ContainsAny<T>(Expression<Func<T, string>> selector, IEnumerable<string> queries)
    {
        Expression body = null;
        foreach (var query in queries)
        {
            var one = Contains(selector, query).Body;
            body = body == null ? one : Expression.OrElse(body, one);
        }
        return Expression.Lambda<Func<T, bool>>(body ?? Expression.Constant(false), selector.Parameters);
    }

    // The short and long forms a station's name is written in: "Köln Hbf" is "Köln Hauptbahnhof".
    private static readonly (string Short, string Long)[] StationWords =
    [
        ("hbf", "hauptbahnhof"), ("hbf.", "hauptbahnhof"), ("hb", "hauptbahnhof"), ("bf", "bahnhof"), ("bf.", "bahnhof"), ("cs", "centraal"), ("c.s.", "centraal")
    ];

    /// <summary>
    /// A station query and the same with each short or long station word swapped for the other,
    /// lowercased: "Köln Hbf" also searches "köln hauptbahnhof", "Utrecht CS" also "utrecht centraal".
    /// </summary>
    public static List<string> StationSpellings(string query)
    {
        var words = query.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var spellings = new List<string> { string.Join(' ', words) };
        for (var i = 0; i < words.Length; i++)
        {
            // Short to long for every short form; long to short only once ("cs", not also "c.s.").
            var swaps = StationWords.Where(w => w.Short == words[i]).Select(w => w.Long)
                .Concat(StationWords.Where(w => w.Long == words[i]).Select(w => w.Short).Take(1));
            foreach (var swapped in swaps)
            {
                var other = (string[])words.Clone();
                other[i] = swapped;
                spellings.Add(string.Join(' ', other));
            }
        }
        return spellings.Distinct().ToList();
    }

    /// <summary>The in-memory counterpart, for values that are not columns (an operator's list of names).</summary>
    public static bool Contains(string value, string query) =>
        value != null && Fold(value).Contains(Fold(query.Trim()), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A name with its punctuation folded away: a hyphen is a space and a comma nothing, so
    /// "Lyon-Perrache" is "Lyon Perrache" and "Amsterdam, Zuid" is "Amsterdam Zuid"; and ø, æ, å
    /// and ß written out, so "København" is "Kobenhavn" and "Straße" "Strasse". Applied the same
    /// way to the column (as SQL REPLACE) and to the query, so the two always agree.
    /// </summary>
    public static string Fold(string value)
    {
        foreach (var (from, to) in Folds)
        {
            value = value.Replace(from, to);
        }
        return value;
    }

    // The letters the database's collation does not fold for us ("Kobenhavn", "Strasse"), then the
    // punctuation. The doubled space twice: three spaces fold to one.
    private static readonly (string From, string To)[] Folds =
    [
        ("ø", "o"), ("Ø", "O"), ("æ", "ae"), ("Æ", "Ae"), ("å", "a"), ("Å", "A"), ("ß", "ss"),
        (",", ""), ("-", " "), ("  ", " "), ("  ", " ")
    ];

    private static readonly System.Reflection.MethodInfo Replace =
        typeof(string).GetMethod(nameof(string.Replace), [typeof(string), typeof(string)])!;

    private static Expression Folded(Expression value)
    {
        foreach (var (from, to) in Folds)
        {
            value = Expression.Call(value, Replace, Expression.Constant(from), Expression.Constant(to));
        }
        return value;
    }

    private static Expression<Func<T, bool>> Build<T>(Expression<Func<T, string>> selector, string query, string method)
    {
        var needle = Expression.Constant(Fold(query.Trim()).ToLowerInvariant());
        var lowered = Expression.Call(Folded(selector.Body), typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!);
        var test = Expression.Call(lowered, typeof(string).GetMethod(method, [typeof(string)])!, needle);
        var notNull = Expression.NotEqual(selector.Body, Expression.Constant(null, typeof(string)));
        return Expression.Lambda<Func<T, bool>>(Expression.AndAlso(notNull, test), selector.Parameters);
    }

    private sealed class ReplaceParameter(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
