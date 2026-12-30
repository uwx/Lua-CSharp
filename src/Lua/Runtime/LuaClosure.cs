using System.Runtime.CompilerServices;

namespace Lua.Runtime;

public sealed class LuaClosure : LuaFunction
{
    readonly UpValueSlot[] upValues;

    LuaClosure(Prototype proto)
        : base(
            proto.ChunkName,
            static (context, ct) => LuaVirtualMachine.ExecuteClosureAsync(context.State, ct)
        )
    {
        Proto = proto;
        upValues = proto.UpValues.IsEmpty ? [] : new UpValueSlot[proto.UpValues.Length];
    }

    /// <summary>
    /// Creates a loaded chunk with closed upvalues initialized to nil.
    /// An explicit environment initializes the first upvalue; otherwise the global
    /// environment initializes it only when the chunk has a single upvalue.
    /// </summary>
    public LuaClosure(LuaState state, Prototype proto, LuaTable? environment = null)
        : this(proto)
    {
        if (proto.UpValues.IsEmpty)
            return;

        var firstUpValue = LuaValue.Nil;
        if (environment != null || upValues.Length == 1)
            firstUpValue = environment ?? state.Environment;
        upValues[0] = UpValueSlot.FromCell(UpValue.Closed(firstUpValue));
        for (var i = 1; i < proto.UpValues.Length; i++)
            upValues[i] = UpValueSlot.FromCell(UpValue.Closed(LuaValue.Nil));
    }

    internal LuaClosure(LuaState state, Prototype proto, LuaClosure parent, int frameBase)
        : this(proto)
    {
        var descriptions = proto.UpValues;
        for (var i = 0; i < descriptions.Length; i++)
        {
            var description = descriptions[i];
            if (!description.IsLocal)
            {
                // Copying the parent's slot shares its cell, or copies its (immutable) value.
                upValues[i] = parent.upValues[description.Index];
                continue;
            }

            var registerIndex = frameBase + description.Index;
            // ByValue: never reassigned after this point, so snapshot it instead of opening a cell.
            upValues[i] = description.ByValue
                ? UpValueSlot.Inline(state.Stack.UnsafeGet(registerIndex))
                : UpValueSlot.FromCell(state.GetOrAddUpValue(registerIndex));
        }
    }

    public Prototype Proto { get; }

    /// <summary>
    /// The captures, writable in place: a copied capture stores its value in the slot itself, so
    /// <see cref="UpValueSlot.SetValue"/> has to run on the element rather than on a copy of it.
    /// </summary>
    public Span<UpValueSlot> UpValues => upValues;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal LuaValue GetUpValue(int index)
    {
        return upValues[index].GetValue();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref readonly LuaValue GetUpValueRef(int index)
    {
        return ref UpValueSlot.GetValueRef(ref upValues[index]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetUpValue(int index, LuaValue value)
    {
        upValues[index].SetValue(value);
    }

    internal void SetEnvironment(LuaValue environment)
    {
        if (upValues.Length != 0)
            upValues[0].SetValue(environment);
    }
}
