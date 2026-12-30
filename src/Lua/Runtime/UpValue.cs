using System.Runtime.CompilerServices;

namespace Lua.Runtime;

public sealed class UpValue
{
    // Open on a running thread: Type is UpValue and referenceValue is the owning stack.
    // Closed, or suspended together with its coroutine: the captured value itself.
    LuaValue value;

    // Set only while the owning coroutine is suspended. Weak, so that a capture which outlives
    // an abandoned coroutine does not keep the coroutine's stack alive.
    WeakReference<LuaState>? suspendedOwner;

    /// <summary>
    /// Cached stack owner of an open upvalue. Going through the state would dereference its
    /// current <c>ThreadCoreData</c> on every access, and upvalue reads are on the hot path of
    /// every closure that captures a local (module-level locals in particular).
    /// </summary>
    LuaStack Stack
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Unsafe.As<LuaStack>(value.referenceValue!);
    }

    bool IsOpen
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => value.Type == LuaValueType.UpValue;
    }

    public bool IsClosed =>
        !IsOpen && (suspendedOwner is null || !suspendedOwner.TryGetTarget(out _));

    public int RegisterIndex { get; }

    UpValue(LuaValue value, int registerIndex)
    {
        this.value = value;
        RegisterIndex = registerIndex;
    }

    public static UpValue Open(LuaState state, int registerIndex)
    {
        return new(new LuaValue(LuaValueType.UpValue, state.Stack), registerIndex);
    }

    public static UpValue Closed(LuaValue value)
    {
        return new(value, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuaValue GetValue()
    {
        return IsOpen ? Stack.UnsafeGet(RegisterIndex) : value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref LuaValue GetValueRef()
    {
        if (IsOpen)
        {
            return ref Stack.UnsafeGet(RegisterIndex);
        }

        return ref value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetValue(LuaValue value)
    {
        if (IsOpen)
        {
            Stack.UnsafeGet(RegisterIndex) = value;
            return;
        }

        this.value = value;
    }

    public void Close()
    {
        if (IsOpen)
        {
            value = Stack.UnsafeGet(RegisterIndex);
        }
        else if (suspendedOwner is not null)
        {
            // Explicitly closing a suspended capture leaves its former local intact.
            if (suspendedOwner.TryGetTarget(out var suspended))
            {
                suspended.Stack.Get(RegisterIndex) = value;
            }

            suspendedOwner = null;
        }
    }

    internal void Suspend(WeakReference<LuaState> owner)
    {
        if (!IsOpen)
        {
            return;
        }

        ref var register = ref Stack.UnsafeGet(RegisterIndex);
        value = register;
        register = default;
        suspendedOwner = owner;
    }

    internal bool Resume(LuaState thread)
    {
        if (suspendedOwner is null)
        {
            return false;
        }

        thread.Stack.Get(RegisterIndex) = value;
        value = new LuaValue(LuaValueType.UpValue, thread.Stack);
        suspendedOwner = null;
        return true;
    }
}

/// <summary>
/// One upvalue of a <see cref="LuaClosure"/>: either a value copied at closure creation
/// (the compiler proved the captured local is never reassigned, see
/// <see cref="CodeAnalysis.UpValueDesc.ByValue"/>) or a reference to a shared
/// <see cref="UpValue"/> cell. By-value captures cost no allocation and no indirection.
/// </summary>
public struct UpValueSlot
{
    LuaValue value;

    /// <summary>The shared cell</summary>
    private readonly UpValue? Cell
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Unsafe.As<object?, UpValue?>(ref Unsafe.AsRef(in value.referenceValue));
    }

    /// <summary>Whether the capture no longer refers to a register. Copied values never do.</summary>
    public readonly bool IsClosed =>
        value.Type != LuaValueType.UpValueCell || Cell!.IsClosed;

    /// <summary>Detaches the capture from its register, keeping the current value.</summary>
    public readonly void Close()
    {
        if (value.Type == LuaValueType.UpValueCell)
        {
            Cell!.Close();
        }
    }

    public static UpValueSlot Inline(LuaValue value)
    {
        return new() { value = value };
    }

    public static UpValueSlot FromCell(UpValue cell)
    {
        return new() { value = new LuaValue(LuaValueType.UpValueCell, cell) };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly LuaValue GetValue()
    {
        return value.Type != LuaValueType.UpValueCell ? value : Cell!.GetValue();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ref readonly LuaValue GetValueRef(ref UpValueSlot slot)
    {
        if (slot.value.Type != LuaValueType.UpValueCell)
        {
            return ref slot.value;
        }

        return ref slot.Cell!.GetValueRef();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetValue(LuaValue value)
    {
        if (this.value.Type != LuaValueType.UpValueCell)
        {
            this.value = value;
            return;
        }

        Cell!.SetValue(value);
    }

    /// <summary>
    /// Gives a by-value slot a cell of its own (holding the same value) so it has an
    /// identity that can be shared or compared, as <c>debug.upvalueid</c>/<c>upvaluejoin</c>
    /// need. No-op for slots that already have one.
    /// </summary>
    internal UpValue EnsureCell()
    {
        if (value.Type != LuaValueType.UpValueCell)
        {
            var cell = UpValue.Closed(value);
            value = new LuaValue(LuaValueType.UpValueCell, 0, cell);
            return cell;
        }

        return Cell!;
    }
}
