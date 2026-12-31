using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Lua.Internal;

/// <summary>
/// Stateless shared singleton for a table with no array/dictionary capacity hints. Bootstrap-only:
/// the moment any write happens, <see cref="LuaTable"/> promotes away from this instance to a
/// concrete kind. Never mutated -- there is nothing to mutate.
/// </summary>
sealed class LuaEmptyTableStorage : LuaTableStorage
{
    public static readonly LuaEmptyTableStorage Instance = new();

    LuaEmptyTableStorage()
        : base(new(0)) { }

    public override LuaTableStorageKind Kind => LuaTableStorageKind.Empty;
    public override int RawArrayLength => 0;

    public override bool TryGetValue(in LuaValue key, out LuaValue value)
    {
        value = default;
        return false;
    }

    public override ref LuaValue FindValue(in LuaValue key) => ref Unsafe.NullRef<LuaValue>();

    public override ref LuaValue FindString(string key, uint hash, ref int slot) =>
        ref Unsafe.NullRef<LuaValue>();

    public override void SetValue(in LuaValue key, in LuaValue value) => throw new UnreachableException();

    public override void SetArrayValue(int index, in LuaValue value) => throw new UnreachableException();

    public override Span<LuaValue> ArraySpan => Span<LuaValue>.Empty;

    public override Memory<LuaValue> ArrayMemory => Memory<LuaValue>.Empty;

    public override void EnsureArrayCapacityInPlace(int newCapacity) => throw new UnreachableException();
    public override bool HoldsKey(in LuaValue key) => false;

    public override int HashMapLiveCount => 0;

    public override bool SlotHasKey(int slot, LuaValue key) => false;
    
    public override bool TryGetNext(in LuaValue key, out KeyValuePair<LuaValue, LuaValue> pair, out int slot)
    {
        pair = default;
        slot = -1;
        return false;
    }

    public override bool TryGetNextFromSlot(int slot, out KeyValuePair<LuaValue, LuaValue> pair, out int nextSlot)
    {
        pair = default;
        nextSlot = -1;
        return false;
    }

    public override void Clear() { }

    public override LuaTableStorage Clone() => this;

    public override void CopyHashEntriesTo(List<KeyValuePair<LuaValue, LuaValue>> destination) { }

    public override int Version => 0;

    public override bool MoveNext(int expectedVersion, ref int index, out KeyValuePair<LuaValue, LuaValue> current)
    {
        current = default;
        return false;
    }
}
