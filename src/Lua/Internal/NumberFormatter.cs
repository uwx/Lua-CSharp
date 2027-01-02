using System.Globalization;

namespace Lua.Internal;

static class NumberFormatter
{
    // "g14" prints integers below 1e14 as plain digits, so they can skip the general float
    // formatter (which dominates tostring of integer-valued numbers).
    const double IntegralLimit = 99999999999999.0;

    static bool IsPlainInteger(double value) =>
        value >= -IntegralLimit
        && value <= IntegralLimit
        && Math.Floor(value) == value
        && (value != 0 || BitConverter.DoubleToInt64Bits(value) > 0);

    public static string Format(double value, LuaNumberFormat format)
    {
        if (format == LuaNumberFormat.Lua)
        {
            if (!MathEx.IsFinite(value))
                return FormatSpecial(value, format);
            if (IsPlainInteger(value))
                return ((long)value).ToString(CultureInfo.InvariantCulture);
        }

        return value.ToString(
            format == LuaNumberFormat.Lua ? "g14" : null,
            CultureInfo.InvariantCulture
        );
    }

    public static bool TryFormat(
        double value,
        Span<char> destination,
        out int written,
        LuaNumberFormat format
    )
    {
        if (format == LuaNumberFormat.Lua)
        {
            if (!MathEx.IsFinite(value))
            {
                var text = FormatSpecial(value, format);
                written = text.Length;
                if (text.AsSpan().TryCopyTo(destination))
                    return true;
                written = 0;
                return false;
            }

            if (IsPlainInteger(value))
                return ((long)value).TryFormat(
                    destination,
                    out written,
                    default,
                    CultureInfo.InvariantCulture
                );
        }

        return value.TryFormat(
            destination,
            out written,
            format == LuaNumberFormat.Lua ? "g14" : default,
            CultureInfo.InvariantCulture
        );
    }

    public static string FormatSpecial(double value, LuaNumberFormat format, bool upperCase = false)
    {
        string text;
        if (format == LuaNumberFormat.Lua)
        {
            var negative = BitConverter.DoubleToInt64Bits(value) < 0;
            text = double.IsNaN(value) ? (negative ? "-nan" : "nan") : (negative ? "-inf" : "inf");
        }
        else
            text = value.ToString(CultureInfo.InvariantCulture);
        return upperCase ? text.ToUpperInvariant() : text;
    }
}
