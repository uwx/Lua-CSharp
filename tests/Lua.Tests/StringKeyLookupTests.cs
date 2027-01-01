using Lua.Standard;

namespace Lua.Tests;

/// <summary>
/// Computed string key lookups take a reference scan and a (first character, length) mask for
/// small tables. These cover entries the mask must not hide, and entries that are gone.
/// </summary>
public class StringKeyLookupTests
{
    static async Task RunAsync(string source)
    {
        using var state = LuaState.Create();
        state.OpenStandardLibraries();
        await state.DoStringAsync(source);
    }

    [Test]
    public Task ContentEqualKeyOfAnotherInstanceIsFound() =>
        RunAsync(
            """
            local t = {alpha=1, beta=2, gamma=3}
            local keys = {}
            for k in pairs(t) do keys[#keys+1] = k end
            for _, k in ipairs(keys) do
                local copy = ('#' .. k):sub(2)
                assert(t[copy] == t[k], k)
            end
            local long = string.rep('x', 100)
            t[long] = 9
            assert(t[string.rep('x', 100)] == 9)
            t[long] = nil
            assert(t[long] == nil and t[string.rep('x', 100)] == nil)
            """
        );

    [Test]
    public Task DynamicLookupsFollowInsertsRemovalAndCompaction() =>
        RunAsync(
            """
            local keys = {'a', 'bb', 'ccc', 'dddd', 'eeeee', 'ffffff', 'g'}
            local probe = {'a', 'bb', 'ccc', 'dddd', 'eeeee', 'x', 'aa', 'cc', 'ffffff', 'g'}
            local t, want = {}, {}
            local function check()
                for _, k in ipairs(probe) do
                    assert(t[k] == want[k], k)
                end
            end
            for i = 1, 4 do t[keys[i]] = i; want[keys[i]] = i end
            check()
            for i = 5, #keys do
                t[keys[i]] = i; want[keys[i]] = i
                check()
            end
            local a = keys[2]
            t[a] = nil; want[a] = nil
            assert(t[a] == nil)
            t[a] = 20; want[a] = 20
            check()
            for i = 1, #keys do t[keys[i]] = nil; want[keys[i]] = nil end
            check()
            t.zebra = 1; want.zebra = 1
            check()
            assert(t.zebra == 1 and t.a == nil and t[''] == nil)
            """
        );

    [Test]
    public Task EmptyAndNonAsciiKeys() =>
        RunAsync(
            """
            local keys = {'', 'é', '日本語', 'a', 'á'}
            local t = {}
            for i, k in ipairs(keys) do t[k] = i end
            for round = 1, 100 do
                for i, k in ipairs(keys) do
                    assert(t[k] == i, k)
                    assert(t[k .. 'z'] == nil, k)
                end
            end
            """
        );

    [Test]
    public void CloneCopiesAndClearResetsTheMask()
    {
        var table = new LuaTable();
        for (var i = 0; i < 6; i++)
        {
            table["k" + i] = i;
        }

        var clone = table.CloneTemplate();
        Assert.That(clone["k3"], Is.EqualTo(new LuaValue(3)));
        Assert.That(clone["zz"], Is.EqualTo(LuaValue.Nil));

        table.Clear();
        Assert.That(table["k3"], Is.EqualTo(LuaValue.Nil));
        table["zebra"] = 1;
        Assert.That(table["zebra"], Is.EqualTo(new LuaValue(1)));
        Assert.That(table["alpha"], Is.EqualTo(LuaValue.Nil));
        Assert.That(clone["zebra"], Is.EqualTo(LuaValue.Nil));
        Assert.That(clone["k3"], Is.EqualTo(new LuaValue(3)));
    }
}
