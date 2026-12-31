using System.Runtime.CompilerServices;
using Lua.Internal;

namespace Lua.Runtime;

public static class Metamethods
{
    public const string Metatable = "__metatable";
    public const string Index = "__index";
    public const string NewIndex = "__newindex";
    public const string Add = "__add";
    public const string Sub = "__sub";
    public const string Mul = "__mul";
    public const string Div = "__div";
    public const string IDiv = "__idiv";
    public const string Mod = "__mod";
    public const string Pow = "__pow";
    public const string Unm = "__unm";
    public const string Len = "__len";
    public const string Eq = "__eq";
    public const string Lt = "__lt";
    public const string Le = "__le";
    public const string Call = "__call";
    public const string Concat = "__concat";
    public const string Pairs = "__pairs";
    public const string IPairs = "__ipairs";

    /// <summary>Luau generalized iteration hook (`for k, v in value do`).</summary>
    public const string Iter = "__iter";
    public new const string ToString = "__tostring";

    internal static (StringKey Name, string Description) GetNameAndDescription(this OpCode opCode)
    {
        return opCode switch
        {
            OpCode.GetTabUp or OpCode.GetTable or OpCode.Self or OpCode.GetImport => (MetamethodKeys.Index, "index"),
            OpCode.SetTabUp or OpCode.SetTable => (MetamethodKeys.NewIndex, "new index"),
            OpCode.Add => (MetamethodKeys.Add, "add"),
            OpCode.Sub => (MetamethodKeys.Sub, "sub"),
            OpCode.Mul => (MetamethodKeys.Mul, "mul"),
            OpCode.Div => (MetamethodKeys.Div, "div"),
            OpCode.IDiv => (MetamethodKeys.IDiv, "idiv"),
            OpCode.Mod => (MetamethodKeys.Mod, "mod"),
            OpCode.Pow => (MetamethodKeys.Pow, "pow"),
            OpCode.Unm => (MetamethodKeys.Unm, "unm"),
            OpCode.Len => (MetamethodKeys.Len, "get length of"),
            OpCode.Eq => (MetamethodKeys.Eq, "eq"),
            OpCode.Lt => (MetamethodKeys.Lt, "lt"),
            OpCode.Le => (MetamethodKeys.Le, "le"),
            OpCode.Call => (MetamethodKeys.Call, "call"),
            OpCode.Concat => (MetamethodKeys.Concat, "concatenate"),
            _ => (new(opCode.ToString()), opCode.ToString()),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static StringKey GetName(this OpCode opCode)
    {
        return opCode switch
        {
            OpCode.GetTabUp or OpCode.GetTable or OpCode.Self or OpCode.GetImport => MetamethodKeys.Index,
            OpCode.SetTabUp or OpCode.SetTable => MetamethodKeys.NewIndex,
            OpCode.Add => MetamethodKeys.Add,
            OpCode.Sub => MetamethodKeys.Sub,
            OpCode.Mul => MetamethodKeys.Mul,
            OpCode.Div => MetamethodKeys.Div,
            OpCode.IDiv => MetamethodKeys.IDiv,
            OpCode.Mod => MetamethodKeys.Mod,
            OpCode.Pow => MetamethodKeys.Pow,
            OpCode.Unm => MetamethodKeys.Unm,
            OpCode.Len => MetamethodKeys.Len,
            OpCode.Eq => MetamethodKeys.Eq,
            OpCode.Lt => MetamethodKeys.Lt,
            OpCode.Le => MetamethodKeys.Le,
            OpCode.Call => MetamethodKeys.Call,
            OpCode.Concat => MetamethodKeys.Concat,
            _ => new(opCode.ToString()),
        };
    }
}

/// <summary><see cref="Metamethods"/> with precomputed hashes, for lookups in metatables.</summary>
static class MetamethodKeys
{
    public static readonly StringKey Metatable = new(Metamethods.Metatable);
    public static readonly StringKey Index = new(Metamethods.Index);
    public static readonly StringKey NewIndex = new(Metamethods.NewIndex);
    public static readonly StringKey Add = new(Metamethods.Add);
    public static readonly StringKey Sub = new(Metamethods.Sub);
    public static readonly StringKey Mul = new(Metamethods.Mul);
    public static readonly StringKey Div = new(Metamethods.Div);
    public static readonly StringKey IDiv = new(Metamethods.IDiv);
    public static readonly StringKey Mod = new(Metamethods.Mod);
    public static readonly StringKey Pow = new(Metamethods.Pow);
    public static readonly StringKey Unm = new(Metamethods.Unm);
    public static readonly StringKey Len = new(Metamethods.Len);
    public static readonly StringKey Eq = new(Metamethods.Eq);
    public static readonly StringKey Lt = new(Metamethods.Lt);
    public static readonly StringKey Le = new(Metamethods.Le);
    public static readonly StringKey Call = new(Metamethods.Call);
    public static readonly StringKey Concat = new(Metamethods.Concat);
    public static readonly StringKey Pairs = new(Metamethods.Pairs);
    public static readonly StringKey IPairs = new(Metamethods.IPairs);
    public static readonly StringKey Iter = new(Metamethods.Iter);
    public static new readonly StringKey ToString = new(Metamethods.ToString);
}
