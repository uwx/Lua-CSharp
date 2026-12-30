using Lua.Runtime;
#if NFM_WORLD
using FixedMathSharp;
using NFMWorldLibrary.FixedMath;
#endif

namespace Lua.Standard;

public static class OpenLibsExtensions
{
    public static void OpenBasicLibrary(this LuaState state)
    {
        var globalState = state.GlobalState;
        globalState.Environment["_G"] = globalState.Environment;
        globalState.LoadedModules["_G"] = globalState.Environment;
        globalState.Environment["_VERSION"] = "Lua 5.2";
        foreach (var func in BasicLibrary.Instance.Functions)
        {
            globalState.Environment[func.Name] = func;
        }
    }

    public static void OpenBitwiseLibrary(this LuaState state)
    {
        var globalState = state.GlobalState;

        LuaTable bit32 = new(0, BitwiseLibrary.Instance.Functions.Length);
        foreach (var func in BitwiseLibrary.Instance.Functions)
        {
            bit32[func.Name] = func.Func;
        }

        globalState.Environment["bit32"] = bit32;
        globalState.LoadedModules["bit32"] = bit32;
    }

    public static void OpenCoroutineLibrary(this LuaState state)
    {
        var globalState = state.GlobalState;
        LuaTable coroutine = new(0, CoroutineLibrary.Instance.Functions.Length);
        foreach (var func in CoroutineLibrary.Instance.Functions)
        {
            coroutine[func.Name] = func.Func;
        }

        globalState.Environment["coroutine"] = coroutine;
        globalState.LoadedModules["coroutine"] = coroutine;
    }

    public static void OpenIOLibrary(this LuaState state)
    {
        var globalState = state.GlobalState;
        LuaTable io = new(0, IOLibrary.Instance.Functions.Length);
        foreach (var func in IOLibrary.Instance.Functions)
        {
            io[func.Name] = func.Func;
        }

        var registry = globalState.Registry;
        var standardIO = globalState.Platform.StandardIO;
        var metatable = globalState.FileHandleMetatable;
        LuaValue stdin = new(new FileHandle(standardIO.Input, metatable));
        LuaValue stdout = new(new FileHandle(standardIO.Output, metatable));
        LuaValue stderr = new(new FileHandle(standardIO.Error, metatable));
        registry["_IO_input"] = stdin;
        registry["_IO_output"] = stdout;
        io["stdin"] = stdin;
        io["stdout"] = stdout;
        io["stderr"] = stderr;

        globalState.Environment["io"] = io;
        globalState.LoadedModules["io"] = io;
    }

    public static void OpenMathLibrary(this LuaState state)
    {
        var globalState = state.GlobalState;
        globalState.Environment[MathematicsLibrary.RandomInstanceKey] = new(
            new MathematicsLibrary.RandomUserData(new())
        );

        LuaTable math = new(0, MathematicsLibrary.Instance.Functions.Length);
        foreach (var func in MathematicsLibrary.Instance.Functions)
        {
            math[func.Name] = func.Func;
        }

        math["pi"] = Math.PI;
        math["huge"] = double.PositiveInfinity;

        globalState.Environment["math"] = math;
        globalState.LoadedModules["math"] = math;
    }

    public static void OpenModuleLibrary(this LuaState state)
    {
        var globalState = state.GlobalState;
        LuaTable package = new(0, 8);
        package["loaded"] = globalState.LoadedModules;
        package["preload"] = globalState.PreloadModules;
        var moduleLibrary = ModuleLibrary.Instance;
        LuaTable searchers = new();
        searchers[1] = new LuaFunction("preload", moduleLibrary.SearcherPreload);
        searchers[2] = new CSharpClosure("searcher_Lua", [package], moduleLibrary.SearcherLua);
        package["searchers"] = searchers;
        package["path"] = "?.lua";
        package["searchpath"] = moduleLibrary.SearchPathFunction;
        package["config"] = $"{Path.DirectorySeparatorChar}\n;\n?\n!\n-\n";
        globalState.Environment["package"] = package;
        globalState.LoadedModules["package"] = package;
        globalState.Environment["require"] = new CSharpClosure(
            "require",
            [package],
            moduleLibrary.Require
        );
    }

    public static void OpenOperatingSystemLibrary(this LuaState state)
    {
        var globalState = state.GlobalState;
        LuaTable os = new(0, OperatingSystemLibrary.Instance.Functions.Length);
        foreach (var func in OperatingSystemLibrary.Instance.Functions)
        {
            os[func.Name] = func.Func;
        }

        globalState.Environment["os"] = os;
        globalState.LoadedModules["os"] = os;
    }

    public static void OpenStringLibrary(this LuaState state)
    {
        var globalState = state.GlobalState;
        LuaTable @string = new(0, StringLibrary.Instance.Functions.Length);
        foreach (var func in StringLibrary.Instance.Functions)
        {
            @string[func.Name] = func.Func;
        }

        globalState.Environment["string"] = @string;
        globalState.LoadedModules["string"] = @string;

        // set __index
        LuaValue key = new("");
        if (!globalState.TryGetMetatable(key, out var metatable))
        {
            metatable = new();
            globalState.SetMetatable(key, metatable);
        }

        metatable[Metamethods.Index] = new LuaFunction(
            "index",
            (context, cancellationToken) =>
            {
                context.GetStringArgument(0);
                var key = context.GetArgument(1);
                return new(context.Return(@string[key]));
            }
        );
    }

    public static void OpenTableLibrary(this LuaState state)
    {
        var globalState = state.GlobalState;
        LuaTable table = new(0, TableLibrary.Instance.Functions.Length);
        foreach (var func in TableLibrary.Instance.Functions)
        {
            table[func.Name] = func.Func;
        }

        globalState.Environment["table"] = table;
        globalState.LoadedModules["table"] = table;
    }

    public static void OpenDebugLibrary(this LuaState state)
    {
        var globalState = state.GlobalState;
        LuaTable debug = new(0, DebugLibrary.Instance.Functions.Length);
        foreach (var func in DebugLibrary.Instance.Functions)
        {
            debug[func.Name] = func.Func;
        }

        globalState.Environment["debug"] = debug;
        globalState.LoadedModules["debug"] = debug;
    }

#if NFM_WORLD
    public static void OpenFixedMathLibrary(this LuaState state)
    {
        var globalState = state.GlobalState;
        var lib = FixedMathLibrary.Instance;

        // Register global constructors
        globalState.Environment["fixed64"] = new LuaFunction(
            "fixed64", lib.Fixed64Constructor);
        globalState.Environment["fixed64vector3"] = new LuaFunction(
            "fixed64vector3", lib.Fixed64Vector3Constructor);
        globalState.Environment["f64angle"] = new LuaFunction(
            "f64angle", lib.AngleConstructor);
        globalState.Environment["f64euler"] = new LuaFunction(
            "f64euler", lib.EulerConstructor);

        // Register fixed64vec3 sub-table
        LuaTable vec3 = new(0, lib.VectorFunctions.Length);
        foreach (var func in lib.VectorFunctions)
        {
            vec3[func.Name] = func.Func;
        }

        globalState.Environment["fixed64vec3"] = vec3;
        globalState.LoadedModules["fixed64vec3"] = vec3;

        // Register f64anglelib sub-table
        LuaTable angleLib = new(0, lib.AngleFunctions.Length);
        foreach (var func in lib.AngleFunctions)
        {
            angleLib[func.Name] = func.Func;
        }

        globalState.Environment["f64anglelib"] = angleLib;
        globalState.LoadedModules["f64anglelib"] = angleLib;

        // Register f64eulerlib sub-table
        LuaTable eulerLib = new(0, lib.EulerFunctions.Length);
        foreach (var func in lib.EulerFunctions)
        {
            eulerLib[func.Name] = func.Func;
        }

        globalState.Environment["f64eulerlib"] = eulerLib;
        globalState.LoadedModules["f64eulerlib"] = eulerLib;

        // Register f64math sub-table
        LuaTable f64math = new(0, lib.MathFunctions.Length);
        foreach (var func in lib.MathFunctions)
        {
            f64math[func.Name] = func.Func;
        }

        f64math["minValue"] = (LuaValue)Fixed64.MinValue;
        f64math["maxValue"] = (LuaValue)Fixed64.MaxValue;
        f64math["pi"] = (LuaValue)FixedMath.PI;
        f64math["halfpi"] = (LuaValue)FixedMath.PiOver2;
        f64math["twopi"] = (LuaValue)FixedMath.TwoPI;

        globalState.Environment["f64math"] = f64math;
        globalState.LoadedModules["f64math"] = f64math;

        // ---- Set up metatables with __index for field access ----

        // fixed64: .raw → long rawValue cast to double
        {
            LuaValue key = default(Fixed64);
            if (!globalState.TryGetMetatable(key, out var mt))
            {
                mt = new();
                globalState.SetMetatable(key, mt);
            }
            mt[Metamethods.Index] = new LuaFunction("__index", (context, ct) =>
            {
                var self = context.GetArgument(0).ReadAsFixed64();
                var field = context.GetArgument<string>(1);
                if (field == "raw")
                {
                    return new(context.Return((double)self.rawValue));
                }
                return new(context.Return(default(LuaValue)));
            });
        }

        // fixed64vector3: .x, .y, .z → Fixed64
        {
            LuaValue key = default(Vector3d);
            if (!globalState.TryGetMetatable(key, out var mt))
            {
                mt = new();
                globalState.SetMetatable(key, mt);
            }
            mt[Metamethods.Index] = new LuaFunction("__index", (context, ct) =>
            {
                var self = context.GetArgument(0).ReadAsF64Vector3();
                var field = context.GetArgument<string>(1);
                return field switch
                {
                    "x" => new(context.Return((LuaValue)self.X)),
                    "y" => new(context.Return((LuaValue)self.Y)),
                    "z" => new(context.Return((LuaValue)self.Z)),
                    _ => new(context.Return(default(LuaValue))),
                };
            });
        }

        // f64angle: .deg, .rad → Fixed64
        {
            LuaValue key = default(f64AngleSingle);
            if (!globalState.TryGetMetatable(key, out var mt))
            {
                mt = new();
                globalState.SetMetatable(key, mt);
            }
            mt[Metamethods.Index] = new LuaFunction("__index", (context, ct) =>
            {
                var self = context.GetArgument(0).ReadAsF64Angle();
                var field = context.GetArgument<string>(1);
                return field switch
                {
                    "deg" => new(context.Return((LuaValue)self.Degrees)),
                    "rad" => new(context.Return((LuaValue)self.Radians)),
                    _ => new(context.Return(default(LuaValue))),
                };
            });
        }

        // f64euler: .pitch, .yaw, .roll → f64angle
        {
            LuaValue key = default(f64Euler);
            if (!globalState.TryGetMetatable(key, out var mt))
            {
                mt = new();
                globalState.SetMetatable(key, mt);
            }
            mt[Metamethods.Index] = new LuaFunction("__index", (context, ct) =>
            {
                var self = context.GetArgument(0).ReadAsF64Euler();
                var field = context.GetArgument<string>(1);
                return field switch
                {
                    "pitch" => new(context.Return((LuaValue)self.Pitch)),
                    "yaw" => new(context.Return((LuaValue)self.Yaw)),
                    "roll" => new(context.Return((LuaValue)self.Roll)),
                    _ => new(context.Return(default(LuaValue))),
                };
            });
        }
    }

#endif

    public static void OpenStandardLibraries(this LuaState state)
    {
        state.OpenBasicLibrary();
        state.OpenBitwiseLibrary();
        state.OpenCoroutineLibrary();
        state.OpenIOLibrary();
        state.OpenMathLibrary();
        state.OpenModuleLibrary();
        state.OpenOperatingSystemLibrary();
        state.OpenStringLibrary();
        state.OpenTableLibrary();
        state.OpenDebugLibrary();
#if NFM_WORLD
        state.OpenFixedMathLibrary();
#endif
    }
}
