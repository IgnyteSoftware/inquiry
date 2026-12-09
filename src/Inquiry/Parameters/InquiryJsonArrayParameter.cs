using System.Buffers;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Inquiry.Parameters;

/// <summary>Binds a collection as one JSON-array string parameter for SQL JSON table functions.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class InquiryJsonArrayParameter
{
    private const int StackBufferLength = 512;

    // Printable ASCII (0x20..0x7F) minus '"' and '\\': any character outside this set needs
    // either JSON escaping or a surrogate check.
    private static readonly SearchValues<char> _safeAsciiChars = SearchValues.Create(BuildSafeAsciiChars());

    /// <summary>Serializes <paramref name="values"/> as JSON and adds one string parameter.</summary>
    public static void Bind<T>(DbCommand command, string parameterName, IEnumerable<T>? values)
    {
        ArgumentNullException.ThrowIfNull(command);

        ArgumentNullException.ThrowIfNull(parameterName);

        var parameter = command.CreateParameter();
        parameter.ParameterName = parameterName;
        parameter.DbType = DbType.String;
        parameter.Value = ToJsonArray(values);
        command.Parameters.Add(parameter);
    }

    internal static string ToJsonArray<T>(IEnumerable<T>? values)
    {
        if (values is null)
        {
            return "[]";
        }

        if (values is T[] array)
        {
            return SerializeSpan<T>(array);
        }

        if (values is List<T> list)
        {
            return SerializeSpan<T>(CollectionsMarshal.AsSpan(list));
        }

        return SerializeEnumerable(values);
    }

    private static string SerializeSpan<T>(ReadOnlySpan<T> values)
    {
        if (values.IsEmpty)
        {
            return "[]";
        }

        if (typeof(T) == typeof(int))
        {
            return SerializeInt32Span(ReinterpretSpan<T, int>(values));
        }

        if (typeof(T) == typeof(int?))
        {
            return SerializeNullableInt32Span(ReinterpretSpan<T, int?>(values));
        }

        if (typeof(T) == typeof(long))
        {
            return SerializeInt64Span(ReinterpretSpan<T, long>(values));
        }

        if (typeof(T) == typeof(long?))
        {
            return SerializeNullableInt64Span(ReinterpretSpan<T, long?>(values));
        }

        if (typeof(T) == typeof(decimal))
        {
            return SerializeDecimalSpan(ReinterpretSpan<T, decimal>(values));
        }

        if (typeof(T) == typeof(decimal?))
        {
            return SerializeNullableDecimalSpan(ReinterpretSpan<T, decimal?>(values));
        }

        if (typeof(T) == typeof(string))
        {
            return SerializeStringSpan(ReinterpretSpan<T, string?>(values));
        }

        var estimated = EstimateCapacity<T>(values.Length);
        Span<char> stack = estimated <= StackBufferLength ? stackalloc char[StackBufferLength] : default;
        var buffer = estimated <= StackBufferLength ? new JsonCharBuffer(stack) : new JsonCharBuffer(estimated);
        try
        {
            buffer.Append('[');
            AppendElement(ref buffer, values[0]);
            for (var i = 1; i < values.Length; i++)
            {
                buffer.Append(',');
                AppendElement(ref buffer, values[i]);
            }

            buffer.Append(']');
            return buffer.ToString();
        }
        finally
        {
            buffer.Dispose();
        }
    }

    private static string SerializeEnumerable<T>(IEnumerable<T> values)
    {
        var estimated = StackBufferLength;
        if (System.Linq.Enumerable.TryGetNonEnumeratedCount(values, out var count))
        {
            if (count == 0)
            {
                return "[]";
            }

            estimated = EstimateCapacity<T>(count);
        }

        Span<char> stack = estimated <= StackBufferLength ? stackalloc char[StackBufferLength] : default;
        var buffer = estimated <= StackBufferLength ? new JsonCharBuffer(stack) : new JsonCharBuffer(estimated);
        try
        {
            buffer.Append('[');
            var first = true;
            foreach (var value in values)
            {
                if (!first)
                {
                    buffer.Append(',');
                }

                first = false;
                AppendElement(ref buffer, value);
            }

            if (first)
            {
                return "[]";
            }

            buffer.Append(']');
            return buffer.ToString();
        }
        finally
        {
            buffer.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<TTo> ReinterpretSpan<TFrom, TTo>(ReadOnlySpan<TFrom> span)
        => MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<TFrom, TTo>(ref MemoryMarshal.GetReference(span)), span.Length);

    private static string SerializeInt32Span(ReadOnlySpan<int> values)
    {
        var estimated = EstimateCapacity(6, values.Length);
        Span<char> stack = estimated <= StackBufferLength ? stackalloc char[StackBufferLength] : default;
        var buffer = estimated <= StackBufferLength ? new JsonCharBuffer(stack) : new JsonCharBuffer(estimated);
        try
        {
            var dest = buffer.GetSpan(12);
            dest[0] = '[';
            values[0].TryFormat(dest.Slice(1), out var written, default, CultureInfo.InvariantCulture);
            buffer.Advance(1 + written);

            for (var i = 1; i < values.Length; i++)
            {
                dest = buffer.GetSpan(12);
                dest[0] = ',';
                values[i].TryFormat(dest.Slice(1), out written, default, CultureInfo.InvariantCulture);
                buffer.Advance(1 + written);
            }

            buffer.Append(']');
            return buffer.ToString();
        }
        finally
        {
            buffer.Dispose();
        }
    }

    private static string SerializeNullableInt32Span(ReadOnlySpan<int?> values)
    {
        var estimated = EstimateCapacity(6, values.Length);
        Span<char> stack = estimated <= StackBufferLength ? stackalloc char[StackBufferLength] : default;
        var buffer = estimated <= StackBufferLength ? new JsonCharBuffer(stack) : new JsonCharBuffer(estimated);
        try
        {
            buffer.Append('[');
            var first = values[0];
            if (first.HasValue)
            {
                var dest = buffer.GetSpan(11);
                first.GetValueOrDefault().TryFormat(dest, out var written, default, CultureInfo.InvariantCulture);
                buffer.Advance(written);
            }
            else
            {
                buffer.AppendNull();
            }

            for (var i = 1; i < values.Length; i++)
            {
                var dest = buffer.GetSpan(12);
                dest[0] = ',';
                var item = values[i];
                if (item.HasValue)
                {
                    item.GetValueOrDefault().TryFormat(dest.Slice(1), out var written, default, CultureInfo.InvariantCulture);
                    buffer.Advance(1 + written);
                }
                else
                {
                    dest[1] = 'n';
                    dest[2] = 'u';
                    dest[3] = 'l';
                    dest[4] = 'l';
                    buffer.Advance(5);
                }
            }

            buffer.Append(']');
            return buffer.ToString();
        }
        finally
        {
            buffer.Dispose();
        }
    }

    private static string SerializeInt64Span(ReadOnlySpan<long> values)
    {
        var estimated = EstimateCapacity(10, values.Length);
        Span<char> stack = estimated <= StackBufferLength ? stackalloc char[StackBufferLength] : default;
        var buffer = estimated <= StackBufferLength ? new JsonCharBuffer(stack) : new JsonCharBuffer(estimated);
        try
        {
            var dest = buffer.GetSpan(21);
            dest[0] = '[';
            values[0].TryFormat(dest.Slice(1), out var written, default, CultureInfo.InvariantCulture);
            buffer.Advance(1 + written);

            for (var i = 1; i < values.Length; i++)
            {
                dest = buffer.GetSpan(21);
                dest[0] = ',';
                values[i].TryFormat(dest.Slice(1), out written, default, CultureInfo.InvariantCulture);
                buffer.Advance(1 + written);
            }

            buffer.Append(']');
            return buffer.ToString();
        }
        finally
        {
            buffer.Dispose();
        }
    }

    private static string SerializeNullableInt64Span(ReadOnlySpan<long?> values)
    {
        var estimated = EstimateCapacity(10, values.Length);
        Span<char> stack = estimated <= StackBufferLength ? stackalloc char[StackBufferLength] : default;
        var buffer = estimated <= StackBufferLength ? new JsonCharBuffer(stack) : new JsonCharBuffer(estimated);
        try
        {
            buffer.Append('[');
            var first = values[0];
            if (first.HasValue)
            {
                var dest = buffer.GetSpan(20);
                first.GetValueOrDefault().TryFormat(dest, out var written, default, CultureInfo.InvariantCulture);
                buffer.Advance(written);
            }
            else
            {
                buffer.AppendNull();
            }

            for (var i = 1; i < values.Length; i++)
            {
                var dest = buffer.GetSpan(21);
                dest[0] = ',';
                var item = values[i];
                if (item.HasValue)
                {
                    item.GetValueOrDefault().TryFormat(dest.Slice(1), out var written, default, CultureInfo.InvariantCulture);
                    buffer.Advance(1 + written);
                }
                else
                {
                    dest[1] = 'n';
                    dest[2] = 'u';
                    dest[3] = 'l';
                    dest[4] = 'l';
                    buffer.Advance(5);
                }
            }

            buffer.Append(']');
            return buffer.ToString();
        }
        finally
        {
            buffer.Dispose();
        }
    }

    private static string SerializeDecimalSpan(ReadOnlySpan<decimal> values)
    {
        var estimated = EstimateCapacity(12, values.Length);
        Span<char> stack = estimated <= StackBufferLength ? stackalloc char[StackBufferLength] : default;
        var buffer = estimated <= StackBufferLength ? new JsonCharBuffer(stack) : new JsonCharBuffer(estimated);
        try
        {
            var dest = buffer.GetSpan(32);
            dest[0] = '[';
            values[0].TryFormat(dest.Slice(1), out var written, default, CultureInfo.InvariantCulture);
            buffer.Advance(1 + written);

            for (var i = 1; i < values.Length; i++)
            {
                dest = buffer.GetSpan(32);
                dest[0] = ',';
                values[i].TryFormat(dest.Slice(1), out written, default, CultureInfo.InvariantCulture);
                buffer.Advance(1 + written);
            }

            buffer.Append(']');
            return buffer.ToString();
        }
        finally
        {
            buffer.Dispose();
        }
    }

    private static string SerializeNullableDecimalSpan(ReadOnlySpan<decimal?> values)
    {
        var estimated = EstimateCapacity(12, values.Length);
        Span<char> stack = estimated <= StackBufferLength ? stackalloc char[StackBufferLength] : default;
        var buffer = estimated <= StackBufferLength ? new JsonCharBuffer(stack) : new JsonCharBuffer(estimated);
        try
        {
            buffer.Append('[');
            var first = values[0];
            if (first.HasValue)
            {
                var dest = buffer.GetSpan(31);
                first.GetValueOrDefault().TryFormat(dest, out var written, default, CultureInfo.InvariantCulture);
                buffer.Advance(written);
            }
            else
            {
                buffer.AppendNull();
            }

            for (var i = 1; i < values.Length; i++)
            {
                var dest = buffer.GetSpan(32);
                dest[0] = ',';
                var item = values[i];
                if (item.HasValue)
                {
                    item.GetValueOrDefault().TryFormat(dest.Slice(1), out var written, default, CultureInfo.InvariantCulture);
                    buffer.Advance(1 + written);
                }
                else
                {
                    dest[1] = 'n';
                    dest[2] = 'u';
                    dest[3] = 'l';
                    dest[4] = 'l';
                    buffer.Advance(5);
                }
            }

            buffer.Append(']');
            return buffer.ToString();
        }
        finally
        {
            buffer.Dispose();
        }
    }

    private static string SerializeStringSpan(ReadOnlySpan<string?> values)
    {
        // Sum exact unescaped lengths up front so we rent one buffer and never resize on ASCII inputs.
        long total = 2L + (values.Length - 1);
        for (var i = 0; i < values.Length; i++)
        {
            var s = values[i];
            total += s is null ? 4 : s.Length + 2;
        }

        var estimated = total <= int.MaxValue ? (int)total : int.MaxValue;
        Span<char> stack = estimated <= StackBufferLength ? stackalloc char[StackBufferLength] : default;
        var buffer = estimated <= StackBufferLength ? new JsonCharBuffer(stack) : new JsonCharBuffer(estimated);
        try
        {
            buffer.Append('[');
            AppendString(ref buffer, values[0]);
            for (var i = 1; i < values.Length; i++)
            {
                buffer.Append(',');
                AppendString(ref buffer, values[i]);
            }

            buffer.Append(']');
            return buffer.ToString();
        }
        finally
        {
            buffer.Dispose();
        }
    }

    private static int EstimateCapacity<T>(int count)
    {
        var elementLength = ElementMetadata<T>._estimatedJsonLength;
        return elementLength == 0 ? StackBufferLength : EstimateCapacity(elementLength, count);
    }

    private static int EstimateCapacity(int estimatedElementLength, int count)
    {
        var estimated = 2L + (((long)estimatedElementLength + 1) * count);
        return estimated <= int.MaxValue ? (int)estimated : int.MaxValue;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendElement<T>(ref JsonCharBuffer buffer, T value)
    {
        if (typeof(T) == typeof(string))
        {
            AppendString(ref buffer, Unsafe.As<T, string?>(ref value));
        }
        else if (typeof(T) == typeof(int))
        {
            AppendFormatted(ref buffer, Unsafe.As<T, int>(ref value));
        }
        else if (typeof(T) == typeof(int?))
        {
            AppendNullable(ref buffer, Unsafe.As<T, int?>(ref value));
        }
        else if (typeof(T) == typeof(long))
        {
            AppendFormatted(ref buffer, Unsafe.As<T, long>(ref value));
        }
        else if (typeof(T) == typeof(long?))
        {
            AppendNullable(ref buffer, Unsafe.As<T, long?>(ref value));
        }
        else if (typeof(T) == typeof(decimal))
        {
            AppendFormatted(ref buffer, Unsafe.As<T, decimal>(ref value));
        }
        else if (typeof(T) == typeof(decimal?))
        {
            AppendNullable(ref buffer, Unsafe.As<T, decimal?>(ref value));
        }
        else if (typeof(T) == typeof(byte))
        {
            AppendFormatted(ref buffer, Unsafe.As<T, byte>(ref value));
        }
        else if (typeof(T) == typeof(sbyte))
        {
            AppendFormatted(ref buffer, unchecked((byte)Unsafe.As<T, sbyte>(ref value)));
        }
        else if (typeof(T) == typeof(short))
        {
            AppendFormatted(ref buffer, Unsafe.As<T, short>(ref value));
        }
        else if (typeof(T) == typeof(ushort))
        {
            AppendFormatted(ref buffer, unchecked((short)Unsafe.As<T, ushort>(ref value)));
        }
        else if (typeof(T) == typeof(uint))
        {
            AppendFormatted(ref buffer, unchecked((int)Unsafe.As<T, uint>(ref value)));
        }
        else if (typeof(T) == typeof(ulong))
        {
            AppendFormatted(ref buffer, unchecked((long)Unsafe.As<T, ulong>(ref value)));
        }
        else if (typeof(T) == typeof(float))
        {
            AppendFinite(ref buffer, Unsafe.As<T, float>(ref value));
        }
        else if (typeof(T) == typeof(double))
        {
            AppendFinite(ref buffer, Unsafe.As<T, double>(ref value));
        }
        else if (typeof(T) == typeof(byte?))
        {
            AppendNullable(ref buffer, Unsafe.As<T, byte?>(ref value));
        }
        else if (typeof(T) == typeof(sbyte?))
        {
            AppendNullableSByte(ref buffer, Unsafe.As<T, sbyte?>(ref value));
        }
        else if (typeof(T) == typeof(short?))
        {
            AppendNullable(ref buffer, Unsafe.As<T, short?>(ref value));
        }
        else if (typeof(T) == typeof(ushort?))
        {
            AppendNullableUInt16(ref buffer, Unsafe.As<T, ushort?>(ref value));
        }
        else if (typeof(T) == typeof(uint?))
        {
            AppendNullableUInt32(ref buffer, Unsafe.As<T, uint?>(ref value));
        }
        else if (typeof(T) == typeof(ulong?))
        {
            AppendNullableUInt64(ref buffer, Unsafe.As<T, ulong?>(ref value));
        }
        else if (typeof(T) == typeof(float?))
        {
            AppendNullableFinite(ref buffer, Unsafe.As<T, float?>(ref value));
        }
        else if (typeof(T) == typeof(double?))
        {
            AppendNullableFinite(ref buffer, Unsafe.As<T, double?>(ref value));
        }
        else
        {
            AppendBoxedValue(ref buffer, value);
        }
    }

    private static void AppendBoxedValue<T>(ref JsonCharBuffer buffer, T value)
    {
        if (value is null)
        {
            buffer.AppendNull();
            return;
        }

        object boxed = value;
        var type = ElementMetadata<T>._type;
        if (ElementMetadata<T>._isEnum)
        {
            boxed = EnumStorageValue(boxed, ElementMetadata<T>._enumUnderlyingType!);
        }

        switch (boxed)
        {
            case string s:
                AppendJsonString(ref buffer, s);
                break;
            case char c:
                AppendJsonChar(ref buffer, c);
                break;
            case bool b:
                buffer.Append(b ? "true" : "false");
                break;
            case byte v:
                AppendFormatted(ref buffer, v);
                break;
            case sbyte v:
                AppendFormatted(ref buffer, unchecked((byte)v));
                break;
            case short v:
                AppendFormatted(ref buffer, v);
                break;
            case ushort v:
                AppendFormatted(ref buffer, unchecked((short)v));
                break;
            case int v:
                AppendFormatted(ref buffer, v);
                break;
            case uint v:
                AppendFormatted(ref buffer, unchecked((int)v));
                break;
            case long v:
                AppendFormatted(ref buffer, v);
                break;
            case ulong v:
                AppendFormatted(ref buffer, unchecked((long)v));
                break;
            case float v when float.IsFinite(v):
                AppendFormatted(ref buffer, v, "R");
                break;
            case double v when double.IsFinite(v):
                AppendFormatted(ref buffer, v, "R");
                break;
            case float:
                throw new ArgumentOutOfRangeException(nameof(value), "JSON does not support non-finite floating-point values.");
            case double:
                throw new ArgumentOutOfRangeException(nameof(value), "JSON does not support non-finite floating-point values.");
            case decimal v:
                AppendFormatted(ref buffer, v);
                break;
            case Guid v:
                AppendQuotedFormatted(ref buffer, v, "D");
                break;
            case DateTime v:
                AppendQuotedFormatted(ref buffer, v, "O");
                break;
            case DateTimeOffset v:
                AppendQuotedFormatted(ref buffer, v, "O");
                break;
            case DateOnly v:
                AppendQuotedFormatted(ref buffer, v, "yyyy-MM-dd");
                break;
            case TimeOnly v:
                AppendQuotedFormatted(ref buffer, v, "O");
                break;
            case byte[] v:
                AppendBase64String(ref buffer, v);
                break;
            default:
                throw new NotSupportedException($"JSON array binding does not support element type '{type}'.");
        }
    }

    private static long EnumStorageValue(object value, Type underlyingType)
        => Type.GetTypeCode(underlyingType) switch
        {
            TypeCode.SByte => unchecked((byte)Convert.ToSByte(value, CultureInfo.InvariantCulture)),
            TypeCode.Byte => Convert.ToByte(value, CultureInfo.InvariantCulture),
            TypeCode.Int16 => Convert.ToInt16(value, CultureInfo.InvariantCulture),
            TypeCode.UInt16 => unchecked((short)Convert.ToUInt16(value, CultureInfo.InvariantCulture)),
            TypeCode.Int32 => Convert.ToInt32(value, CultureInfo.InvariantCulture),
            TypeCode.UInt32 => unchecked((int)Convert.ToUInt32(value, CultureInfo.InvariantCulture)),
            TypeCode.Int64 => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            TypeCode.UInt64 => unchecked((long)Convert.ToUInt64(value, CultureInfo.InvariantCulture)),
            _ => throw new NotSupportedException($"Enum underlying type '{underlyingType}' is not supported."),
        };

    // Reflection is paid once per closed T, never once per element. The cached facts are trim/AOT safe:
    // no members are discovered or invoked dynamically.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2743:Static fields should not be used in generic types", Justification = "One cache per closed element type is intended.")]
    private static class ElementMetadata<T>
    {
        internal static readonly Type _type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        internal static readonly bool _isEnum = _type.IsEnum;
        internal static readonly Type? _enumUnderlyingType = _isEnum ? Enum.GetUnderlyingType(_type) : null;
        internal static readonly int _estimatedJsonLength = GetEstimatedJsonLength(_type);

        private static int GetEstimatedJsonLength(Type type)
        {
            // Common widths avoid both repeated growth and allocating every value at its maximum width.
            if (type == typeof(bool))
            {
                return 5;
            }

            if (type == typeof(byte) || type == typeof(sbyte))
            {
                return 3;
            }

            if (type == typeof(short) || type == typeof(ushort))
            {
                return 4;
            }

            if (type == typeof(int) || type == typeof(uint))
            {
                return 6;
            }

            if (type == typeof(long) || type == typeof(ulong))
            {
                return 10;
            }

            if (type == typeof(float))
            {
                return 8;
            }

            if (type == typeof(double) || type == typeof(decimal))
            {
                return 12;
            }

            if (type == typeof(char))
            {
                return 8;
            }

            if (type == typeof(Guid))
            {
                return 38;
            }

            if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
            {
                return 35;
            }

            if (type == typeof(DateOnly))
            {
                return 12;
            }

            if (type == typeof(TimeOnly))
            {
                return 18;
            }

            if (type.IsEnum)
            {
                return GetEstimatedJsonLength(Enum.GetUnderlyingType(type));
            }

            return 0;
        }
    }

    private static void AppendString(ref JsonCharBuffer buffer, string? value)
    {
        if (value is null)
        {
            buffer.AppendNull();
        }
        else
        {
            AppendJsonString(ref buffer, value);
        }
    }

    private static void AppendFormatted<T>(ref JsonCharBuffer buffer, T value, ReadOnlySpan<char> format = default)
        where T : ISpanFormattable
    {
        var dest = buffer.GetSpan(64);
        if (!value.TryFormat(dest, out var charsWritten, format, CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException($"The JSON value '{typeof(T)}' exceeded the formatting buffer.");
        }

        buffer.Advance(charsWritten);
    }

    private static void AppendQuotedFormatted<T>(ref JsonCharBuffer buffer, T value, ReadOnlySpan<char> format)
        where T : ISpanFormattable
    {
        var dest = buffer.GetSpan(66);
        dest[0] = '"';
        if (!value.TryFormat(dest.Slice(1), out var charsWritten, format, CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException($"The JSON value '{typeof(T)}' exceeded the formatting buffer.");
        }

        dest[1 + charsWritten] = '"';
        buffer.Advance(charsWritten + 2);
    }

    private static void AppendBase64String(ref JsonCharBuffer buffer, byte[] value)
    {
        var base64Length = ((value.Length + 2) / 3) * 4;
        var dest = buffer.GetSpan(base64Length + 2);
        dest[0] = '"';
        if (!Convert.TryToBase64Chars(value, dest.Slice(1), out var charsWritten))
        {
            throw new InvalidOperationException("Failed to encode byte array as Base64 JSON string.");
        }

        dest[1 + charsWritten] = '"';
        buffer.Advance(charsWritten + 2);
    }

    private static void AppendFinite(ref JsonCharBuffer buffer, float value)
    {
        if (!float.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "JSON does not support non-finite floating-point values.");
        }

        AppendFormatted(ref buffer, value, "R");
    }

    private static void AppendFinite(ref JsonCharBuffer buffer, double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "JSON does not support non-finite floating-point values.");
        }

        AppendFormatted(ref buffer, value, "R");
    }

    private static void AppendNullable<T>(ref JsonCharBuffer buffer, T? value)
        where T : struct, ISpanFormattable
    {
        if (value.HasValue)
        {
            AppendFormatted(ref buffer, value.GetValueOrDefault());
        }
        else
        {
            buffer.AppendNull();
        }
    }

    private static void AppendNullableSByte(ref JsonCharBuffer buffer, sbyte? value)
    {
        if (value.HasValue)
        {
            AppendFormatted(ref buffer, unchecked((byte)value.GetValueOrDefault()));
        }
        else
        {
            buffer.AppendNull();
        }
    }

    private static void AppendNullableUInt16(ref JsonCharBuffer buffer, ushort? value)
    {
        if (value.HasValue)
        {
            AppendFormatted(ref buffer, unchecked((short)value.GetValueOrDefault()));
        }
        else
        {
            buffer.AppendNull();
        }
    }

    private static void AppendNullableUInt32(ref JsonCharBuffer buffer, uint? value)
    {
        if (value.HasValue)
        {
            AppendFormatted(ref buffer, unchecked((int)value.GetValueOrDefault()));
        }
        else
        {
            buffer.AppendNull();
        }
    }

    private static void AppendNullableUInt64(ref JsonCharBuffer buffer, ulong? value)
    {
        if (value.HasValue)
        {
            AppendFormatted(ref buffer, unchecked((long)value.GetValueOrDefault()));
        }
        else
        {
            buffer.AppendNull();
        }
    }

    private static void AppendNullableFinite(ref JsonCharBuffer buffer, float? value)
    {
        if (value.HasValue)
        {
            AppendFinite(ref buffer, value.GetValueOrDefault());
        }
        else
        {
            buffer.AppendNull();
        }
    }

    private static void AppendNullableFinite(ref JsonCharBuffer buffer, double? value)
    {
        if (value.HasValue)
        {
            AppendFinite(ref buffer, value.GetValueOrDefault());
        }
        else
        {
            buffer.AppendNull();
        }
    }

    private static void AppendJsonChar(ref JsonCharBuffer buffer, char c)
    {
        buffer.Append('"');
        AppendEscapedOrRawChar(ref buffer, c);
        buffer.Append('"');
    }

    private static void AppendJsonString(ref JsonCharBuffer buffer, string value)
    {
        var span = value.AsSpan();
        var idx = span.IndexOfAnyExcept(_safeAsciiChars);
        if (idx < 0)
        {
            var dest = buffer.GetSpan(span.Length + 2);
            dest[0] = '"';
            span.CopyTo(dest.Slice(1));
            dest[span.Length + 1] = '"';
            buffer.Advance(span.Length + 2);
            return;
        }

        buffer.Append('"');
        while (true)
        {
            if (idx > 0)
            {
                buffer.Append(span.Slice(0, idx));
            }

            AppendEscapedOrRawChar(ref buffer, span[idx]);
            span = span.Slice(idx + 1);
            if (span.IsEmpty)
            {
                break;
            }

            idx = span.IndexOfAnyExcept(_safeAsciiChars);
            if (idx < 0)
            {
                buffer.Append(span);
                break;
            }
        }

        buffer.Append('"');
    }

    private static void AppendEscapedOrRawChar(ref JsonCharBuffer buffer, char c)
    {
        switch (c)
        {
            case '"':
                buffer.Append("\\\"");
                break;
            case '\\':
                buffer.Append("\\\\");
                break;
            case '\b':
                buffer.Append("\\b");
                break;
            case '\f':
                buffer.Append("\\f");
                break;
            case '\n':
                buffer.Append("\\n");
                break;
            case '\r':
                buffer.Append("\\r");
                break;
            case '\t':
                buffer.Append("\\t");
                break;
            default:
                if (c < ' ' || char.IsSurrogate(c))
                {
                    const string hex = "0123456789abcdef";
                    var dest = buffer.GetSpan(6);
                    dest[0] = '\\';
                    dest[1] = 'u';
                    dest[2] = hex[(c >> 12) & 0xF];
                    dest[3] = hex[(c >> 8) & 0xF];
                    dest[4] = hex[(c >> 4) & 0xF];
                    dest[5] = hex[c & 0xF];
                    buffer.Advance(6);
                }
                else
                {
                    buffer.Append(c);
                }
                break;
        }
    }

    private static char[] BuildSafeAsciiChars()
    {
        var chars = new char[94];
        var pos = 0;
        for (var c = ' '; c <= '\x7F'; c++)
        {
            if (c != '"' && c != '\\')
            {
                chars[pos++] = c;
            }
        }

        return chars;
    }

    private ref struct JsonCharBuffer
    {
        private char[]? _rented;
        private Span<char> _buffer;
        private int _pos;

        internal JsonCharBuffer(Span<char> initialBuffer)
        {
            _rented = null;
            _buffer = initialBuffer;
            _pos = 0;
        }

        internal JsonCharBuffer(int initialCapacity)
        {
            _rented = ArrayPool<char>.Shared.Rent(initialCapacity);
            _buffer = _rented;
            _pos = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Span<char> GetSpan(int required)
        {
            if (_pos + required > _buffer.Length)
            {
                Grow(required);
            }

            return _buffer.Slice(_pos);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Advance(int count) => _pos += count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Append(char value)
        {
            if (_pos >= _buffer.Length)
            {
                Grow(1);
            }

            _buffer[_pos++] = value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Append(ReadOnlySpan<char> value)
        {
            if (_pos + value.Length > _buffer.Length)
            {
                Grow(value.Length);
            }

            value.CopyTo(_buffer.Slice(_pos));
            _pos += value.Length;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void AppendNull()
        {
            var dest = GetSpan(4);
            dest[0] = 'n';
            dest[1] = 'u';
            dest[2] = 'l';
            dest[3] = 'l';
            _pos += 4;
        }

        public override readonly string ToString() => new(_buffer.Slice(0, _pos));

        internal void Dispose()
        {
            var rented = _rented;
            if (rented is not null)
            {
                _rented = null;
                ArrayPool<char>.Shared.Return(rented);
            }
        }

        private void Grow(int required)
        {
            var minSize = _pos + required;
            var newSize = Math.Max(_buffer.Length * 2, minSize);
            var next = ArrayPool<char>.Shared.Rent(newSize);
            _buffer.Slice(0, _pos).CopyTo(next);
            var previous = _rented;
            _rented = next;
            _buffer = next;
            if (previous is not null)
            {
                ArrayPool<char>.Shared.Return(previous);
            }
        }
    }
}
