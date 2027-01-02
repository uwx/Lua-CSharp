using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Lua.Internal;
using Lua.Internal.CompilerServices;
using Lua.Runtime;
#if NFM_WORLD
using FixedMathSharp;
using NFMWorldLibrary.FixedMath;
#endif

namespace Lua;

public enum LuaValueType : byte
{
    Nil,
    Boolean,
    String,
    Number,
    Integer,
    Function,
    Thread,
    LightUserData,
    UserData,
    Table,

#if NFM_WORLD
    // Added NFMW types
    Fixed64,
    Fixed64Vector3,
    Fixed64Angle,
    Fixed64Euler,
#endif

    // this is like userdata but the type is wrapped so you don't need to make your type implement ILuaUserData,
    // useful for e.g. making userdatas out of standard library objects
    UserData2,

    // Ugly hacks to save allocation size on UpValue and UpValueSlot
    // Internal type for open upvalues. Not to be used directly except by UpValue.
    // integer = registerIndex, referenceValue = LuaStack
    UpValue,

    // Internal type for UpValueSlot containing an UpValue
    // referenceValue = UpValue
    UpValueCell
}

internal class UserDataObject : ILuaUserData
{
    public object? Value { get; set; }
    public LuaTable? Metatable { get; set; }
}

/// <summary>
/// The unboxed payload of a <see cref="LuaValue"/>. Built from 8-byte fields rather than a byte
/// buffer so that it is aligned inside the value, and so that numbers are written and read as plain
/// fields: going through memory costs a store-forwarding stall on every value the VM produces.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ValueUnion
{
    internal long Bits;
#if NFM_WORLD
    // Room for the largest inline payload, Vector3d (3 * 8 bytes).
    long bits1;
    long bits2;
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ValueUnion(long bits)
    {
        Unsafe.SkipInit(out this);
        Bits = bits;
    }

#if NFM_WORLD
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ValueUnion Create<T>(in T value)
        where T : unmanaged
    {
        Unsafe.SkipInit(out ValueUnion union);
        Unsafe.As<ValueUnion, T>(ref union) = value;
        return union;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly T Read<T>()
        where T : unmanaged => Unsafe.As<ValueUnion, T>(ref Unsafe.AsRef(in this));
#endif
}

[StructLayout(LayoutKind.Auto)]
public readonly struct LuaValue : IEquatable<LuaValue>
{
    public static LuaValue Nil
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new LuaValue(LuaValueType.Nil, null);
    }

    public readonly LuaValueType Type;
    internal readonly object? referenceValue;
    internal readonly ValueUnion valueUnion;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal double ReadAsDouble() => BitConverter.Int64BitsToDouble(valueUnion.Bits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long ReadAsInt64() => valueUnion.Bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal double ReadAsNumber() => Type == LuaValueType.Integer ? ReadAsInt64() : ReadAsDouble();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool ReadAsBool() => ReadAsDouble() != 0;

#if NFM_WORLD
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Fixed64 ReadAsFixed64() => valueUnion.Read<Fixed64>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Vector3d ReadAsF64Vector3() => valueUnion.Read<Vector3d>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal f64AngleSingle ReadAsF64Angle() => valueUnion.Read<f64AngleSingle>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal f64Euler ReadAsF64Euler() => valueUnion.Read<f64Euler>();
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal UserDataObject ReadAsUserData2() => Unsafe.As<UserDataObject>(referenceValue!);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal LuaValue(LuaValueType type, double value, object? referenceValue)
    {
        Type = type;
        this.referenceValue = referenceValue;
        valueUnion = new(BitConverter.DoubleToInt64Bits(value));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal LuaValue(LuaValueType type, long value, object? referenceValue)
    {
        Type = type;
        this.referenceValue = referenceValue;
        valueUnion = new(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal LuaValue(LuaValueType type, object? referenceValue)
    {
        Type = type;
        this.referenceValue = referenceValue;
        Unsafe.SkipInit(out valueUnion);
    }

    private bool TryReadNumberAs<T>([MaybeNullWhen(false)] out T result)
    {
        double value = ReadAsDouble();

        if (typeof(T) == typeof(float))
        {
            result = (T) (object) (float) value;
            return true;
        }
        else if (typeof(T) == typeof(byte))
        {
            if (MathEx.IsInteger(value) && value is >= byte.MinValue and <= byte.MaxValue)
            {
                result = (T) (object) (byte) value;
                return true;
            }
        }
        else if (typeof(T) == typeof(sbyte))
        {
            if (MathEx.IsInteger(value) && value is >= sbyte.MinValue and <= sbyte.MaxValue)
            {
                result = (T) (object) (sbyte) value;
                return true;
            }
        }
        else if (typeof(T) == typeof(short))
        {
            if (MathEx.IsInteger(value) && value is >= short.MinValue and <= short.MaxValue)
            {
                result = (T) (object) (short) value;
                return true;
            }
        }
        else if (typeof(T) == typeof(ushort))
        {
            if (MathEx.IsInteger(value) && value is >= ushort.MinValue and <= ushort.MaxValue)
            {
                result = (T) (object) (ushort) value;
                return true;
            }
        }
        else if (typeof(T) == typeof(int))
        {
            if (MathEx.IsInteger(value) && value is >= int.MinValue and <= int.MaxValue)
            {
                result = (T) (object) (int) value;
                return true;
            }
        }
        else if (typeof(T) == typeof(uint))
        {
            if (MathEx.IsInteger(value) && value is >= uint.MinValue and <= uint.MaxValue)
            {
                result = (T) (object) (uint) value;
                return true;
            }
        }
        else if (typeof(T) == typeof(long))
        {
            // The upper bound is exclusive: long.MaxValue rounds to 2^63 as a double.
            if (MathEx.IsInteger(value) && value is >= long.MinValue and < 9223372036854775808d)
            {
                result = (T) (object) (long) value;
                return true;
            }
        }
        else if (typeof(T) == typeof(ulong))
        {
            if (MathEx.IsInteger(value) && value is >= 0 and < 18446744073709551616d)
            {
                result = (T) (object) (ulong) value;
                return true;
            }
        }
#if NFM_WORLD
        else if (typeof(T) == typeof(Fixed64))
        {
            // Number → Fixed64 conversion (lossy by design)
            result = (T) (object) (Fixed64) value;
            return true;
        }
#endif
        else if (value is T exact)
        {
            result = exact;
            return true;
        }

        result = default;
        return false;
    }

    private bool TryReadIntegerAs<T>([MaybeNullWhen(false)] out T result)
    {
        long value = ReadAsInt64();

        if (typeof(T) == typeof(double))
        {
            result = (T) (object) (double) value;
            return true;
        }
        else if (typeof(T) == typeof(float))
        {
            result = (T) (object) (float) value;
            return true;
        }
        else if (typeof(T) == typeof(byte))
        {
            if (value is >= byte.MinValue and <= byte.MaxValue)
            {
                result = (T) (object) (byte) value;
                return true;
            }
        }
        else if (typeof(T) == typeof(sbyte))
        {
            if (value is >= sbyte.MinValue and <= sbyte.MaxValue)
            {
                result = (T) (object) (sbyte) value;
                return true;
            }
        }
        else if (typeof(T) == typeof(short))
        {
            if (value is >= short.MinValue and <= short.MaxValue)
            {
                result = (T) (object) (short) value;
                return true;
            }
        }
        else if (typeof(T) == typeof(ushort))
        {
            if (value is >= ushort.MinValue and <= ushort.MaxValue)
            {
                result = (T) (object) (ushort) value;
                return true;
            }
        }
        else if (typeof(T) == typeof(int))
        {
            if (value is >= int.MinValue and <= int.MaxValue)
            {
                result = (T) (object) (int) value;
                return true;
            }
        }
        else if (typeof(T) == typeof(uint))
        {
            if (value is >= uint.MinValue and <= uint.MaxValue)
            {
                result = (T) (object) (uint) value;
                return true;
            }
        }
        else if (typeof(T) == typeof(ulong))
        {
            if (value >= 0)
            {
                result = (T) (object) (ulong) value;
                return true;
            }
        }
#if NFM_WORLD
        else if (typeof(T) == typeof(Fixed64))
        {
            result = (T) (object) (Fixed64) value;
            return true;
        }
#endif
        else if (value is T exact)
        {
            result = exact;
            return true;
        }

        result = default;
        return false;
    }

    private bool TryReadBoolAs<T>([MaybeNullWhen(false)] out T result)
    {
        if (typeof(T) == typeof(bool) || typeof(T) == typeof(object))
        {
            result = (T) (object) ReadAsBool();
            return true;
        }

        result = default;
        return false;
    }

    private bool TryReadStringAs<T>([MaybeNullWhen(false)] out T result)
    {
        if (typeof(T) == typeof(double))
        {
            if (TryParseToDouble(out double exact))
            {
                result = (T) (object) exact;
                return true;
            }
        }
        else if (ReadAsString() is T exact)
        {
            result = exact;
            return true;
        }

        result = default;
        return false;
    }

    private bool TryReadFunctionAs<T>([MaybeNullWhen(false)] out T result)
    {
        var value = Unsafe.As<LuaFunction>(referenceValue!);
        if (value is T exact)
        {
            result = exact;
            return true;
        }

        result = default;
        return false;
    }

    private bool TryReadThreadAs<T>([MaybeNullWhen(false)] out T result)
    {
        var value = Unsafe.As<LuaState>(referenceValue!);
        if (value is T exact)
        {
            result = exact;
            return true;
        }

        result = default;
        return false;
    }

    private bool TryReadLightUserData<T>([MaybeNullWhen(false)] out T result)
    {
        if (referenceValue is T exact)
        {
            result = exact;
            return true;
        }

        result = default;
        return false;
    }

    private bool TryReadUserDataAs<T>([MaybeNullWhen(false)] out T result)
    {
        var value = Unsafe.As<ILuaUserData>(referenceValue!);
        if (value is T exact)
        {
            result = exact;
            return true;
        }

        result = default;
        return false;
    }

    private bool TryReadUserData2As<T>([MaybeNullWhen(false)] out T result)
    {
        if (ReadAsUserData2().Value is T exact)
        {
            result = exact;
            return true;
        }

        result = default;
        return false;
    }

    private bool TryReadTableAs<T>([MaybeNullWhen(false)] out T result)
    {
        var value = Unsafe.As<LuaTable>(referenceValue!);
        if (value is T exact)
        {
            result = exact;
            return true;
        }

        result = default;
        return false;
    }

#if NFM_WORLD
    private bool TryReadFixed64As<T>([MaybeNullWhen(false)] out T result)
    {
        var value = ReadAsFixed64();

        if (typeof(T) == typeof(Fixed64))
        {
            result = (T) (object) value;
            return true;
        }
        else if (typeof(T) == typeof(double))
        {
            result = (T) (object) (double) value;
            return true;
        }
        else if (typeof(T) == typeof(object))
        {
            result = (T) (object) value;
            return true;
        }

        result = default;
        return false;
    }

    private bool TryReadF64Vector3As<T>([MaybeNullWhen(false)] out T result)
    {
        var value = ReadAsF64Vector3();

        if (typeof(T) == typeof(Vector3d))
        {
            result = (T) (object) value;
            return true;
        }
        else if (typeof(T) == typeof(object))
        {
            result = (T) (object) value;
            return true;
        }

        result = default;
        return false;
    }

    private bool TryReadF64AngleAs<T>([MaybeNullWhen(false)] out T result)
    {
        var value = ReadAsF64Angle();

        if (typeof(T) == typeof(f64AngleSingle))
        {
            result = (T) (object) value;
            return true;
        }
        else if (typeof(T) == typeof(object))
        {
            result = (T) (object) value;
            return true;
        }

        result = default;
        return false;
    }

    private bool TryReadF64EulerAs<T>([MaybeNullWhen(false)] out T result)
    {
        var value = ReadAsF64Euler();

        if (typeof(T) == typeof(f64Euler))
        {
            result = (T) (object) value;
            return true;
        }
        else if (typeof(T) == typeof(object))
        {
            result = (T) (object) value;
            return true;
        }

        result = default;
        return false;
    }

#endif

    public bool TryRead<T>([MaybeNullWhen(false)] out T result)
    {
        if (typeof(T) == typeof(LuaValue))
        {
            result = (T) (object) this;
            return true;
        }

        return Type switch
        {
            LuaValueType.Number => TryReadNumberAs(out result),
            LuaValueType.Integer => TryReadIntegerAs(out result),
            LuaValueType.Boolean => TryReadBoolAs(out result),
            LuaValueType.String => TryReadStringAs(out result),
            LuaValueType.Function => TryReadFunctionAs(out result),
            LuaValueType.Thread => TryReadThreadAs(out result),
            LuaValueType.LightUserData => TryReadLightUserData(out result),
            LuaValueType.UserData => TryReadUserDataAs(out result),
            LuaValueType.UserData2 => TryReadUserData2As(out result),
            LuaValueType.Table => TryReadTableAs(out result),
#if NFM_WORLD
            LuaValueType.Fixed64 => TryReadFixed64As(out result),
            LuaValueType.Fixed64Vector3 => TryReadF64Vector3As(out result),
            LuaValueType.Fixed64Angle => TryReadF64AngleAs(out result),
            LuaValueType.Fixed64Euler => TryReadF64EulerAs(out result),
#endif
            _ => ReturnDefault(out result),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ReturnDefault<T>([MaybeNullWhen(false)] out T result)
    {
        result = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReadBool(out bool result)
    {
        if (Type == LuaValueType.Boolean)
        {
            result = ReadAsBool();
            return true;
        }

        result = false;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReadNumber(out double result)
    {
        switch (Type)
        {
            case LuaValueType.Number:
                result = ReadAsDouble();
                return true;

            case LuaValueType.Integer:
                result = ReadAsInt64();
                return true;

            default:
                result = 0;
                return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReadInteger(out long result)
    {
        switch (Type)
        {
            case LuaValueType.Integer:
                result = ReadAsInt64();
                return true;

            case LuaValueType.Number:
                double value = ReadAsDouble();
                if (MathEx.IsInteger(value))
                {
                    result = (long) value;
                    return true;
                }
                goto default;

            default:
                result = 0;
                return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReadTable([MaybeNullWhen(false)] out LuaTable result)
    {
        if (Type == LuaValueType.Table)
        {
            result = Unsafe.As<LuaTable>(referenceValue!);
            return true;
        }

        result = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReadFunction([MaybeNullWhen(false)] out LuaFunction result)
    {
        if (Type == LuaValueType.Function)
        {
            result = Unsafe.As<LuaFunction>(referenceValue!);
            return true;
        }

        result = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReadString([MaybeNullWhen(false)] out string result)
    {
        if (Type == LuaValueType.String)
        {
            result = ReadAsString();
            return true;
        }

        result = null;
        return false;
    }

#if NFM_WORLD
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReadFixed64(out Fixed64 result)
    {
        switch (Type)
        {
            case LuaValueType.Fixed64:
                result = ReadAsFixed64();
                return true;

            // Convert Number → Fixed64 (lossy by design)
            case LuaValueType.Number:
                result = (Fixed64) ReadAsDouble();
                return true;

            // Convert Integer → Fixed64
            case LuaValueType.Integer:
                result = (Fixed64) ReadAsInt64();
                return true;

            default:
                result = default;
                return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReadFixed64Vector3(out Vector3d result)
    {
        if (Type == LuaValueType.Fixed64Vector3)
        {
            result = ReadAsF64Vector3();
            return true;
        }

        result = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReadFixed64Angle(out f64AngleSingle result)
    {
        if (Type == LuaValueType.Fixed64Angle)
        {
            result = ReadAsF64Angle();
            return true;
        }

        result = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReadFixed64Euler(out f64Euler result)
    {
        if (Type == LuaValueType.Fixed64Euler)
        {
            result = ReadAsF64Euler();
            return true;
        }

        result = default;
        return false;
    }

#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReadDouble(out double result)
    {
        switch (Type)
        {
            case LuaValueType.Number:
                result = ReadAsDouble();
                return true;

            case LuaValueType.Integer:
                result = ReadAsInt64();
                return true;

#if NFM_WORLD
            // Fixed64 → double coercion (lossy)
            case LuaValueType.Fixed64:
                result = (double) ReadAsFixed64();
                return true;
#endif

            default:
                return TryParseToDouble(out result);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal string ReadAsString() => Unsafe.As<string>(referenceValue!);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal object ReadAsObject() => referenceValue!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    bool TryParseToDouble(out double result)
    {
        if (Type != LuaValueType.String)
        {
            result = 0;
            return false;
        }

        var span = ReadAsString().AsSpan();
        if (!span.IsEmpty && (span[0] <= ' ' || span[^1] <= ' '))
            span = span.Trim(" \f\n\r\t\v");
        // .NET's parser accepts trailing NULs, Unicode whitespace and named
        // infinities/NaNs. A Lua numeral must end with a hex digit or decimal point.
        if (span.Length == 0 || !(StringHelper.IsDigit(span[^1]) || span[^1] == '.'))
        {
            result = 0;
            return false;
        }

        var numberText = span;
        var sign = 1;
        var first = span[0];
        if (first is '+')
        {
            sign = 1;
            span = span[1..];
        }
        else if (first is '-')
        {
            sign = -1;
            span = span[1..];
        }

        if (span.IsEmpty || !(span[0] is >= '0' and <= '9' or '.'))
        {
            result = 0;
            return false;
        }

        if (span.Length > 2 && span[0] is '0' && span[1] is 'x' or 'X')
        {
            return TryParseHexToDouble(span, sign, out result);
        }

        // Plain decimal numerals of at most 15 digits: the mantissa and 10^scale are both exact
        // doubles, so one division is correctly rounded.
        var digits = 0;
        var mantissa = 0UL;
        var scale = 0;
        var seenDot = false;
        var simple = true;
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (c is >= '0' and <= '9')
            {
                if (++digits > 15)
                {
                    simple = false;
                    break;
                }

                mantissa = mantissa * 10 + (uint)(c - '0');
                if (seenDot)
                {
                    scale++;
                }
            }
            else if (c == '.' && !seenDot)
            {
                seenDot = true;
            }
            else
            {
                simple = false;
                break;
            }
        }

        if (simple && digits > 0)
        {
            var value = (double)mantissa;
            if (scale > 0)
            {
                value /= Pow10[scale];
            }

            result = sign < 0 ? -value : value;
            return true;
        }

        return double.TryParse(
            numberText,
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out result
        );
    }

    static readonly double[] Pow10 =
    [
        1,
        10,
        100,
        1_000,
        10_000,
        100_000,
        1_000_000,
        10_000_000,
        100_000_000,
        1_000_000_000,
        10_000_000_000,
        100_000_000_000,
        1_000_000_000_000,
        10_000_000_000_000,
        100_000_000_000_000,
        1_000_000_000_000_000,
    ];

    private static bool TryParseHexToDouble(ReadOnlySpan<char> span, int sign, out double result)
    {
        // TODO: optimize
        try
        {
            var d = HexConverter.ToDouble(span) * sign;
            result = d;
            return true;
        }
        catch (FormatException)
        {
            result = 0;
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Read<T>()
    {
        return TryRead<T>(out var result) ? result : ThrowInvalidConversion<T>(Type);
    }

    [return: NotNullIfNotNull(nameof(@default))]
    public T? ReadOrDefault<T>(T? @default = default)
    {
        return TryRead<T>(out T? result) ? result : @default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal T UnsafeRead<T>()
    {
        return Type switch
        {
            LuaValueType.Boolean => (T) (object) ReadAsBool(),
            LuaValueType.Number => (T) (object) ReadAsDouble(),
#if NFM_WORLD
            LuaValueType.Fixed64 => (T) (object) ReadAsFixed64(),
            LuaValueType.Fixed64Vector3 => (T) (object) ReadAsF64Vector3(),
            LuaValueType.Fixed64Angle => (T) (object) ReadAsF64Angle(),
            LuaValueType.Fixed64Euler => (T) (object) ReadAsF64Euler(),
#endif
            LuaValueType.String or
                LuaValueType.Thread or
                LuaValueType.Function or
                LuaValueType.Table or
                LuaValueType.LightUserData or
                LuaValueType.UserData => (T) referenceValue!,
            LuaValueType.UserData2 => (T) ReadAsUserData2().Value!, // TODO: this violates nullability
            _ => default!,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ToBoolean()
    {
        return Type switch
        {
            LuaValueType.Boolean => ReadAsBool(),
            LuaValueType.Nil => false,
            _ => true,
        };
    }

    public static LuaValue FromObject<T>(T obj)
    {
        return obj switch
        {
            null => Nil,
            LuaValue luaValue => luaValue,
            bool boolValue => boolValue,
            double doubleValue => doubleValue,
            string stringValue => stringValue,
            LuaFunction luaFunction => luaFunction,
            LuaTable luaTable => luaTable,
            LuaState luaThread => luaThread,
            ILuaUserData userData => FromUserData(userData),
            int intValue => intValue,
            long longValue => longValue,
            uint uintValue => uintValue,
            ulong ulongValue => ulongValue,
            float floatValue => floatValue,
#if NFM_WORLD
            Fixed64 fixed64Value => fixed64Value,
            Vector3d vec3Value => vec3Value,
            f64AngleSingle angleValue => new LuaValue(angleValue),
            f64Euler eulerValue => new LuaValue(eulerValue),
#endif
            _ => NewLightUserData(obj),
        };
    }

    public static LuaValue FromUserData(ILuaUserData? userData)
    {
        return userData is null ? Nil : new(userData);
    }

    public static LuaValue FromUserData(object? userData, LuaTable metatable)
    {
        return userData is null ? Nil : NewUserData(userData, metatable);
    }

    private static LuaValue NewUserData(object? userData, LuaTable metatable)
    {
        UserDataObject value = new()
        {
            Value = userData,
            Metatable = metatable,
        };
        return new LuaValue(LuaValueType.UserData2, value);
    }

    public static LuaValue FromLightUserData(object? userData)
    {
        return userData is null ? Nil : NewLightUserData(userData);
    }

    private static LuaValue NewLightUserData(object? userData)
    {
        return new LuaValue(LuaValueType.LightUserData, userData);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue(bool value) : this(LuaValueType.Boolean, value ? 1.0 : 0.0, null)
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue(int value) : this((long) value)
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue(double value) : this(LuaValueType.Number, value, null)
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue(string value) : this(LuaValueType.String, value)
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue(LuaFunction value) : this(LuaValueType.Function, value)
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue(LuaTable value) : this(LuaValueType.Table, value)
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue(LuaState value) : this(LuaValueType.Thread, value)
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue(ILuaUserData value) : this(LuaValueType.UserData, value)
    {
    }

#if NFM_WORLD
    // TODO: expose ValueUnion and move these constructors to dedicated project

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue(Fixed64 value)
    {
        Type = LuaValueType.Fixed64;
        referenceValue = null;
        valueUnion = ValueUnion.Create(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue(Vector3d value)
    {
        Type = LuaValueType.Fixed64Vector3;
        referenceValue = null;
        valueUnion = ValueUnion.Create(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue(f64AngleSingle value)
    {
        Type = LuaValueType.Fixed64Angle;
        referenceValue = null;
        valueUnion = ValueUnion.Create(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue(f64Euler value)
    {
        Type = LuaValueType.Fixed64Euler;
        referenceValue = null;
        valueUnion = ValueUnion.Create(value);
    }

#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue(long value) : this(LuaValueType.Integer, value, null)
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(int value)
    {
        return new((long) value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(long value)
    {
        return new(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(bool value)
    {
        return new(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(double value)
    {
        return new(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(string? value)
    {
        return value != null ? new(value) : Nil;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(bool? value)
    {
        return value != null ? new(value.Value) : Nil;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(double? value)
    {
        return value != null ? new(value.Value) : Nil;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(LuaTable? value)
    {
        return value != null ? new(value) : Nil;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(LuaFunction? value)
    {
        return value != null ? new(value) : Nil;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(LuaState? value)
    {
        return value != null ? new(value) : Nil;
    }

#if NFM_WORLD
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(Fixed64 value)
    {
        return new(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(Vector3d value)
    {
        return new(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(Fixed64? value)
    {
        return value != null ? new(value.Value) : Nil;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(Vector3d? value)
    {
        return value != null ? new(value.Value) : Nil;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(f64AngleSingle value)
    {
        return new(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(f64Euler value)
    {
        return new(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(f64AngleSingle? value)
    {
        return value != null ? new(value.Value) : Nil;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator LuaValue(f64Euler? value)
    {
        return value != null ? new(value.Value) : Nil;
    }

#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int GetHashCode()
    {
        return Type switch
        {
            LuaValueType.Nil => 0,
            LuaValueType.Boolean => ReadAsDouble().GetHashCode(),
            // An Integer hashes as its double value because t[1] and t[1.0] are the same key.
            LuaValueType.Number or LuaValueType.Integer => HashNumber(ReadAsNumber()),
#if NFM_WORLD
            LuaValueType.Fixed64 => ReadAsFixed64().GetHashCode(),
            LuaValueType.Fixed64Vector3 => ReadAsF64Vector3().GetHashCode(),
            LuaValueType.Fixed64Angle => ReadAsF64Angle().GetHashCode(),
            LuaValueType.Fixed64Euler => ReadAsF64Euler().GetHashCode(),
#endif
            LuaValueType.String => ReadAsString().GetHashCode(),
            // Identity, like equality: a userdata type may override GetHashCode.
            _ => RuntimeHelpers.GetHashCode(referenceValue!),
        };

        static int HashNumber(double value)
        {
            // Double's own hash leaves the low bits constant for many integer keys, and those
            // are the bits that select a bucket.
            var hash = (uint) value.GetHashCode() * 0x9E3779B1u;
            return (int) (hash ^ (hash >> 15));
        }
    }

    private bool SameTypeEquals(in LuaValue other)
    {
        Debug.Assert(Type == other.Type);
        return Type switch
        {
            LuaValueType.Boolean or LuaValueType.Number => other.ReadAsDouble() == ReadAsDouble(),
            LuaValueType.Integer => other.ReadAsInt64() == ReadAsInt64(),
#if NFM_WORLD
            LuaValueType.Fixed64 => other.ReadAsFixed64() == ReadAsFixed64(),
            LuaValueType.Fixed64Vector3 => other.ReadAsF64Vector3() == ReadAsF64Vector3(),
            LuaValueType.Fixed64Angle => other.ReadAsF64Angle() == ReadAsF64Angle(),
            LuaValueType.Fixed64Euler => other.ReadAsF64Euler() == ReadAsF64Euler(),
#endif
            LuaValueType.String => other.ReadAsString() == ReadAsString(),
            _ => other.referenceValue == referenceValue,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool NumberEquals(in LuaValue other)
    {
        // Cross-type numeric equality: Integer(1) == Number(1.0).
        if (Type is LuaValueType.Integer or LuaValueType.Number &&
            other.Type is LuaValueType.Integer or LuaValueType.Number)
        {
            double left = ReadAsNumber();
            double right = other.ReadAsNumber();
            return left == right;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(in LuaValue other)
    {
        if (other.Type == Type)
        {
            return Type == LuaValueType.Nil || SameTypeEquals(other);
        }
        return NumberEquals(other);
    }

    bool IEquatable<LuaValue>.Equals(LuaValue other) => Equals(other);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EqualsForDict(in LuaValue other)
    {
        if (other.Type == Type)
        {
            // TODO: handle nil?
            return SameTypeEquals(other);
        }
        return NumberEquals(other);
    }

    public override bool Equals(object? obj)
    {
        return obj is LuaValue value1 && Equals(value1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(in LuaValue a, in LuaValue b)
    {
        return a.Equals(b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(in LuaValue a, in LuaValue b)
    {
        return !a.Equals(b);
    }

    public override string ToString() => ToString(null, CultureInfo.InvariantCulture);

    public string ToString(string? format, IFormatProvider? formatProvider)
    {
        return Type switch
        {
            LuaValueType.Nil => "nil",
            LuaValueType.Boolean => ReadAsBool() ? "true" : "false",
            LuaValueType.String => ReadAsString(),
            LuaValueType.Number => ReadAsDouble().ToString(format, formatProvider),
            LuaValueType.Integer => ReadAsInt64().ToString(format, formatProvider),
#if NFM_WORLD
            LuaValueType.Fixed64 => ReadAsFixed64().ToString(),
            LuaValueType.Fixed64Vector3 => ReadAsF64Vector3().ToString(),
            LuaValueType.Fixed64Angle => ReadAsF64Angle().ToString(),
            LuaValueType.Fixed64Euler => ReadAsF64Euler().ToString(),
#endif
            LuaValueType.Function => $"function: {referenceValue!.GetHashCode()}",
            LuaValueType.Thread => $"thread: {referenceValue!.GetHashCode()}",
            LuaValueType.Table => $"table: {referenceValue!.GetHashCode()}",
            LuaValueType.LightUserData or LuaValueType.UserData => $"userdata: {referenceValue!.GetHashCode()}",
            LuaValueType.UserData2 => $"userdata: {ReadAsUserData2().Value!.GetHashCode()}",
            _ => "",
        };
    }

    /// <summary>The text Lua itself produces for this value, honoring the platform's number format.</summary>
    internal string ToLuaString(LuaNumberFormat format) =>
        Type == LuaValueType.Number ? NumberFormatter.Format(ReadAsDouble(), format) : ToString();

    public string TypeToString()
    {
        return ToString(Type);
    }

    public static string ToString(LuaValueType type)
    {
        return type switch
        {
            LuaValueType.Nil => "nil",
            LuaValueType.Boolean => "boolean",
            LuaValueType.String => "string",
            LuaValueType.Number => "number",
            LuaValueType.Integer => "number",
#if NFM_WORLD
            LuaValueType.Fixed64 => "fixed64",
            LuaValueType.Fixed64Vector3 => "fixed64vector3",
            LuaValueType.Fixed64Angle => "f64angle",
            LuaValueType.Fixed64Euler => "f64euler",
#endif
            LuaValueType.Function => "function",
            LuaValueType.Thread => "thread",
            LuaValueType.Table => "table",
            LuaValueType.LightUserData => "light userdata",
            LuaValueType.UserData => "userdata",
            LuaValueType.UserData2 => "userdata",
            _ => "",
        };
    }

    public static bool TryGetLuaValueType(Type type, out LuaValueType result)
    {
        if (
            type == typeof(double)
            || type == typeof(float)
            || type == typeof(byte)
            || type == typeof(sbyte)
            || type == typeof(short)
            || type == typeof(ushort)
            || type == typeof(int)
            || type == typeof(long)
            || type == typeof(uint)
            || type == typeof(ulong)
        )
        {
            result = LuaValueType.Number;
            return true;
        }
        else if (type == typeof(bool))
        {
            result = LuaValueType.Boolean;
            return true;
        }
        else if (type == typeof(string))
        {
            result = LuaValueType.String;
            return true;
        }
#if NFM_WORLD
        else if (type == typeof(Fixed64))
        {
            result = LuaValueType.Fixed64;
            return true;
        }
        else if (type == typeof(Vector3d))
        {
            result = LuaValueType.Fixed64Vector3;
            return true;
        }
        else if (type == typeof(f64AngleSingle))
        {
            result = LuaValueType.Fixed64Angle;
            return true;
        }
        else if (type == typeof(f64Euler))
        {
            result = LuaValueType.Fixed64Euler;
            return true;
        }
#endif
        else if (type.IsAssignableTo(typeof(LuaFunction)))
        {
            result = LuaValueType.Function;
            return true;
        }
        else if (type == typeof(LuaTable))
        {
            result = LuaValueType.Table;
            return true;
        }
        else if (type == typeof(LuaState))
        {
            result = LuaValueType.Thread;
            return true;
        }
        else if (type.IsAssignableTo(typeof(ILuaUserData)))
        {
            result = LuaValueType.UserData;
            return true;
        }

        result = default;
        return false;
    }

    internal ValueTask<int> CallToStringAsync(
        LuaFunctionExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (this.TryGetMetamethod(context.GlobalState, MetamethodKeys.ToString, out var metamethod))
        {
            return CallMetamethodAsync(context.State, metamethod, this, cancellationToken);
        }
        else
        {
            context.State.Stack.Push(ToLuaString(context.State.Platform.NumberFormat));
            return new(1);
        }

        [AsyncMethodBuilder(typeof(LightAsyncValueTaskMethodBuilder<>))]
        static async ValueTask<int> CallMetamethodAsync(
            LuaState state,
            LuaValue metamethod,
            LuaValue value,
            CancellationToken cancellationToken
        )
        {
            var stack = state.Stack;
            var top = stack.Count;
            state.NonYieldableCallCount++;
            try
            {
                stack.Push(metamethod);
                stack.Push(value);
                var count = await LuaVirtualMachine.Call(state, top, top, cancellationToken);
                var result = count > 0 ? stack.Get(top) : Nil;
                stack.SetTop(top + 1);
                // Lua 5.2 converts a numeric __tostring result to text.
                stack.FastGet(top) =
                    result.Type is LuaValueType.Number or LuaValueType.Integer
                        ? new LuaValue(result.ToLuaString(state.Platform.NumberFormat))
                        : result;
                return 1;
            }
            catch
            {
                stack.PopUntil(top);
                throw;
            }
            finally
            {
                state.NonYieldableCallCount--;
            }
        }
    }

    [DoesNotReturn]
    static T ThrowInvalidConversion<T>(LuaValueType type)
    {
        throw new InvalidOperationException(
            $"Cannot convert LuaValueType.{type} to {typeof(T).FullName}."
        );
    }
}
