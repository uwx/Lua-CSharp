using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Lua.Internal;

static class MemoryMarshalEx
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref T UnsafeElementAt<T>(T[] array, int index)
    {
        // Debug: force an index out of bounds error instead of returning invalid memory
#if DEBUG
        return ref array[index];
#elif NET6_0_OR_GREATER
        return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(array), index);
#else
        ref var reference = ref MemoryMarshal.GetReference(array.AsSpan());
        return ref Unsafe.Add(ref reference, index);
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref T UnsafeElementAt<T>(Span<T> array, int index)
    {
        // Debug: force an index out of bounds error instead of returning invalid memory
#if DEBUG
        return ref array[index];
#else
        return ref Unsafe.Add(ref MemoryMarshal.GetReference(array), index);
#endif
    }

    /// <summary>
    /// Reference to the first element of <paramref name="array"/>, held as the base of an indexed walk
    /// (the VM's constant table is the caller) rather than as an access to element 0. Deliberately not
    /// <see cref="UnsafeElementAt{T}(System.ReadOnlySpan{T},int)"/> with index 0: a prototype with no
    /// constants has an empty constant span, and the reference to element 0 of an empty span is
    /// one-past-the-end -- fine to hold and to offset from, since no instruction of a prototype can name
    /// a constant that prototype does not have, but not fine to dereference. The debug bounds check in
    /// <see cref="UnsafeElementAt{T}(System.ReadOnlySpan{T},int)"/> is exactly that dereference, so it
    /// would reject the frame entry rather than an access.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref T UnsafeHeadRef<T>(ReadOnlySpan<T> array) => ref MemoryMarshal.GetReference(array);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref T UnsafeElementAt<T>(ReadOnlySpan<T> array, int index)
    {
        // Debug: force an index out of bounds error instead of returning invalid memory.
        // AsRef because a ReadOnlySpan's indexer hands back a readonly reference -- the bounds
        // check still happens (and still throws), it is only the reference that is opened up.
#if DEBUG
        return ref Unsafe.AsRef(in array[index]);
#else
        return ref Unsafe.Add(ref MemoryMarshal.GetReference(array), index);
#endif
    }

    /// <summary>
    /// Copies <paramref name="source"/> into <paramref name="destination"/>, which must be at least
    /// as long. <see cref="ReadOnlySpan{T}.CopyTo"/> routes values with references through
    /// <c>Buffer.BulkMoveWithWriteBarrier</c>, whose call overhead dominates the small copies the VM
    /// and the libraries make (returns, argument moves, small shifts).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void CopyValues(ReadOnlySpan<LuaValue> source, Span<LuaValue> destination)
    {
        var count = source.Length;
        if (count > 2)
        {
            source.CopyTo(destination);
            return;
        }

        ref var dst = ref MemoryMarshal.GetReference(destination);
        ref var src = ref Unsafe.AsRef(in MemoryMarshal.GetReference(source));
        unsafe
        {
            // Copying forward is wrong when the destination starts after the source inside the same
            // buffer: the Call API passes arguments that borrow the stack buffer.
            var srcAddress = (nuint)Unsafe.AsPointer(ref src);
            var dstAddress = (nuint)Unsafe.AsPointer(ref dst);
            if (
                dstAddress > srcAddress
                && dstAddress - srcAddress < (nuint)(count * Unsafe.SizeOf<LuaValue>())
            )
            {
                for (var i = count - 1; i >= 0; i--)
                {
                    Unsafe.Add(ref dst, i) = Unsafe.Add(ref src, i);
                }

                return;
            }
        }

        for (var i = 0; i < count; i++)
        {
            Unsafe.Add(ref dst, i) = Unsafe.Add(ref src, i);
        }
    }

    /// <summary>
    /// Copies <paramref name="count"/> values within <paramref name="values"/> from
    /// <paramref name="sourceIndex"/> to <paramref name="destinationIndex"/>; the ranges may overlap.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void MoveValues(
        Span<LuaValue> values,
        int sourceIndex,
        int destinationIndex,
        int count
    )
    {
        if (count <= 2)
        {
            ref var head = ref MemoryMarshal.GetReference(values);
            if (destinationIndex > sourceIndex)
            {
                for (var i = count - 1; i >= 0; i--)
                {
                    Unsafe.Add(ref head, destinationIndex + i) = Unsafe.Add(
                        ref head,
                        sourceIndex + i
                    );
                }
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    Unsafe.Add(ref head, destinationIndex + i) = Unsafe.Add(
                        ref head,
                        sourceIndex + i
                    );
                }
            }

            return;
        }

        values.Slice(sourceIndex, count).CopyTo(values.Slice(destinationIndex, count));
    }

    /// <summary>
    /// Clears <paramref name="values"/> so it no longer holds references. Small ranges skip
    /// <c>Span.Clear</c>'s out-of-line helper.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ClearValues(Span<LuaValue> values)
    {
        if (values.Length <= 4)
        {
            ref var head = ref MemoryMarshal.GetReference(values);
            for (var i = 0; i < values.Length; i++)
            {
                Unsafe.Add(ref head, i) = default;
            }

            return;
        }

        values.Clear();
    }
}