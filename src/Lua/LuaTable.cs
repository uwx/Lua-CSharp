using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Lua.Internal;

namespace Lua;

public sealed class LuaTable : IEnumerable<KeyValuePair<LuaValue, LuaValue>>
{
    public LuaTable()
        : this(0, 0) { }

    public LuaTable(int arrayCapacity, int dictionaryCapacity)
    {
        storage = CreateInitialStorage(arrayCapacity, dictionaryCapacity);
        LuaTableDiagnostics.RecordTableCreated();
    }

    /// <summary>
    /// Used only by <see cref="CloneTemplate"/>: takes an already-built storage directly (a clone of
    /// a template's storage) without going through the public constructor, so a clone does not
    /// double-count against <see cref="LuaTableDiagnostics.RecordTableCreated"/> (the pre-split
    /// version of this class went through the public constructor for clones too, which double-counted
    /// them -- this fixes that as a side effect of the split).
    /// </summary>
    LuaTable(LuaTableStorage storage)
    {
        this.storage = storage;
    }

    LuaTableStorage storage;
    LuaTable? metatable;

    // Callers can retain a Span or Memory over the array part, so Freeze has to detach it.
    bool hasWritableArrayReferences;

    /// <summary>Test-only introspection hook for the storage-split promotion graph (see
    /// <c>LuaTableStorageTests</c>). Never used by production code -- everything else dispatches
    /// through <see cref="LuaTableStorage"/> without inspecting <see cref="LuaTableStorageKind"/>
    /// from the outside.</summary>
    internal LuaTableStorageKind DebugStorageKind => storage.Kind;

    /// <summary>Test-only: hash entries in use, deleted ones that were not reclaimed yet included.</summary>
    internal int DebugHashEntryCount => storage switch
    {
        LuaStringTableStorage s => s.strings.Count,
        LuaStringAndArrayTableStorage s => s.strings.Count,
        LuaValueTableStorage s => s.HashEntryCount,
        _ => 0,
    };

    internal const int MaxArraySize = 1 << 24;
    const int MaxDistance = 1 << 12;

    /// <summary>
    /// Picks the narrowest concrete <see cref="LuaTableStorage"/> a fresh table's constructor hints
    /// imply. See the storage-split plan's "Table constructors already know their exact shape"
    /// section: the compiler back-patches <c>NewTable</c>'s array/hash counts from a literal's exact
    /// field counts, so routing directly by count here (no compiler changes) gets template literals
    /// straight to their final shape with no promotion.
    /// </summary>
    static LuaTableStorage CreateInitialStorage(int arrayCapacity, int dictionaryCapacity)
    {
        if (arrayCapacity <= 0 && dictionaryCapacity <= 0)
        {
            return LuaEmptyTableStorage.Instance;
        }

        if (dictionaryCapacity <= 0)
        {
            return arrayCapacity <= LuaSmallArrayTableStorage.Capacity
                ? new LuaSmallArrayTableStorage()
                : new LuaArrayTableStorage(arrayCapacity);
        }

        if (arrayCapacity <= 0)
        {
            return new LuaStringTableStorage(dictionaryCapacity);
        }

        return new LuaStringAndArrayTableStorage(arrayCapacity, dictionaryCapacity);
    }

    public LuaValue this[in LuaValue key]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if (key.Type is LuaValueType.Nil)
            {
                ThrowIndexIsNil();
            }

            return storage.TryGetValue(key, out var value) ? value : LuaValue.Nil;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            ThrowIfReadOnly();
            if (key.Type is LuaValueType.String)
            {
                storage = PromoteForStringWrite(storage);
                storage.SetValue(key, value);
                return;
            }

            if (key.Type is LuaValueType.Nil)
            {
                ThrowIndexIsNil();
            }

            if (key.TryReadNumber(out var d))
            {
                if (double.IsNaN(d))
                {
                    ThrowIndexIsNaN();
                }

                if (MathEx.IsInteger(d) && d <= int.MaxValue)
                {
                    var index = (int)d;
                    var capacity = storage.RawArrayLength;
                    var distance = index - capacity;

                    if (
                        distance <= MaxDistance
                        && 0 < index
                        && index < MaxArraySize
                        && index <= Math.Max(capacity * 2, 8)
                    )
                    {
                        storage = PromoteForArrayCapability(storage, index);
                        // The write grows the array part itself, so this stays one virtual
                        // dispatch rather than two.
                        storage.SetArrayValue(index, value);
                        return;
                    }
                }
            }

            // Only the generic kind can hold such a key, so there is nothing to delete elsewhere.
            if (value.Type is LuaValueType.Nil && storage.Kind != LuaTableStorageKind.Value)
            {
                return;
            }

            storage = PromoteForGenericWrite(storage);
            storage.SetValue(key, value);
        }
    }

    /// <summary>
    /// Promotes <paramref name="storage"/> so it can accept a write of a string key.
    /// Empty/SmallArray/Array all promote to a fast-string-part kind;
    /// String/StringAndArray already have one; Value is left as-is (it is handled specially by the
    /// caller, since it has no fast string part at all).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static LuaTableStorage PromoteForStringWrite(LuaTableStorage storage)
    {
        return storage.Kind switch
        {
            LuaTableStorageKind.Empty => new LuaStringTableStorage(0),
            LuaTableStorageKind.SmallArray => LuaStringAndArrayTableStorage.FromSmallArray(
                (LuaSmallArrayTableStorage)storage
            ),
            LuaTableStorageKind.Array => LuaStringAndArrayTableStorage.FromArray((LuaArrayTableStorage)storage),
            _ => storage,
        };
    }

    /// <summary>
    /// Promotes <paramref name="storage"/> so it has an array part able to reach
    /// <paramref name="minCapacity"/>, without growing it there yet: the caller then grows it itself,
    /// via <see cref="LuaTableStorage.SetArrayValue"/> (the indexer's array branch) or
    /// <see cref="LuaTableStorage.EnsureArrayCapacityInPlace"/> (<see cref="EnsureArrayCapacity"/>).
    /// Used by both.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static LuaTableStorage PromoteForArrayCapability(LuaTableStorage storage, int minCapacity)
    {
        return storage.Kind switch
        {
            LuaTableStorageKind.Empty => minCapacity <= LuaSmallArrayTableStorage.Capacity
                ? new LuaSmallArrayTableStorage()
                : LuaArrayTableStorage.FromEmpty(minCapacity),
            LuaTableStorageKind.SmallArray => minCapacity > LuaSmallArrayTableStorage.Capacity
                ? LuaArrayTableStorage.FromSmallArray((LuaSmallArrayTableStorage)storage, minCapacity)
                : storage,
            LuaTableStorageKind.String => LuaStringAndArrayTableStorage.FromString(
                (LuaStringTableStorage)storage,
                minCapacity
            ),
            _ => storage,
        };
    }

    /// <summary>Promotes <paramref name="storage"/> to the terminal <see cref="LuaValueTableStorage"/>,
    /// migrating whatever it already held. A no-op if it is already that kind.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static LuaTableStorage PromoteForGenericWrite(LuaTableStorage storage)
    {
        return storage.Kind switch
        {
            LuaTableStorageKind.Empty => new LuaValueTableStorage(0, 0),
            LuaTableStorageKind.SmallArray => LuaValueTableStorage.FromSmallArray((LuaSmallArrayTableStorage)storage),
            LuaTableStorageKind.Array => LuaValueTableStorage.FromArray((LuaArrayTableStorage)storage),
            LuaTableStorageKind.String => LuaValueTableStorage.FromString((LuaStringTableStorage)storage),
            LuaTableStorageKind.StringAndArray => LuaValueTableStorage.FromStringAndArray(
                (LuaStringAndArrayTableStorage)storage
            ),
            _ => storage,
        };
    }

    public int HashMapCount => storage.HashMapLiveCount;

    public int ArrayLength
    {
        get
        {
            var a = storage.ArraySpan;
            var len = a.Length;
            if (len == 0)
            {
                return 0;
            }

            // Fast path: the array part is filled up to its size (last slot non-nil),
            // so its size is a valid border. This is the common case for arrays built
            // by append (`t[#t + 1] = ...`) or dense indexing (`t[i] = ...`), and makes
            // `#` O(1) instead of the previous O(n) linear scan.
            if (a[len - 1].Type is not LuaValueType.Nil)
            {
                return len;
            }

            // No element at key 1 (first slot nil) -> border is 0.
            if (a[0].Type is LuaValueType.Nil)
            {
                return 0;
            }

            // Otherwise binary-search for the largest n in [1..len] with a[n-1] non-nil
            // (the array border). O(log n); for a dense prefix this is exactly the old
            // "first nil" boundary, and for holey arrays it yields a valid Lua border.
            var lo = 1;
            var hi = len;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) >> 1;
                if (a[mid - 1].Type is not LuaValueType.Nil)
                {
                    lo = mid;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            return lo;
        }
    }

    public LuaTable? Metatable
    {
        get => metatable;
        set
        {
            ThrowIfReadOnly();
            metatable = value;
        }
    }

    /// <summary>Whether this table's entries and metatable can no longer be changed.</summary>
    public bool IsReadOnly { get; private set; }

    /// <summary>
    /// Permanently prevents changes to this table's entries and metatable.
    /// Referenced tables and userdata are not frozen.
    /// </summary>
    public void Freeze()
    {
        if (hasWritableArrayReferences)
        {
            // Detach writable views obtained before freezing.
            storage = storage.Clone();
            hasWritableArrayReferences = false;
        }

        IsReadOnly = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(in LuaValue key, out LuaValue value)
    {
        if (key.Type is LuaValueType.Nil)
        {
            value = default;
            return false;
        }

        return storage.TryGetValue(key, out value) && value.Type is not LuaValueType.Nil;
    }

    /// <summary>The value stored for a constant or metamethod name, or a null reference.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref LuaValue FindString(string key, uint hash, ref int slot) =>
        ref storage.FindString(key, hash, ref slot);

    internal bool TryGetValue(in StringKey key, out LuaValue value)
    {
        var slot = -1;
        ref var found = ref storage.FindString(key.Value!, key.Hash, ref slot);
        if (Unsafe.IsNullRef(ref found) || found.Type is LuaValueType.Nil)
        {
            value = default;
            return false;
        }

        value = found;
        return true;
    }

    /// <summary>The value stored for <paramref name="key"/>, possibly nil, or a null reference.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref readonly LuaValue FindValue(in LuaValue key) => ref storage.FindValue(key);

    /// <summary>
    /// <see cref="FindValue"/> for a key that is likely an array index. Larger when inlined, so it is
    /// only for where such keys occur.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref readonly LuaValue FindIndexed(in LuaValue key)
    {
        if (key.Type is not LuaValueType.String)
        {
            ref var slot = ref FindArraySlot(key, out _);
            if (!Unsafe.IsNullRef(ref slot))
            {
                return ref slot;
            }
        }

        return ref storage.FindValue(key);
    }

    /// <summary>
    /// The array part's slot for <paramref name="key"/>, possibly holding nil, or a null reference when
    /// it has none. <paramref name="isLast"/> is true for the slot at the end of a heap array.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    ref LuaValue FindArraySlot(in LuaValue key, out bool isLast)
    {
        var storage = this.storage;
        var array = storage.HeapArray;
        if (LuaTableArrayPart.TryGetIndex(key, array.Length, out var index))
        {
            isLast = index == array.Length;
            return ref MemoryMarshalEx.UnsafeElementAt(array, index - 1);
        }

        isLast = false;
        return ref storage is LuaSmallArrayTableStorage small
            ? ref small.FindValue(key)
            : ref Unsafe.NullRef<LuaValue>();
    }

    /// <summary>
    /// Writes <paramref name="value"/> to a new array index beyond the array part, within the range
    /// the indexer would grow the array part for. The caller must have checked that the table has no
    /// metatable, so no <c>__newindex</c> applies.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TrySetNewArrayValue(in LuaValue key, in LuaValue value)
    {
        int index;
        if (key.Type is LuaValueType.Integer)
        {
            var integer = key.ReadAsInt64();
            index = (int)integer;
            if (index != integer)
            {
                return false;
            }
        }
        else if (key.Type is LuaValueType.Number)
        {
            var number = key.ReadAsDouble();
            index = (int)number;
            if (index != number)
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        var capacity = storage.RawArrayLength;
        var distance = index - capacity;
        if (
            distance <= MaxDistance
            && 0 < index
            && index < MaxArraySize
            && index <= Math.Max(capacity * 2, 8)
        )
        {
            ThrowIfReadOnly();
            if (
                storage.Kind
                is LuaTableStorageKind.Empty
                    or LuaTableStorageKind.SmallArray
                    or LuaTableStorageKind.String
            )
            {
                storage = PromoteForArrayCapability(storage, index);
            }

            storage.SetArrayValue(index, value);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Assigns to a slot the array part already has, unless that could call <c>__newindex</c>. False
    /// means nothing was written and the assignment has to go the ordinary way.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TrySetArraySlot(in LuaValue key, in LuaValue value)
    {
        if (key.Type is LuaValueType.String)
        {
            return false;
        }

        ref var slot = ref FindArraySlot(key, out var isLast);

        // Filling the last slot has to absorb successors from the hash part, see EnsureArrayCapacity.
        if (
            Unsafe.IsNullRef(ref slot)
            || slot.Type is LuaValueType.Nil && (metatable != null || isLast)
        )
        {
            return false;
        }

        ThrowIfReadOnly();
        slot = value;
        return true;
    }

    /// <summary>
    /// <see cref="FindString"/> on a table about to be written. Like <see cref="FindValueForWrite"/>,
    /// the write itself goes through <see cref="SetExistingValue"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref LuaValue FindStringForWrite(string key, uint hash, ref int slot)
    {
        ThrowIfReadOnly();
        return ref storage.FindString(key, hash, ref slot);
    }

    // Callers use SetExistingValue so nil writes release the key.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref LuaValue FindValueForWrite(in LuaValue key)
    {
        ThrowIfReadOnly();
        if (key.Type is LuaValueType.Nil)
        {
            ThrowIndexIsNil();
        }

        return ref storage.FindValue(key);
    }

    public bool ContainsKey(in LuaValue key)
    {
        return TryGetValue(key, out _);
    }

    /// <summary>Overwrites the live entry <see cref="FindValueForWrite"/> returned for <paramref name="key"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetExistingValue(in LuaValue key, ref LuaValue existing, in LuaValue value)
    {
        if (value.Type is LuaValueType.Nil)
        {
            this[key] = value;
            return;
        }

        existing = value;
    }

    /// <summary><paramref name="index"/> is a 1-origin Lua array index.</summary>
    public LuaValue RemoveAt(int index)
    {
        ThrowIfReadOnly();
        var array = storage.ArraySpan;
        var value = array[index - 1];
        array[index..].CopyTo(array[(index - 1)..]);
        array[^1] = default;
        return value;
    }

    /// <summary><paramref name="index"/> is a 1-origin Lua array index, at most one past the end.</summary>
    public void Insert(int index, in LuaValue value)
    {
        ThrowIfReadOnly();
        var length = ArrayLength;
        if (index <= 0 || index > length + 1 || !TryInsertWithinArray(index, length, value))
        {
            throw new IndexOutOfRangeException();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal LuaValue GetIntegerValue(int index)
    {
        var array = storage.ArraySpan;
        return (uint)(index - 1) < (uint)array.Length ? array[index - 1] : this[index];
    }

    internal void CopyIntegerValues(long start, Span<LuaValue> destination)
    {
        var array = storage.ArraySpan;
        if (start > 0 && start <= array.Length && destination.Length <= array.Length - start + 1)
        {
            MemoryMarshalEx.CopyValues(array.Slice((int)start - 1, destination.Length), destination);
            return;
        }

        for (var i = 0; i < destination.Length; i++)
        {
            destination[i] = this[start + i];
        }
    }

    internal void SwapIntegerValues(int i, int j)
    {
        ThrowIfReadOnly();
        var array = storage.ArraySpan;
        if ((uint)(i - 1) < (uint)array.Length && (uint)(j - 1) < (uint)array.Length)
        {
            (array[i - 1], array[j - 1]) = (array[j - 1], array[i - 1]);
        }
        else
        {
            (this[i], this[j]) = (this[j], this[i]);
        }
    }

    // Table-library moves stop at the Lua length, which may differ from both
    // ArrayLength and capacity.
    internal bool TryInsertWithinArray(int index, int length, in LuaValue value)
    {
        var capacity = storage.RawArrayLength;
        if (index < 1 || length < 0 || length > capacity || length >= MaxArraySize)
        {
            return false;
        }

        ThrowIfReadOnly();
        if (length + 1 >= capacity)
        {
            EnsureArrayCapacity(length + 1);
        }

        var array = storage.ArraySpan;
        MemoryMarshalEx.MoveValues(array, index - 1, index, length - index + 1);
        array[index - 1] = value;
        return true;
    }

    internal bool TryRemoveWithinArray(int index, int length, out LuaValue value)
    {
        var array = storage.ArraySpan;
        if (length > array.Length)
        {
            value = default;
            return false;
        }

        ThrowIfReadOnly();
        value = array[index - 1];
        MemoryMarshalEx.MoveValues(array, index, index - 1, length - index);
        array[length - 1] = default;
        return true;
    }

    internal void SetArrayValues(int start, ReadOnlySpan<LuaValue> values)
    {
        ThrowIfReadOnly();
        if (values.IsEmpty)
        {
            return;
        }

        EnsureArrayCapacity(start + values.Length);
        MemoryMarshalEx.CopyValues(values, storage.ArraySpan[start..]);
    }

    /// <summary>
    /// Lua `next` semantics. Iteration order is the array part, then whatever hash part(s) the storage
    /// has. The whole walk -- array scan, string part and generic part alike -- belongs to the storage
    /// (see <see cref="LuaTableStorage.TryGetNext"/>): it is the only thing that knows how its own
    /// array is kept, and this is an interface dispatch either way.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetNext(in LuaValue key, out KeyValuePair<LuaValue, LuaValue> pair)
    {
        return storage.TryGetNext(key, out pair, out _);
    }

    /// <summary>
    /// <see cref="TryGetNext(in LuaValue, out KeyValuePair{LuaValue, LuaValue})"/> plus the cursor of
    /// the entry it returned -- whatever <see cref="SlotStillHolds"/> and
    /// <see cref="TryNextFromSlot"/> take, or -1 when the entry has none (an array-part entry, or a
    /// kind with no hash part). This is what lets <c>next</c> resume without re-hashing the key it was
    /// just handed: the VM hands that cursor back on the following step.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetNext(in LuaValue key, out KeyValuePair<LuaValue, LuaValue> pair, out int slot)
    {
        return storage.TryGetNext(key, out pair, out slot);
    }

    /// <summary>
    /// Iterates the table like <c>next</c>. The status separates "iteration finished" from "the key
    /// is not in this table", which <c>next</c> reports as an error.
    /// </summary>
    internal LuaNextStatus TryGetNextStatus(
        in LuaValue key,
        out KeyValuePair<LuaValue, LuaValue> pair
    ) => TryGetNextStatus(key, out pair, out _);

    internal LuaNextStatus TryGetNextStatus(
        in LuaValue key,
        out KeyValuePair<LuaValue, LuaValue> pair,
        out int slot
    )
    {
        if (storage.TryGetNext(key, out pair, out slot))
        {
            return LuaNextStatus.Found;
        }

        return key.Type is LuaValueType.Nil || storage.HoldsKey(key)
            ? LuaNextStatus.End
            : LuaNextStatus.InvalidKey;
    }

    /// <summary>
    /// Resumes a traversal at <paramref name="slot"/>: the first non-nil entry after it.
    /// Lets a caller that already knows which slot a key occupies skip hashing it again.
    /// nextSlot is -1 when done.
    /// </summary>
    internal bool TryNextFromSlot(
        int slot,
        out KeyValuePair<LuaValue, LuaValue> pair,
        out int nextSlot
    )
    {
        return storage.TryGetNextFromSlot(slot, out pair, out nextSlot);
    }

    /// <summary>
    /// True while <paramref name="slot"/> still holds exactly <paramref name="key"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool SlotStillHolds(int slot, LuaValue key)
    {
        return storage.SlotHasKey(slot, key);
    }

    public void Clear()
    {
        ThrowIfReadOnly();
        storage.Clear();
    }

    public Memory<LuaValue> GetArrayMemory()
    {
        ThrowIfReadOnly();
        hasWritableArrayReferences = true;

        // A LuaSmallArrayTableStorage's inline buffer cannot back a real Memory<LuaValue> (nothing to
        // pin it against across calls), so promote to a heap array first. GetArraySpan never needs
        // this -- a Span<LuaValue> can point directly at the inline buffer for the call's duration.
        if (storage is LuaSmallArrayTableStorage small)
        {
            storage = LuaArrayTableStorage.FromSmallArray(small, small.RawArrayLength);
        }

        return storage.ArrayMemory;
    }

    public Span<LuaValue> GetArraySpan()
    {
        ThrowIfReadOnly();
        hasWritableArrayReferences = true;
        return storage.ArraySpan;
    }

    public ReadOnlySpan<LuaValue> GetArrayReadOnlySpan() => storage.ArraySpan;

    /// <summary>
    /// The array part's span when the table has no hash part at all. The VM's <c>pairs</c> fast path
    /// scans it directly instead of paying a virtual storage call and a key/value pair copy per step.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetArrayOnlySpan(out Span<LuaValue> array)
    {
        if (storage is LuaArrayTableStorage or LuaSmallArrayTableStorage)
        {
            array = storage.ArraySpan;
            return true;
        }

        array = default;
        return false;
    }

    internal void EnsureArrayCapacity(int newCapacity)
    {
        // Equal is not a no-op: a full array still has to absorb successors from the hash part.
        if (newCapacity <= 0 || newCapacity < storage.RawArrayLength)
        {
            return;
        }

        storage = PromoteForArrayCapability(storage, newCapacity);
        storage.EnsureArrayCapacityInPlace(newCapacity);
    }

    /// <summary>
    /// Compiler-rewrite plan Milestone 4: the independent copy <see cref="Lua.Runtime.OpCode.DupTable"/> stores
    /// into its destination register, of the all-constant template that instruction names. One
    /// <c>Clone()</c> of the storage -- array and hash parts alike -- so the copy is identical to
    /// the template at its exact capacities, which is what makes a fused literal indistinguishable
    /// from the unfused NewTable + per-field writes that built the template.
    ///
    /// No metatable is copied (a template never has one) and no metamethod can fire: the copy is
    /// fresh, so even a template field literally named <c>__index</c> is inert.
    /// </summary>
    internal LuaTable CloneTemplate()
    {
        return new LuaTable(storage.Clone());
    }

    /// <summary>
    /// Compiler-rewrite plan Milestone 4: the hash part only, in insertion order, for serializing a
    /// template (<c>Dump.cs</c>). The two dictionaries are copied directly rather than walked
    /// through <see cref="GetEnumerator"/> on purpose: that enumerator interleaves the array part,
    /// and deciding "is this key an array slot?" from outside would mean duplicating the indexer's
    /// key routing. Nothing here can be an array-range integer key -- writing one routes it to the
    /// array, and growing the array migrates any the array later grows over -- so a caller can
    /// write this list alongside <see cref="GetArraySpan"/> without the two overlapping.
    /// <para>
    /// This is the <em>whole</em> hash part, dead (nil-valued) entries included, which is why it
    /// cannot use the public enumerator: that one skips them (they are what <c>pairs</c> must not
    /// expose), but a serialized template has to reproduce the table's actual contents rather than
    /// its iteration view. Dropping a dead entry changes what <c>next(t, k)</c> returns for a key
    /// the reader wrote as nil -- a live-table-empty answer instead of the entry that follows it --
    /// so the reconstructed template would not be the template.
    /// </para>
    /// </summary>
    internal void CopyHashEntriesTo(List<KeyValuePair<LuaValue, LuaValue>> destination)
    {
        storage.CopyHashEntriesTo(destination);
    }

    [DoesNotReturn]
    static void ThrowIndexIsNil()
    {
        throw new ArgumentException("the table index is nil");
    }

    [DoesNotReturn]
    static void ThrowIndexIsNaN()
    {
        throw new ArgumentException("the table index is NaN");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void ThrowIfReadOnly()
    {
        if (IsReadOnly)
        {
            ThrowReadOnly();
        }
    }

    [DoesNotReturn]
    static void ThrowReadOnly()
    {
        throw new InvalidOperationException("attempt to modify a read-only table");
    }

    public LuaTableEnumerator GetEnumerator()
    {
        return new(this);
    }

    IEnumerator<KeyValuePair<LuaValue, LuaValue>> IEnumerable<
        KeyValuePair<LuaValue, LuaValue>
    >.GetEnumerator()
    {
        return new LuaTableEnumerator(this);
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return new LuaTableEnumerator(this);
    }

    public struct LuaTableEnumerator(LuaTable table) : IEnumerator<KeyValuePair<LuaValue, LuaValue>>
    {
        public KeyValuePair<LuaValue, LuaValue> Current => current;

        /// <summary>One cursor covering both phases, owned by the storage: 0-based array slots first
        /// (so the key is <c>index + 1</c>), then hash entries, which the storage offsets past its array
        /// length. See <see cref="LuaTableStorage.MoveNext"/>.</summary>
        int index = 0;
        readonly int version = table.storage.Version;
        KeyValuePair<LuaValue, LuaValue> current = default;

        public bool MoveNext()
        {
            // Table.storage is re-read every step (never cached): a write during iteration can promote
            // it, and the cursor above keeps its meaning across the swap.
            return table.storage.MoveNext(version, ref index, out current);
        }

        public void Reset()
        {
            index = 0;
        }

        object IEnumerator.Current => Current;

        public void Dispose() { }
    }
}
