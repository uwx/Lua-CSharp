namespace Lua.SourceGenerator;

class TempCollections
{
    public readonly HashSet<LuaObjectMetamethod> Metamethods = new();
    public readonly List<string> InvalidMemberNames = new();

    // Generated function backing each metamethod, when it is not the default __metamethod_name.
    public readonly Dictionary<LuaObjectMetamethod, string> MetamethodFunctions = new();

    public void Clear()
    {
        Metamethods.Clear();
        InvalidMemberNames.Clear();
        MetamethodFunctions.Clear();
    }
}
