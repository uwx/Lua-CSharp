using Lua.Standard;

namespace Lua.Tests;

/// <summary>
/// Constant string keys remember where they were last found, so one instruction that meets
/// differently shaped or changing tables must never trust that position blindly.
/// </summary>
public class ConstantKeyTests
{
    static async Task RunAsync(string source)
    {
        using var state = LuaState.Create();
        state.OpenStandardLibraries();
        await state.DoStringAsync(source);
    }

    [Test]
    public Task SameReadSeesDifferentlyShapedTables() =>
        RunAsync(
            """
            local function get(t) return t.x end
            local shapes = {
                {x=1}, {a=0,x=2}, {a=0,b=0,c=0,x=3}, {10,20,x=4}, {[true]=0,x=5}, {}, {1,2,3},
            }
            for round=1,3 do
                for i=1,5 do assert(get(shapes[i]) == i) end
                assert(get(shapes[6]) == nil and get(shapes[7]) == nil)
            end
            """
        );

    [Test]
    public Task SameWriteSeesNilResizeAndReinsertion() =>
        RunAsync(
            """
            local function set(t,v) t.x = v end
            local t = {x=1}
            for round=1,20 do
                set(t, nil)
                assert(t.x == nil and next(t, 'x') == nil or round > 1)
                t['k'..round] = round
                set(t, round)
                assert(t.x == round and rawget(t, 'x') == round)
            end
            for round=1,20 do assert(t['k'..round] == round) end
            """
        );

    [Test]
    public Task AssigningNilToAnExistingFieldSkipsNewIndex() =>
        RunAsync(
            """
            local calls = 0
            local t = setmetatable({x=1}, {__newindex=function() calls = calls + 1 end})
            t.x = nil
            assert(calls == 0 and rawget(t, 'x') == nil)
            t.x = 2
            assert(calls == 1 and rawget(t, 'x') == nil)
            """
        );

    [Test]
    public Task InheritedFieldsFollowChangesToTheChain() =>
        RunAsync(
            """
            local base = {f=function() return 'base' end}
            local class = setmetatable({}, {__index=base}); class.__index = class
            local object = setmetatable({}, class)
            local function call() return object:f() end
            assert(call() == 'base')
            class.f = function() return 'class' end
            assert(call() == 'class')
            object.f = function() return 'object' end
            assert(call() == 'object')
            object.f = nil
            class.f = nil
            assert(call() == 'base')
            class.__index = function(_, key) return function() return key end end
            assert(call() == 'f')
            """
        );

    [Test]
    public Task MetamethodsCanBeAddedReplacedAndRemoved() =>
        RunAsync(
            """
            local mt = {}
            local a = setmetatable({}, mt)
            local function add() return a + 1 end
            assert(not pcall(add))
            mt.__add = function() return 'first' end
            assert(add() == 'first')
            rawset(mt, '__add', function() return 'second' end)
            assert(add() == 'second')
            mt.__add = nil
            assert(not pcall(add))
            """
        );

    [Test]
    public async Task UserDataWrappingTheKeyStringIsADifferentKey()
    {
        using var state = LuaState.Create();
        var closure = state.Load("local t = ...; return t.name", "key");
        var name = closure.Proto.Constants.ToArray().Single(c => c.Type is LuaValueType.String);
        var table = new LuaTable { [LuaValue.FromLightUserData(name.Read<string>())] = 1 };
        for (var i = 0; i < 2; i++)
        {
            var result = await state.CallAsync(closure, [table]);
            Assert.That(result[0], Is.EqualTo(LuaValue.Nil));
        }

        table["name"] = 2;
        Assert.That((await state.CallAsync(closure, [table]))[0], Is.EqualTo(new LuaValue(2)));
    }

    [Test]
    public void OverwritingAFieldOfAFrozenTableFails()
    {
        using var state = LuaState.Create();
        var table = new LuaTable { ["x"] = 1 };
        table.Freeze();
        state.Environment["t"] = table;
        Assert.ThrowsAsync<LuaRuntimeException>(async () => await state.DoStringAsync("t.x = 2"));
        Assert.That(table["x"], Is.EqualTo(new LuaValue(1)));
    }
}
