using System.Runtime.CompilerServices;

namespace Lua.Internal;

/// <summary>
/// The value a hash entry holds after its reference key was deleted. The entry has to keep its
/// position so that <c>next(t, key)</c> still works for a key cleared during a traversal, but it
/// must not keep the key alive, so the key itself is dropped and only this weak form remains.
/// <para>
/// Its type is <see cref="LuaValueType.Nil"/>, so everything that skips nil-valued entries skips it
/// too. The payload is the key's hash, which the bucket chains still need, and the reference is a
/// weak handle to the key.
/// </para>
/// </summary>
static class DeletedKey
{
    // Shorter strings are nearly always constants that a prototype keeps alive anyway, and keeping
    // them lets a field that is repeatedly cleared and set reuse its entry.
    const int MaxRetainedStringLength = 64;
    const int MaxPooledHandles = 64;

    [ThreadStatic]
    static FastStackCore<WeakReference<object>> pool;

    public static bool ShouldRelease(string key) => key.Length > MaxRetainedStringLength;

    public static bool ShouldRelease(in LuaValue key) =>
        key.Type == LuaValueType.String
            ? ShouldRelease(key.ReadAsString())
            : key.referenceValue is not null;

    public static LuaValue Create(uint hash, object key)
    {
        if (pool.TryPop(out var handle))
        {
            handle.SetTarget(key);
        }
        else
        {
            handle = new(key);
        }

        return new LuaValue(LuaValueType.Nil, (long)hash, handle);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint GetHash(in LuaValue deleted) => (uint)deleted.ReadAsInt64();

    public static bool Matches(in LuaValue deleted, object key)
    {
        return deleted.referenceValue is WeakReference<object> handle
            && handle.TryGetTarget(out var target)
            && (key is string text ? target is string other && text == other : target == key);
    }

    /// <summary>Recycles the handle of an entry that is being dropped.</summary>
    public static void Release(in LuaValue value)
    {
        if (value.referenceValue is WeakReference<object> handle && pool.Count < MaxPooledHandles)
        {
            handle.SetTarget(null!);
            pool.Push(handle);
        }
    }
}
