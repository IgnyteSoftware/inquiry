using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using Inquiry.Commands;
using Inquiry.Parameters;

namespace Inquiry;

/// <summary>
/// Factory helpers for building parameterized ad-hoc SQL commands.
/// </summary>
public static class InquirySql
{
    private const int MaxCachedFormats = 512;

    // Generated parameter names for the common interpolation arities, so converting a
    // FormattableString doesn't allocate a fresh name string per hole.
    private static readonly string[] _cachedNames =
    {
        "@p0", "@p1", "@p2", "@p3", "@p4", "@p5", "@p6", "@p7",
        "@p8", "@p9", "@p10", "@p11", "@p12", "@p13", "@p14", "@p15",
    };

    // Bounded cache of formatted SQL templates keyed by (FormattableString.Format, ArgumentCount).
    // Interpolated SQL literals pass the same interned format string on every call, so caching
    // avoids allocating placeholders[] and re-running string.Format per execution.
    private static readonly ConcurrentDictionary<(string Format, int ArgCount), string> _formattedSqlCache = new();
    private static int _formattedSqlCacheCount;

    /// <summary>
    /// Converts an interpolated SQL string into an <see cref="InquiryCommand"/> by replacing every
    /// interpolation hole with a generated parameter name (<c>@p0</c>, <c>@p1</c>, ...).
    /// </summary>
    public static InquiryCommand Sql(
        FormattableString commandText,
        CommandType? commandType = null,
        int? commandTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(commandText);

        var args = commandText.GetArguments();
        if (args.Length == 0)
        {
            // Format still holds the doubled braces of the interpolated string. Formatting removes them.
            return new InquiryCommand(commandText.ToString(CultureInfo.InvariantCulture), commandType, commandTimeout);
        }

        var parameters = new InquiryParameter[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            var name = i < _cachedNames.Length ? _cachedNames[i] : "@p" + i.ToString(CultureInfo.InvariantCulture);
            parameters[i] = new InquiryParameter(name, CoerceAdHocValue(args[i]));
        }

        var sql = FormatSqlTemplate(commandText.Format, args.Length);
        return InquiryCommand.CreateOwned(sql, parameters, commandType, commandTimeout);
    }

    private static string FormatSqlTemplate(string format, int argCount)
    {
        var key = (format, argCount);
        if (_formattedSqlCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var placeholders = new object[argCount];
        for (var i = 0; i < argCount; i++)
        {
            placeholders[i] = i < _cachedNames.Length ? _cachedNames[i] : "@p" + i.ToString(CultureInfo.InvariantCulture);
        }

        var sql = string.Format(CultureInfo.InvariantCulture, format, placeholders);
        if (Volatile.Read(ref _formattedSqlCacheCount) < MaxCachedFormats)
        {
            if (Interlocked.Increment(ref _formattedSqlCacheCount) <= MaxCachedFormats)
            {
                if (!_formattedSqlCache.TryAdd(key, sql))
                {
                    Interlocked.Decrement(ref _formattedSqlCacheCount);
                }
            }
            else
            {
                Interlocked.Decrement(ref _formattedSqlCacheCount);
            }
        }

        return sql;
    }

    private static object? CoerceAdHocValue(object? value)
    {
        if (value is null)
        {
            return null;
        }

        var type = value.GetType();
        if (type.IsEnum)
        {
            value = System.Convert.ChangeType(value, Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture);
        }

        return value switch
        {
            sbyte v => unchecked((byte)v),
            ushort v => unchecked((short)v),
            uint v => unchecked((int)v),
            ulong v => unchecked((long)v),
            _ => value,
        };
    }
}
