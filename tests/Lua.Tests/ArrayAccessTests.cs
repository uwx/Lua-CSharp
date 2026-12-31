using Lua.Standard;

namespace Lua.Tests;

/// <summary>
/// The VM reads and writes array slots and steps <c>ipairs</c> without going through the ordinary
/// paths. These cover where it must notice that it cannot.
/// </summary>
public class ArrayAccessTests
{
    static async Task<LuaValue[]> RunAsync(string source)
    {
        using var state = LuaState.Create();
        state.OpenStandardLibraries();
        return await state.DoStringAsync(source);
    }

    // 4 stays in the inline small array, 20 needs a heap array.
    [TestCase(4)]
    [TestCase(20)]
    public Task FillingAHoleCallsNewIndex(int length) =>
        RunAsync(
            $$"""
            local t = {}
            for i=1,{{length}} do t[i] = i end
            local calls = 0
            setmetatable(t, {__newindex=function(_, k, v) calls = calls + 1; assert(k == 2 and v == 'x') end})
            t[2] = 'old'
            assert(calls == 0 and t[2] == 'old')
            t[2] = nil
            assert(calls == 0 and rawget(t, 2) == nil)
            t[2] = 'x'
            assert(calls == 1 and rawget(t, 2) == nil)
            """
        );

    [TestCase(4)]
    [TestCase(20)]
    public Task ReadingAHoleCallsIndex(int length) =>
        RunAsync(
            $$"""
            local t = {}
            for i=1,{{length}} do t[i] = i end
            t[2] = nil
            local function get(i) return t[i] end
            assert(get(2) == nil and get(0) == nil and get(-1) == nil and get(1.5) == nil and get(1e300) == nil)
            setmetatable(t, {__index=function(_, k) return -k end})
            assert(get(1) == 1 and get(1.0) == 1 and get(2) == -2 and get(1.5) == -1.5 and get(0) == 0)
            """
        );

    [Test]
    public Task FillingTheLastSlotAbsorbsSuccessorsFromTheHashPart() =>
        RunAsync(
            """
            local t = {[true]=1}
            for i=1,15 do t[i] = i end
            for i=40,17,-1 do t[i] = i end
            t[16] = 16
            assert(#t == 40)
            local n = 0
            for i, v in ipairs(t) do n = n + 1; assert(i == n and v == n) end
            assert(n == 40)
            """
        );

    [TestCase(3)]
    [TestCase(20)]
    public void WritingAnArraySlotOfAFrozenTableFails(int length)
    {
        using var state = LuaState.Create();
        var table = new LuaTable();
        for (var i = 1; i <= length; i++)
        {
            table[i] = i;
        }

        table[2] = LuaValue.Nil;
        table.Freeze();
        state.Environment["t"] = table;
        foreach (var source in new[] { "t[1] = 5", "t[2] = 5", "t[1] = nil" })
        {
            Assert.ThrowsAsync<LuaRuntimeException>(async () => await state.DoStringAsync(source));
        }

        Assert.That(table[1], Is.EqualTo(new LuaValue(1)));
        Assert.That(table[2], Is.EqualTo(LuaValue.Nil));
    }

    [Test]
    public Task IPairsIsRawAndSeesWritesDuringTheLoop() =>
        RunAsync(
            """
            local t = setmetatable({1,2,nil,4}, {__index=function() error('not raw') end})
            local n = 0
            for i in ipairs(t) do n = i end
            assert(n == 2)

            local grown = {1}
            for i, v in ipairs(grown) do if i < 50 then grown[i+1] = v + 1 end end
            assert(#grown == 50 and grown[50] == 50)

            local cut = {1,2,3,4}
            n = 0
            for i in ipairs(cut) do n = n + 1; cut[i+1] = nil end
            assert(n == 1)
            """
        );

    [Test]
    public Task IPairsLoopVariablesMatchTheIteratorCalledDirectly() =>
        RunAsync(
            """
            local t = {'a','b'}
            local f, s, c = ipairs(t)
            local i, v = f(s, c)
            for a, b, extra in ipairs(t) do
                assert(a == i and b == v and tostring(a) == tostring(i) and extra == nil)
                break
            end
            for a in ipairs(t) do assert(a == 1); break end

            local seen = {}
            for a, b in f, t, 1 do seen[#seen+1] = a..b end
            assert(#seen == 1 and seen[1] == '2b')

            local ok, message = pcall(function() for _ in f, t, {} do end end)
            assert(not ok and message:find('number expected'), message)
            ok = pcall(function() for _ in f, nil, 0 do end end)
            assert(not ok)
            """
        );

    [Test]
    public Task IPairsStillCallsHooks() =>
        RunAsync(
            """
            local calls = 0
            local t = {1,2,3}
            debug.sethook(function() calls = calls + 1 end, 'c')
            for _ in ipairs(t) do end
            debug.sethook()
            assert(calls >= 5, calls)
            """
        );
}
