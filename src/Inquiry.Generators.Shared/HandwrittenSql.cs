using System.Text;

namespace Inquiry.Generators;

/// <summary>
/// The quoting, comment and bind-marker rules of one dialect, used to find the named parameters
/// in <c>[InquiryQuery]</c> SQL.
/// </summary>
internal sealed class HandwrittenSqlSyntax
{
    public static readonly HandwrittenSqlSyntax Standard = new();

    /// <summary>The characters that start a named parameter, such as <c>@</c> or <c>:</c>.</summary>
    public string BindPrefixes { get; init; } = "@";

    /// <summary><c>[name]</c> quotes an identifier.</summary>
    public bool BracketIdentifiers { get; init; }

    /// <summary><c>`name`</c> quotes an identifier.</summary>
    public bool BacktickIdentifiers { get; init; }

    /// <summary>A backslash escapes the next character inside a quoted string.</summary>
    public bool BackslashEscapes { get; init; }

    /// <summary><c>#</c> starts a line comment.</summary>
    public bool HashComments { get; init; }

    /// <summary><c>--</c> starts a comment only before whitespace, as in MySQL, where <c>10--@x</c> subtracts.</summary>
    public bool DashCommentNeedsSpace { get; init; }

    /// <summary>A <c>/*</c> inside a block comment opens a nested comment.</summary>
    public bool NestedBlockComments { get; init; }

    /// <summary>PostgreSQL <c>$tag$…$tag$</c> and <c>E'…'</c> strings.</summary>
    public bool PostgreSqlLiterals { get; init; }

    /// <summary>Oracle <c>q'[…]'</c> and <c>nq'[…]'</c> alternative-quote strings.</summary>
    public bool OracleQuotedStrings { get; init; }

    /// <summary>T-SQL <c>DECLARE @name …</c> introduces local scalar and table variables in batch scope.</summary>
    public bool TsqlDeclareVariables { get; init; }
}

/// <summary>One named parameter in handwritten SQL. <see cref="Start"/> is the index of its prefix.</summary>
internal readonly record struct SqlBindToken(int Start, int Length, string Name);

/// <summary>Result of scanning handwritten SQL for bind parameters and dialect-local variables.</summary>
internal readonly record struct HandwrittenSqlScan(
    List<SqlBindToken> BindTokens,
    List<SqlBindToken> DeclaredVariables);

/// <summary>
/// A bind token that appears as the sole argument of <c>IN ( @name )</c> or <c>NOT IN ( @name )</c>,
/// along with the span of its enclosing parentheses.
/// </summary>
internal readonly record struct SqlInListToken(int TokenStart, int OpenParenStart, int CloseParenEnd);

/// <summary>
/// Finds and rewrites the named parameters of <c>[InquiryQuery]</c> SQL. The scan skips string
/// literals, quoted identifiers and comments, so text such as <c>'@x'</c> or <c>-- @x</c> is not a
/// parameter. Names follow C# identifier characters, because each one must match a method parameter.
/// </summary>
internal static class HandwrittenSql
{
    private static readonly List<SqlBindToken> _emptyTokens = [];

    private static readonly HashSet<string> _tsqlStatementStarters = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WITH", "INSERT", "UPDATE", "DELETE", "MERGE", "DECLARE", "SET",
        "IF", "ELSE", "BEGIN", "WHILE", "BREAK", "CONTINUE", "RETURN",
        "EXEC", "EXECUTE", "PRINT", "RAISERROR", "THROW",
        "COMMIT", "ROLLBACK", "SAVE", "TRUNCATE",
        "CREATE", "ALTER", "DROP", "GRANT", "REVOKE", "DENY",
        "USE", "GOTO", "WAITFOR", "OPEN", "FETCH", "CLOSE", "DEALLOCATE",
    };

    public static List<SqlBindToken> FindBindTokens(string sql, HandwrittenSqlSyntax syntax)
        => Scan(sql, syntax).BindTokens;

    public static HandwrittenSqlScan Scan(string sql, HandwrittenSqlSyntax syntax)
    {
        var tokens = new List<SqlBindToken>();
        List<SqlBindToken>? declared = null;
        var i = 0;
        var afterDot = false;
        while (i < sql.Length)
        {
            if (TrySkipComment(sql, i, syntax, out var afterComment))
            {
                i = afterComment;
                continue;
            }

            if (TrySkipLiteralOrQuotedIdentifier(sql, i, syntax, out var afterLiteral))
            {
                i = afterLiteral;
                afterDot = false;
                continue;
            }

            var c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (syntax.TsqlDeclareVariables && !afterDot && TryMatchWord(sql, i, "DECLARE", syntax, out var afterDeclare))
            {
                var afterTrivia = SkipTrivia(sql, afterDeclare, syntax);
                if (afterTrivia < sql.Length && sql[afterTrivia] == '@' && IsBindStart(sql, afterTrivia, '@', syntax))
                {
                    declared ??= new List<SqlBindToken>();
                    i = ScanTsqlDeclare(sql, afterTrivia, syntax, tokens, declared);
                    afterDot = false;
                    continue;
                }

                i = afterDeclare;
                afterDot = false;
                continue;
            }

            if (syntax.BindPrefixes.IndexOf(c) >= 0 && IsBindStart(sql, i, c, syntax))
            {
                tokens.Add(ReadBindToken(sql, i, syntax, out i));
                afterDot = false;
            }
            else if (IsNameStart(c))
            {
                i = ReadWordEnd(sql, i, syntax);
                afterDot = false;
            }
            else
            {
                afterDot = c == '.';
                i++;
            }
        }

        if (declared is null || declared.Count == 0)
        {
            return new HandwrittenSqlScan(tokens, _emptyTokens);
        }

        var declaredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var j = 0; j < declared.Count; j++)
        {
            declaredNames.Add(declared[j].Name);
        }

        var bindTokens = new List<SqlBindToken>(tokens.Count);
        for (var j = 0; j < tokens.Count; j++)
        {
            var token = tokens[j];
            if (!declaredNames.Contains(token.Name))
            {
                bindTokens.Add(token);
            }
        }

        return new HandwrittenSqlScan(bindTokens, declared);
    }

    /// <summary>Replaces each token with the dialect's parameter text for its name.</summary>
    public static string Rewrite(string sql, IReadOnlyList<SqlBindToken> tokens, Func<string, string> parameterText)
    {
        var builder = new StringBuilder(sql.Length + tokens.Count * 8);
        var copied = 0;
        foreach (var token in tokens)
        {
            builder.Append(sql, copied, token.Start - copied);
            builder.Append(parameterText(token.Name));
            copied = token.Start + token.Length;
        }

        builder.Append(sql, copied, sql.Length - copied);
        return builder.ToString();
    }

    /// <summary>
    /// Rewrites each token to its dialect parameter text, replacing the enclosing parentheses of any
    /// collection parameter in an <c>IN ( @name )</c> position with <c>(subquery)</c>.
    /// </summary>
    public static string Rewrite(
        string sql,
        IReadOnlyList<SqlBindToken> tokens,
        IReadOnlyDictionary<int, SqlInListToken> inListTokens,
        Func<string, bool> isCollection,
        Func<string, string> parameterText)
    {
        var builder = new StringBuilder(sql.Length + tokens.Count * 16);
        var copied = 0;
        foreach (var token in tokens)
        {
            if (isCollection(token.Name) && inListTokens.TryGetValue(token.Start, out var inList))
            {
                builder.Append(sql, copied, inList.OpenParenStart - copied);
                builder.Append('(');
                builder.Append(parameterText(token.Name));
                builder.Append(')');
                copied = inList.CloseParenEnd;
            }
            else
            {
                builder.Append(sql, copied, token.Start - copied);
                builder.Append(parameterText(token.Name));
                copied = token.Start + token.Length;
            }
        }

        builder.Append(sql, copied, sql.Length - copied);
        return builder.ToString();
    }

    private enum InListScanToken
    {
        None,
        KeywordIn,
        OpenParen,
        Dot,
        Other,
    }

    /// <summary>
    /// Finds every bind token that appears as the sole non-trivia token inside <c>IN ( @name )</c>
    /// (including <c>NOT IN ( @name )</c>), skipping comments, string literals and quoted identifiers.
    /// Keyed by <see cref="SqlBindToken.Start"/>.
    /// </summary>
    public static Dictionary<int, SqlInListToken> FindInListTokens(string sql, HandwrittenSqlSyntax syntax)
    {
        var result = new Dictionary<int, SqlInListToken>();
        var prev2 = InListScanToken.None;
        var prev1 = InListScanToken.None;
        var openParenStart = -1;
        var i = 0;

        while (i < sql.Length)
        {
            if (TrySkipComment(sql, i, syntax, out var afterComment))
            {
                i = afterComment;
                continue;
            }

            if (TrySkipLiteralOrQuotedIdentifier(sql, i, syntax, out var afterLiteral))
            {
                i = afterLiteral;
                prev2 = prev1;
                prev1 = InListScanToken.Other;
                continue;
            }

            var c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (syntax.BindPrefixes.IndexOf(c) >= 0 && IsBindStart(sql, i, c, syntax))
            {
                var token = ReadBindToken(sql, i, syntax, out var end);
                if (prev2 == InListScanToken.KeywordIn
                    && prev1 == InListScanToken.OpenParen
                    && TryPeekClosingParen(sql, end, syntax, out var closeParenEnd))
                {
                    result[token.Start] = new SqlInListToken(token.Start, openParenStart, closeParenEnd);
                }

                prev2 = prev1;
                prev1 = InListScanToken.Other;
                i = end;
            }
            else if (c == '(')
            {
                prev2 = prev1;
                prev1 = InListScanToken.OpenParen;
                openParenStart = i;
                i++;
            }
            else if (c == '.')
            {
                prev2 = prev1;
                prev1 = InListScanToken.Dot;
                i++;
            }
            else if (IsNameStart(c))
            {
                var end = ReadWordEnd(sql, i, syntax);
                var isInKeyword = prev1 != InListScanToken.Dot
                    && !PrecededByWord(sql, i)
                    && end - i == 2
                    && sql[i] is 'I' or 'i'
                    && sql[i + 1] is 'N' or 'n';
                prev2 = prev1;
                prev1 = isInKeyword ? InListScanToken.KeywordIn : InListScanToken.Other;
                i = end;
            }
            else
            {
                prev2 = prev1;
                prev1 = InListScanToken.Other;
                i++;
            }
        }

        return result;
    }

    private static bool TryPeekClosingParen(string sql, int index, HandwrittenSqlSyntax syntax, out int closeParenEnd)
    {
        var i = SkipTrivia(sql, index, syntax);
        if (i < sql.Length && sql[i] == ')')
        {
            closeParenEnd = i + 1;
            return true;
        }

        closeParenEnd = 0;
        return false;
    }

    private static bool TrySkipComment(string sql, int i, HandwrittenSqlSyntax syntax, out int end)
    {
        var c = sql[i];
        var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
        if ((c == '-' && next == '-' && (!syntax.DashCommentNeedsSpace || i + 2 >= sql.Length || char.IsWhiteSpace(sql[i + 2]) || char.IsControl(sql[i + 2])))
            || (c == '#' && syntax.HashComments))
        {
            end = SkipLine(sql, i);
            return true;
        }

        if (c == '/' && next == '*')
        {
            end = SkipBlockComment(sql, i, syntax.NestedBlockComments);
            return true;
        }

        end = i;
        return false;
    }

    private static bool TrySkipLiteralOrQuotedIdentifier(string sql, int i, HandwrittenSqlSyntax syntax, out int end)
    {
        var c = sql[i];
        var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
        if (c == '\'')
        {
            end = SkipQuoted(sql, i, '\'', syntax.BackslashEscapes);
            return true;
        }

        if (c == '"')
        {
            end = SkipQuoted(sql, i, '"', syntax.BackslashEscapes);
            return true;
        }

        if (c == '[' && syntax.BracketIdentifiers)
        {
            end = SkipQuoted(sql, i, ']', backslashEscapes: false);
            return true;
        }

        if (c == '`' && syntax.BacktickIdentifiers)
        {
            end = SkipQuoted(sql, i, '`', backslashEscapes: false);
            return true;
        }

        if (syntax.PostgreSqlLiterals && (c is 'E' or 'e') && next == '\'' && !PrecededByWord(sql, i))
        {
            end = SkipQuoted(sql, i + 1, '\'', backslashEscapes: true);
            return true;
        }

        if (syntax.PostgreSqlLiterals && c == '$' && !PrecededByWord(sql, i) && TrySkipDollarQuoted(sql, i, out end))
        {
            return true;
        }

        if (syntax.OracleQuotedStrings && (c is 'q' or 'Q') && next == '\'' && !PrecededByWord(sql, i) && i + 2 < sql.Length)
        {
            end = SkipOracleQuoted(sql, i);
            return true;
        }

        if (syntax.OracleQuotedStrings && (c is 'n' or 'N') && (next is 'q' or 'Q') && i + 3 < sql.Length && sql[i + 2] == '\'' && !PrecededByWord(sql, i))
        {
            end = SkipOracleQuoted(sql, i + 1);
            return true;
        }

        end = i;
        return false;
    }

    private static SqlBindToken ReadBindToken(string sql, int start, HandwrittenSqlSyntax syntax, out int end)
    {
        end = start + 1;
        while (end < sql.Length && IsBindNamePart(sql[end], syntax))
        {
            end++;
        }

        return new SqlBindToken(start, end - start, sql.Substring(start + 1, end - start - 1));
    }

    private static int SkipTrivia(string sql, int i, HandwrittenSqlSyntax syntax)
    {
        while (i < sql.Length)
        {
            if (char.IsWhiteSpace(sql[i]))
            {
                i++;
            }
            else if (TrySkipComment(sql, i, syntax, out var afterComment))
            {
                i = afterComment;
            }
            else
            {
                break;
            }
        }

        return i;
    }

    private static bool TryMatchWord(string sql, int i, string word, HandwrittenSqlSyntax syntax, out int end)
    {
        end = i + word.Length;
        if (end > sql.Length || PrecededByWord(sql, i))
        {
            return false;
        }

        if (end < sql.Length && IsWordPart(sql[end], syntax))
        {
            return false;
        }

        return string.Compare(sql, i, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static int ReadWordEnd(string sql, int i, HandwrittenSqlSyntax syntax)
    {
        var end = i + 1;
        while (end < sql.Length && IsWordPart(sql[end], syntax))
        {
            end++;
        }

        return end;
    }

    private static bool IsWordPart(char c, HandwrittenSqlSyntax syntax)
        => IsNamePart(c) || c == '$' || (c == '#' && !syntax.HashComments);

    // Scans one T-SQL DECLARE statement starting at its first @variable token. Declared names go into
    // both `declared` and `allTokens`; any @name referenced inside an initializer goes only into
    // `allTokens` so method parameters remain bind tokens while local variables are filtered out.
    private static int ScanTsqlDeclare(
        string sql,
        int i,
        HandwrittenSqlSyntax syntax,
        List<SqlBindToken> allTokens,
        List<SqlBindToken> declared)
    {
        while (i < sql.Length)
        {
            if (sql[i] != '@' || !IsBindStart(sql, i, '@', syntax))
            {
                return i;
            }

            var variable = ReadBindToken(sql, i, syntax, out i);
            declared.Add(variable);
            allTokens.Add(variable);

            i = SkipTrivia(sql, i, syntax);
            if (TryMatchWord(sql, i, "AS", syntax, out var afterAs))
            {
                i = SkipTrivia(sql, afterAs, syntax);
            }

            i = SkipTsqlType(sql, i, syntax, allTokens);
            i = SkipTrivia(sql, i, syntax);

            if (i < sql.Length && sql[i] == '=')
            {
                i = ScanTsqlInitializer(sql, i + 1, syntax, allTokens);
                i = SkipTrivia(sql, i, syntax);
            }

            if (i < sql.Length && sql[i] == ',')
            {
                var afterComma = SkipTrivia(sql, i + 1, syntax);
                if (afterComma < sql.Length && sql[afterComma] == '@' && IsBindStart(sql, afterComma, '@', syntax))
                {
                    i = afterComma;
                    continue;
                }
            }

            if (i < sql.Length && sql[i] == ';')
            {
                i++;
            }

            return i;
        }

        return i;
    }

    private static int SkipTsqlType(string sql, int i, HandwrittenSqlSyntax syntax, List<SqlBindToken> allTokens)
    {
        if (i >= sql.Length)
        {
            return i;
        }

        string? firstWord = null;
        if (sql[i] == '[' && syntax.BracketIdentifiers)
        {
            i = SkipQuoted(sql, i, ']', backslashEscapes: false);
        }
        else if (sql[i] == '"')
        {
            i = SkipQuoted(sql, i, '"', backslashEscapes: false);
        }
        else if (IsNameStart(sql[i]))
        {
            var end = ReadWordEnd(sql, i, syntax);
            firstWord = sql.Substring(i, end - i);
            i = end;
        }
        else
        {
            return i;
        }

        var afterFirst = SkipTrivia(sql, i, syntax);
        if (afterFirst < sql.Length && sql[afterFirst] == '.')
        {
            i = SkipTrivia(sql, afterFirst + 1, syntax);
            if (i < sql.Length && sql[i] == '[' && syntax.BracketIdentifiers)
            {
                i = SkipQuoted(sql, i, ']', backslashEscapes: false);
            }
            else if (i < sql.Length && sql[i] == '"')
            {
                i = SkipQuoted(sql, i, '"', backslashEscapes: false);
            }
            else if (i < sql.Length && IsNameStart(sql[i]))
            {
                i = ReadWordEnd(sql, i, syntax);
            }
        }
        else if (firstWord is not null)
        {
            i = SkipTsqlMultiWordTypeTail(sql, firstWord, i, syntax);
        }

        var afterType = SkipTrivia(sql, i, syntax);
        if (afterType < sql.Length && sql[afterType] == '(')
        {
            i = ScanBalancedParens(sql, afterType, syntax, allTokens);
        }

        return i;
    }

    private static int SkipTsqlMultiWordTypeTail(string sql, string firstWord, int i, HandwrittenSqlSyntax syntax)
    {
        var next = SkipTrivia(sql, i, syntax);
        if (firstWord.Equals("DOUBLE", StringComparison.OrdinalIgnoreCase) &&
            TryMatchWord(sql, next, "PRECISION", syntax, out var afterPrecision))
        {
            return afterPrecision;
        }

        if ((firstWord.Equals("CHAR", StringComparison.OrdinalIgnoreCase) ||
             firstWord.Equals("CHARACTER", StringComparison.OrdinalIgnoreCase) ||
             firstWord.Equals("BINARY", StringComparison.OrdinalIgnoreCase)) &&
            TryMatchWord(sql, next, "VARYING", syntax, out var afterVarying))
        {
            return afterVarying;
        }

        if (firstWord.Equals("NATIONAL", StringComparison.OrdinalIgnoreCase))
        {
            if (TryMatchWord(sql, next, "TEXT", syntax, out var afterText))
            {
                return afterText;
            }

            if (TryMatchWord(sql, next, "CHARACTER", syntax, out var afterChar) ||
                TryMatchWord(sql, next, "CHAR", syntax, out afterChar))
            {
                var afterCharTrivia = SkipTrivia(sql, afterChar, syntax);
                return TryMatchWord(sql, afterCharTrivia, "VARYING", syntax, out var afterNatVarying)
                    ? afterNatVarying
                    : afterChar;
            }
        }

        return i;
    }

    private static int ScanBalancedParens(string sql, int i, HandwrittenSqlSyntax syntax, List<SqlBindToken> allTokens)
    {
        var depth = 0;
        while (i < sql.Length)
        {
            if (TrySkipComment(sql, i, syntax, out var afterComment))
            {
                i = afterComment;
                continue;
            }

            if (TrySkipLiteralOrQuotedIdentifier(sql, i, syntax, out var afterLiteral))
            {
                i = afterLiteral;
                continue;
            }

            var c = sql[i];
            if (c == '(')
            {
                depth++;
                i++;
            }
            else if (c == ')')
            {
                i++;
                if (--depth <= 0)
                {
                    return i;
                }
            }
            else if (syntax.BindPrefixes.IndexOf(c) >= 0 && IsBindStart(sql, i, c, syntax))
            {
                allTokens.Add(ReadBindToken(sql, i, syntax, out i));
            }
            else
            {
                i++;
            }
        }

        return i;
    }

    // Scans a DECLARE initializer expression until a top-level comma, semicolon, unmatched closing
    // delimiter or T-SQL statement starter, collecting any @name references inside it.
    private static int ScanTsqlInitializer(string sql, int i, HandwrittenSqlSyntax syntax, List<SqlBindToken> allTokens)
    {
        var parenDepth = 0;
        var caseDepth = 0;
        var afterDot = false;

        while (i < sql.Length)
        {
            if (TrySkipComment(sql, i, syntax, out var afterComment))
            {
                i = afterComment;
                continue;
            }

            if (TrySkipLiteralOrQuotedIdentifier(sql, i, syntax, out var afterLiteral))
            {
                i = afterLiteral;
                afterDot = false;
                continue;
            }

            var c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '(')
            {
                parenDepth++;
                afterDot = false;
                i++;
                continue;
            }

            if (c == ')')
            {
                if (parenDepth == 0)
                {
                    return i;
                }

                parenDepth--;
                afterDot = false;
                i++;
                continue;
            }

            if (parenDepth == 0 && caseDepth == 0 && (c == ';' || c == ','))
            {
                return i;
            }

            if (syntax.BindPrefixes.IndexOf(c) >= 0 && IsBindStart(sql, i, c, syntax))
            {
                allTokens.Add(ReadBindToken(sql, i, syntax, out i));
                afterDot = false;
                continue;
            }

            if (IsNameStart(c))
            {
                var end = ReadWordEnd(sql, i, syntax);
                if (parenDepth == 0 && !afterDot)
                {
                    var word = sql.Substring(i, end - i);
                    if (word.Equals("CASE", StringComparison.OrdinalIgnoreCase))
                    {
                        caseDepth++;
                    }
                    else if (word.Equals("END", StringComparison.OrdinalIgnoreCase))
                    {
                        if (caseDepth == 0)
                        {
                            return i;
                        }

                        caseDepth--;
                    }
                    else if (caseDepth == 0 && _tsqlStatementStarters.Contains(word))
                    {
                        return i;
                    }
                }

                i = end;
                afterDot = false;
                continue;
            }

            afterDot = c == '.';
            i++;
        }

        return i;
    }

    // A second prefix is never a parameter, so SQL Server @@ROWCOUNT and x::int stay as written. An @
    // or $ after a word or a closing identifier quote is not one either: Oracle table@dblink and
    // "Order Details"@dblink, and SQLite names that contain $. A colon starts a bind even after a
    // word, as in SQLite SELECT:id, because neither dialect that accepts it uses it inside names.
    private static bool IsBindStart(string sql, int index, char prefix, HandwrittenSqlSyntax syntax)
        => index + 1 < sql.Length
            && IsBindNameStart(sql[index + 1], prefix, syntax)
            && (index == 0 || sql[index - 1] != prefix)
            && (prefix == ':' || (!PrecededByWord(sql, index) && (index == 0 || sql[index - 1] is not ('"' or ']' or '`'))));

    private static bool IsBindNameStart(char c, char prefix, HandwrittenSqlSyntax syntax)
        => IsNameStart(c) || (syntax.TsqlDeclareVariables && prefix == '@' && (c is '#' or '$' || char.IsDigit(c)));

    private static bool IsBindNamePart(char c, HandwrittenSqlSyntax syntax)
        => IsNamePart(c) || (syntax.TsqlDeclareVariables && c is '$' or '#' or '@');

    private static bool PrecededByWord(string sql, int index)
        => index > 0 && (IsNamePart(sql[index - 1]) || sql[index - 1] is '$' or '#');

    private static bool IsNameStart(char c) => c == '_' || char.IsLetter(c);

    // C# identifier-part characters, so a name matches the method parameter it binds to.
    private static bool IsNamePart(char c) => c == '_' || char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) is
        System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark
        or System.Globalization.UnicodeCategory.ConnectorPunctuation or System.Globalization.UnicodeCategory.Format;

    private static int SkipLine(string sql, int index)
    {
        var end = sql.IndexOfAny(['\r', '\n'], index);
        return end < 0 ? sql.Length : end + 1;
    }

    private static int SkipBlockComment(string sql, int index, bool nested)
    {
        var depth = 1;
        var i = index + 2;
        while (i < sql.Length)
        {
            if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/')
            {
                i += 2;
                if (--depth == 0)
                {
                    return i;
                }
            }
            else if (nested && sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                depth++;
                i += 2;
            }
            else
            {
                i++;
            }
        }

        return sql.Length;
    }

    // A doubled closing character is an escaped one, as in 'it''s' and [a]]b].
    private static int SkipQuoted(string sql, int index, char close, bool backslashEscapes)
    {
        var i = index + 1;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (backslashEscapes && c == '\\')
            {
                i += 2;
            }
            else if (c == close)
            {
                if (i + 1 < sql.Length && sql[i + 1] == close)
                {
                    i += 2;
                }
                else
                {
                    return i + 1;
                }
            }
            else
            {
                i++;
            }
        }

        return sql.Length;
    }

    private static bool TrySkipDollarQuoted(string sql, int index, out int end)
    {
        end = index;
        var tagEnd = index + 1;
        if (tagEnd < sql.Length && IsNameStart(sql[tagEnd]))
        {
            while (tagEnd < sql.Length && IsNamePart(sql[tagEnd]))
            {
                tagEnd++;
            }
        }

        if (tagEnd >= sql.Length || sql[tagEnd] != '$')
        {
            return false;
        }

        var tag = sql.Substring(index, tagEnd - index + 1);
        var close = sql.IndexOf(tag, tagEnd + 1, StringComparison.Ordinal);
        end = close < 0 ? sql.Length : close + tag.Length;
        return true;
    }

    private static int SkipOracleQuoted(string sql, int index)
    {
        var open = sql[index + 2];
        var close = open switch
        {
            '[' => ']',
            '{' => '}',
            '(' => ')',
            '<' => '>',
            _ => open,
        };

        for (var i = index + 3; i + 1 < sql.Length; i++)
        {
            if (sql[i] == close && sql[i + 1] == '\'')
            {
                return i + 2;
            }
        }

        return sql.Length;
    }
}
