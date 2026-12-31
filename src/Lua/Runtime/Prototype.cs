using System.Buffers;
using Lua.CodeAnalysis;
using Lua.CodeAnalysis.Compilation;
using Lua.Internal;

namespace Lua.Runtime;

public sealed class Prototype(
    string? name,
    string chunkName,
    int lineDefined,
    int lastLineDefined,
    int parameterCount,
    int maxStackSize,
    bool hasVariableArguments,
    LuaValue[] constants,
    Instruction[] code,
    Prototype[] childPrototypes,
    int[] lineInfo,
    LocalVariable[] localVariables,
    UpValueDesc[] upValues,
    // Compiler-rewrite plan Milestone 4: the all-constant table templates that DupTable copies
    // from, indexed by the instruction's trailing ExtraArg. Trailing and optional so the public
    // constructor stays source-compatible; null (the pre-M4 dumps, and every prototype that has no
    // fused literal) means "no templates". See OpCode.DupTable for why sharing an instance is safe.
    LuaTable[]? templates = null
)
{
    /// <summary>The representation of strings in this prototype and its bytecode.</summary>
    public LuaStringMode StringMode { get; init; }

    public ReadOnlySpan<LuaValue> Constants => constants;

    /// <summary><see cref="Constants"/> as table keys, index for index.</summary>
    internal readonly StringKey[] ConstantKeys = StringKey.FromConstants(constants);

    public ReadOnlySpan<Instruction> Code => code;

    public ReadOnlySpan<Prototype> ChildPrototypes => childPrototypes;

    public ReadOnlySpan<int> LineInfo => lineInfo;

    public ReadOnlySpan<LocalVariable> LocalVariables => localVariables;

    public ReadOnlySpan<UpValueDesc> UpValues => upValues;

    public ReadOnlySpan<LuaTable> Templates => templates ?? Array.Empty<LuaTable>();

    // public LuaClosure Cache;
    public readonly string? Name = name;
    public readonly string ChunkName = chunkName;
    public readonly int LineDefined = lineDefined,
        LastLineDefined = lastLineDefined;
    public readonly int ParameterCount = parameterCount,
        MaxStackSize = maxStackSize;
    public readonly bool HasVariableArguments = hasVariableArguments;

    /// <summary>
    ///  Lua bytecode signature. If the bytes start with this signature, they are considered as Lua bytecode.
    /// </summary>
    public static ReadOnlySpan<byte> LuaBytecodeSignature => Header.LuaSignature;

    /// <summary>
    ///  Converts a Lua bytecode to a Prototype object.
    /// </summary>
    /// <param name="span">binary bytecode</param>
    /// <param name="name">chunk name</param>
    /// <returns></returns>
    public static Prototype FromBytecode(ReadOnlySpan<byte> span, ReadOnlySpan<char> name)
    {
        return Parser.Undump(span, name);
    }

    /// <summary>Loads bytecode using the selected representation for its strings.</summary>
    public static Prototype FromBytecode(
        ReadOnlySpan<byte> span,
        ReadOnlySpan<char> name,
        LuaStringMode stringMode
    )
    {
        return Parser.Undump(span, name, stringMode);
    }

    /// <summary>
    ///  Converts a Prototype object to a Lua bytecode.
    ///  </summary>
    ///  <param name="useLittleEndian">true if the bytecode should be in little endian format, false if it should be in big endian format</param>
    /// <returns>binary bytecode</returns>
    public byte[] ToBytecode(bool useLittleEndian = true)
    {
        return Parser.Dump(this, useLittleEndian);
    }

    /// <summary>
    ///  Writes the Lua bytecode to a buffer writer.
    /// </summary>
    /// <param name="bufferWriter">the buffer writer to write the bytecode to</param>
    /// <param name="useLittleEndian">true if the bytecode should be in little endian format, false if it should be in big endian format</param>
    public void WriteBytecode(IBufferWriter<byte> bufferWriter, bool useLittleEndian = true)
    {
        Parser.Dump(this, bufferWriter, useLittleEndian);
    }
}
