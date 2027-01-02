using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Lua.Internal;

/// <summary>A table with only a string-keyed hash part -- no array, no generic dictionary. The
/// pure prop-bag shape (e.g. Sx style tables).</summary>
sealed class LuaStringTableStorage : LuaTableStorage
{
    internal LuaStringDictionary strings;

    public LuaStringTableStorage(int capacity)
        : base(new(0))
    {
        strings = new LuaStringDictionary(capacity);
    }

    LuaStringTableStorage(LuaStringDictionary strings)
        : base(new(0))
    {
        this.strings = strings;
    }

    public override LuaTableStorageKind Kind => LuaTableStorageKind.String;
    public override int RawArrayLength => 0;

    public override bool TryGetValue(in LuaValue key, out LuaValue value)
    {
        if (key.TryReadString(out var keyString))
        {
            if (strings.TryGetValue(keyString, out var result))
            {
                value = result;
                return true;
            }
        }

        value = default;
        return false;
    }

    public override ref LuaValue FindValue(in LuaValue key)
    {
        if (key.TryReadString(out var keyString))
        {
            return ref strings.FindValue(keyString, out _);
        }

        return ref Unsafe.NullRef<LuaValue>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override ref LuaValue FindString(string key, uint hash, ref int slot) =>
        ref strings.FindValue(key, hash, ref slot);

    public override void SetValue(in LuaValue key, in LuaValue value)
    {
        Debug.Assert(key.Type == LuaValueType.String);
        
        strings.Insert(key.ReadAsString(), value);
    }

    public override void SetArrayValue(int index, in LuaValue value) => throw new UnreachableException();

    public override Span<LuaValue> ArraySpan => Span<LuaValue>.Empty;

    public override Memory<LuaValue> ArrayMemory => Memory<LuaValue>.Empty;

    public override void EnsureArrayCapacityInPlace(int newCapacity) => throw new UnreachableException();

    public override bool HoldsKey(in LuaValue key) =>
        key.Type is LuaValueType.String && strings.FindSlot(key.ReadAsString()) >= 0;

    public override int HashMapLiveCount => strings.LiveCount;

    public override bool SlotHasKey(int slot, LuaValue key) => key.Type == LuaValueType.String && strings.SlotHasKey(slot, key.ReadAsString());

    /// <summary>String part only, and no array part to walk first: nil starts at the first entry, a
    /// string key resumes just past itself, and anything else is not a key this kind can hold. Every
    /// entry this can return lives in a hash slot, so <paramref name="slot"/> always names it.</summary>
    public override bool TryGetNext(in LuaValue key, out KeyValuePair<LuaValue, LuaValue> pair, out int slot)
    {
        if (key.Type is LuaValueType.Nil)
        {
            return strings.TryGetFirstFrom(0, out pair, out slot);
        }

        if (key.Type != LuaValueType.String)
        {
            pair = default;
            slot = -1;
            return false;
        }

        var keySlot = strings.FindSlot(key.ReadAsString());
        if (keySlot < 0)
        {
            pair = default;
            slot = -1;
            return false;
        }

        return strings.TryGetFirstFrom(keySlot + 1, out pair, out slot);
    }

    /// <summary><paramref name="slot"/> holds the control key itself (the caller validated it with
    /// <see cref="SlotHasKey"/>), so the walk resumes at the entry after it.</summary>
    public override bool TryGetNextFromSlot(int slot, out KeyValuePair<LuaValue, LuaValue> pair, out int nextSlot)
        => strings.TryGetFirstFrom(slot + 1, out pair, out nextSlot);

    public override void Clear() => strings.Clear();

    public override LuaTableStorage Clone() => new LuaStringTableStorage(strings.Clone());

    public override void CopyHashEntriesTo(List<KeyValuePair<LuaValue, LuaValue>> destination) =>
        strings.CopyAllEntriesTo(destination);

    public override int Version => strings.Version;

    /// <summary>No array part, so <paramref name="index"/> is already the string part's own cursor.</summary>
    public override bool MoveNext(int expectedVersion, ref int index, out KeyValuePair<LuaValue, LuaValue> current) =>
        LuaStringDictionary.MoveNext(ref strings, expectedVersion, ref index, out current);

    /// <summary>Hands over this instance's string dictionary by value (a reference-array move, no
    /// copy) for a promotion that discards this instance.</summary>
    internal LuaStringDictionary TakeStrings() => strings;
}
