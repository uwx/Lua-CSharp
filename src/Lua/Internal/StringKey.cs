using System.Runtime.CompilerServices;

namespace Lua.Internal;

/// <summary>
/// A string key that is looked up repeatedly from one place (a constant of a prototype, the name of
/// a metamethod), with its hash computed once instead of on every lookup.
/// </summary>
struct StringKey
{
    /// <summary>Null for a constant that is not a string.</summary>
    public readonly string? Value;
    public readonly uint Hash;

    /// <summary>
    /// Entry slot the last successful lookup ended in. Only a hint: a lookup checks the key stored
    /// there before using it. Prototypes can be shared between threads, so it may change at any time.
    /// </summary>
    public int Slot;

    public StringKey(string value)
    {
        Value = value;
        Hash = LuaStringDictionary.ComputeHash(value);
    }

    public static StringKey[] FromConstants(ReadOnlySpan<LuaValue> constants)
    {
        if (constants.IsEmpty)
        {
            return [];
        }

        var keys = new StringKey[constants.Length];
        for (var i = 0; i < keys.Length; i++)
        {
            if (constants[i].TryReadString(out var value))
            {
                keys[i] = new(value);
            }
        }

        return keys;
    }
}
