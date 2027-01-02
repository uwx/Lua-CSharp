using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Runtime.CompilerServices;
#if NFM_WORLD
using FixedMathSharp;
using NFMWorldLibrary.FixedMath;
#endif
using Lua.Internal;
using Lua.Internal.CompilerServices;

// ReSharper disable MethodHasAsyncOverload

// ReSharper disable InconsistentNaming

namespace Lua.Runtime;

[SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly")]
public static partial class LuaVirtualMachine
{
    class VirtualMachineExecutionContext : IPoolNode<VirtualMachineExecutionContext>
    {
        // Contexts are only ever used by one thread at a time, so an idle list per thread needs no
        // atomics. (The global LinkedPool costs two interlocked exchanges per closure call.)
        [ThreadStatic]
        static VirtualMachineExecutionContext? idleContexts;

        [ThreadStatic]
        static int idleContextCount;

        const int MaxIdleContexts = 16;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static VirtualMachineExecutionContext Get(
            LuaState state,
            in CallStackFrame frame,
            CancellationToken cancellationToken
        )
        {
            var executionContext = idleContexts;
            if (executionContext is null)
            {
                executionContext = new();
            }
            else
            {
                idleContexts = executionContext.nextNode;
                executionContext.nextNode = null;
                idleContextCount--;
            }

            executionContext.Init(state, frame, cancellationToken);
            return executionContext;
        }

        void Init(LuaState state, in CallStackFrame frame, CancellationToken cancellationToken)
        {
            Stack = state.Stack;
            State = state;
            Push(frame);
            InitialArgumentBase = frame.Base - frame.VariableArgumentCount;
            CancellationToken = cancellationToken;
            Instruction = default;
            PostOperation = PostOperationType.None;
            BaseCallStackCount = state.CallStackFrameCount;
            LastHookPc = -1;
            LastDebugPc = -1;
            Task = default;
            NextIteratorTable = null;
            NextIteratorSlot = -1;
        }

        public LuaGlobalState GlobalState => State.GlobalState;

        public LuaStack Stack = default!;
        public LuaClosure LuaClosure = default!;
        public LuaState State = default!;

        public Prototype Prototype => LuaClosure.Proto;

        public int FrameBase;
        public int InitialArgumentBase;
        public int VariableArgumentCount;
        public CancellationToken CancellationToken;
        public int Pc;
        public Instruction Instruction;
        public int CurrentReturnFrameBase;
        public ValueTask<int> Task;
        public int LastHookPc;
        public int LastDebugPc = -1;
        public LuaDebugCode? DebugCode;
        public LuaDebugCode? PreviousDebugCode;

        (Prototype? Prototype, int Pc, bool IsTailCall) previousNativeTailCaller;
        bool hasNativeTailCaller;

        /// <summary>
        /// One-entry traversal cursor for the builtin <c>next</c> fast path in
        /// <see cref="TForCall"/>: the table of the loop being stepped and the string-dictionary
        /// slot its control key occupies. Lets the next step resume the walk without
        /// re-hashing the key. Only ever set from a lookup on that table, and validated
        /// against the slot's current contents before use.
        /// </summary>
        public LuaTable? NextIteratorTable;
        public int NextIteratorSlot;

        public bool IsTopLevel => BaseCallStackCount == State.CallStackFrameCount;

        public int BaseCallStackCount;

        public PostOperationType PostOperation;

        VirtualMachineExecutionContext? nextNode;

        ref VirtualMachineExecutionContext? IPoolNode<VirtualMachineExecutionContext>.NextNode =>
            ref nextNode;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Pop(Instruction instruction, int frameBase)
        {
            var count = instruction.B - 1;
            var src = instruction.A + frameBase;
            if (count == -1)
            {
                count = Stack.Count - src;
            }

            return PopFromBuffer(src, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool PopFromBuffer(int src, int srcCount)
        {
            var result = Stack.GetBuffer().Slice(src, srcCount);
            Re:
            var frames = State.GetCallStackFrames();
            if (frames.Length == BaseCallStackCount)
            {
                var returnBase = frames[^1].ReturnBase;
                if (src != returnBase)
                {
                    MemoryMarshalEx.CopyValues(result, Stack.GetBuffer()[returnBase..]);
                }

                Stack.PopUntil(returnBase + srcCount);
                return false;
            }

            ref readonly var frame = ref frames[^1];
            Pc = frame.CallerInstructionIndex;
            State.LastPc = Pc;
            ref readonly var lastFrame = ref frames[^2];
            LuaClosure = Unsafe.As<LuaClosure>(lastFrame.Function);
            LastDebugPc = Pc;
            CurrentReturnFrameBase = frame.ReturnBase;
            var callInstruction = Prototype.Code[Pc];
            if (callInstruction.OpCode == OpCode.TailCall)
            {
                State.PopCallStackFrame();
                goto Re;
            }

            FrameBase = lastFrame.Base;
            VariableArgumentCount = lastFrame.VariableArgumentCount;

            var argumentBase = frame.Base - frame.VariableArgumentCount;
            var opCode = callInstruction.OpCode;
            if (opCode is OpCode.Eq or OpCode.Lt or OpCode.Le)
            {
                var compareResult = srcCount > 0 && result[0].ToBoolean();
                if ((frame.Flags & CallStackFrameFlags.ReversedLe) != 0)
                {
                    compareResult = !compareResult;
                }

                if (compareResult != (callInstruction.A == 1))
                {
                    Pc++;
                }

                State.PopCallStackFrameWithStackPop(argumentBase);
                return true;
            }

            var target = callInstruction.A + FrameBase;
            var targetCount = result.Length;
            switch (opCode)
            {
                case OpCode.Call:
                {
                    var c = callInstruction.C;
                    if (c != 0)
                    {
                        targetCount = c - 1;
                    }

                    break;
                }
                case OpCode.TForCall:
                    target += 3;
                    targetCount = callInstruction.C;
                    break;
                case OpCode.Self:
                    Stack.Get(target) = result.Length == 0 ? LuaValue.Nil : result[0];
                    State.PopCallStackFrameWithStackPop(target + 2);
                    return true;
                case OpCode.SetTable or OpCode.SetTabUp:
                    target = argumentBase;
                    targetCount = 0;
                    break;
                // Other opcodes has one result
                default:
                    Stack.Get(target) = result.Length == 0 ? LuaValue.Nil : result[0];
                    State.PopCallStackFrameWithStackPop(Math.Max(target + 1, argumentBase));
                    return true;
            }

            Stack.EnsureCapacity(target + targetCount);
            if (0 < targetCount && src != target)
            {
                if (targetCount < result.Length)
                {
                    result = result.Slice(0, targetCount);
                }

                MemoryMarshalEx.CopyValues(result, Stack.GetBuffer().Slice(target, targetCount));
            }

            Stack.PopUntil(target + Math.Min(targetCount, srcCount));
            Stack.NotifyTop(target + targetCount);
            State.PopCallStackFrame();
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Push(in CallStackFrame frame)
        {
            Pc = -1;
            LastDebugPc = -1;
            LuaClosure = (LuaClosure)frame.Function;
            FrameBase = frame.Base;
            CurrentReturnFrameBase = frame.ReturnBase;
            VariableArgumentCount = frame.VariableArgumentCount;
            Stack.PopUntil(FrameBase + LuaClosure.Proto.MaxStackSize);
        }

        public void PopOnTopCallStackFrames()
        {
            var count = State.CallStackFrameCount;
            if (count == BaseCallStackCount)
            {
                return;
            }

            State.PopCallStackFrameUntil(BaseCallStackCount);
        }

        public void RecordNativeTailCaller(bool callerWasTailCalled)
        {
            // A reentrant VM context must give the outer native callee its call site back.
            if (!hasNativeTailCaller)
            {
                previousNativeTailCaller = State.LastNativeTailCaller;
                hasNativeTailCaller = true;
            }
            State.LastNativeTailCaller = (State.LastCallerPrototype, Pc, callerWasTailCalled);
        }

        bool ExecutePostOperation(
            int varArgs,
            PostOperationType postOperation,
            CallStackFrameFlags flags
        )
        {
            var stackCount = Stack.Count;
            var resultsSpan = Stack.AsSpan()[CurrentReturnFrameBase..];
            var lastTop = CurrentReturnFrameBase - varArgs;
            switch (postOperation)
            {
                case PostOperationType.InstructionHook:
                    // Instruction hooks store the original top in ReturnBase, even
                    // when their argument registers move to accommodate varargs.
                    Stack.PopUntil(CurrentReturnFrameBase);
                    break;
                case PostOperationType.DiscardResults:
                    Stack.PopUntil(lastTop);
                    break;
                case PostOperationType.SetResult:
                    var RA = Instruction.A + FrameBase;
                    Stack.Get(RA) =
                        stackCount > CurrentReturnFrameBase
                            ? Stack.Get(CurrentReturnFrameBase)
                            : LuaValue.Nil;
                    Stack.NotifyTop(RA + 1);
                    Stack.PopUntil(Math.Max(RA + 1, lastTop));
                    break;
                case PostOperationType.TForCall:
                    TForCallPostOperation(this);
                    break;
                case PostOperationType.Call:
                    CallPostOperation(this);
                    break;
                case PostOperationType.TailCall:
                    if (
                        !PopFromBuffer(CurrentReturnFrameBase, Stack.Count - CurrentReturnFrameBase)
                    )
                    {
                        return false;
                    }

                    break;
                case PostOperationType.Return:
                    PostOperation = PostOperationType.None;
                    return Pop(Instruction, FrameBase);
                case PostOperationType.Self:
                    SelfPostOperation(this, lastTop, resultsSpan);
                    break;
                case PostOperationType.Compare:
                    ComparePostOperation(this, lastTop, resultsSpan, flags);
                    break;
            }

            return true;
        }

        /// <summary>
        /// Drives this closure's instruction dispatch.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>Threading invariant that every opcode handler must uphold.</b> Handlers do not await
        /// their own pending work; they park it in <see cref="Task"/> and return <c>false</c>, and
        /// this loop awaits it. That means a handler's task is already live -- and can already be
        /// running its continuation on a thread-pool thread -- while the dispatching thread is
        /// still unwinding out of <see cref="MoveNext"/> and has not yet reached
        /// <c>await Task</c>. Two threads are genuinely executing against one
        /// <see cref="LuaState"/> for the width of that window. This is not hypothetical: a
        /// re-entrancy guard over <c>MoveNext</c> and the resume block below observes it several
        /// times per full test-suite run, always in the same shape (the dispatching thread inside
        /// <c>MoveNext</c>, a thread-pool thread inside a nested closure's resume block).
        /// </para>
        /// <para>
        /// What makes that safe is an invariant, not a lock: <b>once a handler has created its
        /// task, it must not touch anything the task can also touch</b> -- not
        /// <see cref="LuaState.Stack"/>, not the call stack, and not the fields of this context.
        /// Every handler therefore finishes its stack and frame bookkeeping and writes
        /// <see cref="PostOperation"/> *before* the call that produces the task, and afterwards
        /// writes only <see cref="Task"/> (which no task ever reads) and its own locals.
        /// </para>
        /// <para>
        /// <see cref="Concat(VirtualMachineExecutionContext)"/> is the one handler where this is
        /// delicate, because its pending task is an async helper that closes over *this* context
        /// rather than running against a nested context of its own. It used to write
        /// <see cref="PostOperation"/> after starting that task, which raced the resume code below
        /// into popping a frame belonging to the caller and collapsing the call stack. Adding a
        /// handler that awaits or mutates shared state after creating its task would reintroduce
        /// the same class of bug, silently and rarely.
        /// </para>
        /// </remarks>
        [AsyncMethodBuilder(typeof(LightAsyncValueTaskMethodBuilder<>))]
        public async ValueTask<int> ExecuteClosureAsyncImpl()
        {
            var returnFrameBase = CurrentReturnFrameBase;
            var toCatchFlag = false;
            try
            {
                while (MoveNext(this))
                {
                    toCatchFlag = true;
                    if (!Task.IsCompleted && State.IsSyncExecution)
                    {
                        ThrowAttemptedToYieldDuringSyncExecution(State);
                    }

                    await Task;
                    Task = default;

                    // A Concat that suspended can only have suspended inside its metamethod call,
                    // and its dispatcher sets DontPop before creating that task, so seeing None
                    // here means the value was overwritten after the task had started. The
                    // per-instruction hook and the debugger legitimately suspend with their own
                    // operation while Instruction is still the Concat.
                    Debug.Assert(
                        Instruction.OpCode != OpCode.Concat
                            || PostOperation != PostOperationType.None,
                        "Concat resumed with PostOperation == None: DontPop was "
                            + "overwritten, and the frame pop below will collapse the call stack."
                    );

                    if (PostOperation == PostOperationType.Debugger)
                    {
                        // Dispatch the saved instruction without counting or firing its Lua hook twice.
                        if (State.HookCount != 0)
                            State.HookCount++;
                        LastHookPc = Pc + 1;
                        toCatchFlag = false;
                        ThrowIfCancellationRequested();
                        continue;
                    }
                    ref readonly var frame = ref State.GetCurrentFrame();
                    CurrentReturnFrameBase = frame.ReturnBase;
                    var variableArgumentCount = frame.VariableArgumentCount;
                    var frameFlags = frame.Flags;
                    if (
                        PostOperation
                        is not (
                            PostOperationType.TailCall
                            or PostOperationType.Return
                            or PostOperationType.DontPop
                        )
                    )
                    {
                        State.PopCallStackFrame();
                    }

                    if (!ExecutePostOperation(variableArgumentCount, PostOperation, frameFlags))
                    {
                        break;
                    }

                    toCatchFlag = false;

                    ThrowIfCancellationRequested();
                }

                return State.Stack.Count - returnFrameBase;
            }
            catch (Exception e)
                when (State.ErrorHandlerIndex != 0 && e is not OperationCanceledException)
            {
                var exception = await State.HandleErrorAsync(e, CancellationToken);
                State.CloseUpValues(InitialArgumentBase);
                PopOnTopCallStackFrames();
                throw exception;
            }
            catch (Exception e)
            {
                Exception exception = e;
                if (
                    toCatchFlag
                    && e is not (LuaRuntimeException or LuaCanceledException)
                    && PostOperation != PostOperationType.Return
                )
                {
                    exception = e is OperationCanceledException cancelled
                        ? new LuaCanceledException(
                            State,
                            State.GetCancellationOrigin(cancelled.CancellationToken),
                            e
                        )
                        : new LuaRuntimeException(State, e);
                }
                State.CloseUpValues(InitialArgumentBase);
                PopOnTopCallStackFrames();
                if (!ReferenceEquals(exception, e))
                    throw exception;
                throw;
            }
            finally
            {
                if (hasNativeTailCaller)
                {
                    State.LastNativeTailCaller = previousNativeTailCaller;
                    previousNativeTailCaller = default;
                    hasNativeTailCaller = false;
                }
                Stack = null!;
                State = null!;
                LuaClosure = null!;
                DebugCode = null;
                PreviousDebugCode = null;
                NextIteratorTable = null;
                Task = default;
                CancellationToken = default;
                if (idleContextCount < MaxIdleContexts)
                {
                    nextNode = idleContexts;
                    idleContexts = this;
                    idleContextCount++;
                }
            }

            static void ThrowAttemptedToYieldDuringSyncExecution(LuaState state)
            {
                throw new LuaYieldException(
                    state,
                    "attempt to yield during synchronous execution"
                );
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ThrowIfCancellationRequested()
        {
            if (!CancellationToken.IsCancellationRequested)
            {
                return;
            }

            Throw();

            void Throw()
            {
                GetstateWithCurrentPc(this).ThrowIfCancellationRequested(CancellationToken);
            }
        }
    }

    enum PostOperationType
    {
        None,
        InstructionHook,
        DiscardResults,
        SetResult,
        TForCall,
        Call,
        TailCall,
        Return,
        Self,
        Compare,
        DontPop,
        Debugger,
    }

    internal static ValueTask<int> ExecuteClosureAsync(
        LuaState state,
        CancellationToken cancellationToken
    )
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new LuaStackOverflowException();
        }

        ref readonly var frame = ref state.GetCurrentFrame();

        var context = VirtualMachineExecutionContext.Get(state, in frame, cancellationToken);

        return context.ExecuteClosureAsyncImpl();
    }

    static bool DummyHooksActive;

    static bool MoveNext(VirtualMachineExecutionContext context)
    {
        try
        {
            // This is a label to restart the execution when new function is called or restarted
            Restart:
            var debugger = Volatile.Read(ref context.GlobalState.Debugger);
            {
                // Alternating between two prototypes (a caller and its callee) is the common case,
                // so keep the previous execution copy and reuse it instead of asking the session
                // on every entry and return.
                var current = context.DebugCode;
                var prototype = context.Prototype;
                if (
                    current == null
                    || current.Prototype != prototype
                    || current.Identity != debugger?.Identity
                )
                {
                    var previous = context.PreviousDebugCode;
                    if (
                        previous != null
                        && previous.Prototype == prototype
                        && previous.Identity == debugger?.Identity
                    )
                    {
                        context.DebugCode = previous;
                        context.PreviousDebugCode = current;
                    }
                    else
                    {
                        context.PreviousDebugCode = current;
                        context.DebugCode = debugger?.GetExecutionCode(prototype);
                    }
                }
            }
            ref var instructionsHead = ref context.DebugCode != null
                ? ref context.DebugCode.Code[0]
                : ref Unsafe.AsRef(in context.Prototype.Code[0]);
            var frameBase = context.FrameBase;
            var stack = context.Stack;
            stack.EnsureCapacity(frameBase + context.Prototype.MaxStackSize);
            // HeadRef, not element 0: a prototype with no constants has an empty constant span, and this
            // is the base of an indexed walk, not an access (see MemoryMarshalEx.UnsafeHeadRef).
            ref var constHead = ref MemoryMarshalEx.UnsafeHeadRef(context.Prototype.Constants);
            // Fast path: skip all per-instruction hook bookkeeping when no count/line
            // hooks are installed. This is a ref so sethook()/removehook() mid-execution
            // still take effect immediately.
            ref var hooksActive = ref context.State.IsInHook
                ? ref DummyHooksActive
                : ref context.State.HooksEnabled;
            goto Loop;

            LineHook:
            {
                context.LastHookPc = context.Pc;
                if (ExecutePerInstructionHook(context))
                {
                    {
                        context.PostOperation = PostOperationType.InstructionHook;
                        return true;
                    }
                }

                --context.Pc;
            }

            Loop:
            Instruction instruction;
            if (context.PostOperation == PostOperationType.Debugger)
            {
                context.PostOperation = PostOperationType.None;
                context.Pc++;
                instruction = context.Instruction;
            }
            else
            {
                instruction = Unsafe.Add(ref instructionsHead, ++context.Pc);
            }

            for (; ; instruction = Unsafe.Add(ref instructionsHead, ++context.Pc))
            {
                context.Instruction = instruction;
                LuaVmDiagnostics.CountInstruction();
                if (hooksActive)
                {
                    // Read through the state rather than from refs like hooksActive: those would
                    // occupy registers, or be reloaded from the stack, on every instruction.
                    var state = context.State;
                    if (
                        --state.HookCount == 0
                        || (state.IsLineHookEnabled && context.Pc != context.LastHookPc)
                    )
                    {
                        goto LineHook;
                    }

                    context.LastHookPc = -1;
                }

                Dispatch:
                var iA = instruction.A;
                var opCode = instruction.OpCode;
                switch (opCode)
                {
                    case OpCode.Move:
                        OpMove(stack, frameBase, iA, instruction);
                        continue;
                    case OpCode.LoadK:
                        OpLoadK(stack, iA, frameBase, ref constHead, instruction);
                        continue;
                    case OpCode.LoadKX:
                        OpLoadKX(context, stack, iA, frameBase, ref constHead, ref instructionsHead);
                        continue;
                    case OpCode.LoadBool:
                        OpLoadBool(context, stack, iA, frameBase, instruction);
                        continue;
                    case OpCode.LoadBuiltin:
                        OpLoadBuiltin(context, stack, iA, frameBase, instruction);
                        continue;
                    case OpCode.LoadNil:
                        int ra1;
                        OpLoadNil(iA, frameBase, instruction, stack);
                        continue;
                    case OpCode.GetUpVal:
                        OpGetUpVal(context, stack, iA, frameBase, instruction);
                        continue;
                    case OpCode.GetTabUp:
                    case OpCode.GetTable:
                        if (OpGetTable(context, stack, frameBase, ref constHead, instruction, out var doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.GetImport:
                        if (OpGetImport(context, stack, frameBase, ref constHead, ref instructionsHead, instruction, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.DupTable:
                        OpDupTable(context, stack, iA, frameBase, ref instructionsHead);
                        continue;
                    case OpCode.SetTabUp:
                    case OpCode.SetTable:
                        if (OpSetTable(context, stack, frameBase, ref constHead, instruction, opCode, iA, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.SetUpVal:
                        OpSetUpVal(context, instruction, stack, iA, frameBase);
                        continue;
                    case OpCode.NewTable:
                        OpNewTable(stack, iA, frameBase, instruction);
                        continue;
                    case OpCode.Self:
                        if (OpSelf(context, stack, frameBase, ref constHead, instruction, iA, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.Add:
                        if (OpBinaryArith<BinaryArithAdd>(context, stack, frameBase, ref constHead, instruction, iA, opCode, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.Sub:
                        if (OpBinaryArith<BinaryArithSub>(context, stack, frameBase, ref constHead, instruction, iA, opCode, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.Mul:
                        if (OpBinaryArith<BinaryArithMul>(context, stack, frameBase, ref constHead, instruction, iA, opCode, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.Div:
                        if (OpBinaryArith<BinaryArithDiv>(context, stack, frameBase, ref constHead, instruction, iA, opCode, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.Mod:
                        if (OpBinaryArith<BinaryArithMod>(context, stack, frameBase, ref constHead, instruction, iA, opCode, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.Pow:
                        if (OpBinaryArith<BinaryArithPow>(context, stack, frameBase, ref constHead, instruction, iA, opCode, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.IDiv:
                        if (OpBinaryArith<BinaryArithIDiv>(context, stack, frameBase, ref constHead, instruction, iA, opCode, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.Unm:
                        if (OpUnaryArith(context, stack, frameBase, instruction, iA, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.Not:
                        OpNot(stack, frameBase, iA, instruction);
                        continue;
                    case OpCode.Len:
                        if (OpLen(context, stack, frameBase, instruction, iA, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.Concat:
                        Markers.Concat();
                        if (Concat(context))
                        {
                            // if (doRestart) goto Restart;
                            continue;
                        }

                        return true;
                    case OpCode.Jmp:
                        OpJmp(context, instruction, iA, frameBase);
                        continue;
                    case OpCode.Eq:
                        if (OpEq(context, stack, frameBase, ref constHead, instruction, iA, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.Lt:
                        if (OpBinaryCmp<BinaryCmpLt>(context, stack, frameBase, ref constHead, instruction, opCode, iA, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.Le:
                        if (OpBinaryCmp<BinaryCmpLe>(context, stack, frameBase, ref constHead, instruction, opCode, iA, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.JmpIfEqK:
                    case OpCode.JmpIfNeK:
                        OpJmpIf(context, ref instructionsHead, stack, iA, frameBase, ref constHead, opCode, instruction);
                        continue;
                    case OpCode.Test:
                        OpTest(context, stack, iA, frameBase, instruction);
                        continue;
                    case OpCode.TestSet:
                        OpTestSet(context, stack, instruction, frameBase, iA);
                        continue;
                    case OpCode.Call:
                        Markers.Call();
                        if (Call(context, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.TailCall:
                        Markers.TailCall();
                        if (TailCall(context, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            if (context.IsTopLevel)
                            {
                                goto End;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.Return:
                        Markers.Return();
                        context.State.CloseUpValues(frameBase);
                        if (
                            context.State.IsReturnHookEnabled
                            && !context.State.IsInHook
                            && ExecuteReturnHook(context)
                        )
                            return true;
                        if (context.Pop(instruction, frameBase))
                        {
                            goto Restart;
                        }

                        goto End;
                    case OpCode.ForLoop:
                        OpForLoop(context, stack, iA, frameBase, instruction);
                        continue;
                    case OpCode.ForPrep:
                        if (OpForPrep(context, stack, iA, frameBase, instruction))
                            return true;
                        // Track an untrapped initial header so its first backward jump is a line event.
                        if (
                            context.DebugCode != null
                            && (uint)(context.Pc + 1) < (uint)context.DebugCode.Code.Length
                            && Unsafe.Add(ref instructionsHead, context.Pc + 1).OpCode
                                == OpCode.ForLoop
                        )
                            context.LastDebugPc = context.Pc + 1;
                        continue;
                    case OpCode.TForCall:
                        Markers.TForCall();

                        if (TForCall(context, out doRestart))
                        {
                            if (doRestart)
                            {
                                goto Restart;
                            }

                            continue;
                        }

                        return true;
                    case OpCode.TForLoop:
                        Markers.TForLoop();
                        ref var forState = ref stack.Get(iA + frameBase + 1);

                        if (forState.Type is not LuaValueType.Nil)
                        {
                            Unsafe.Add(ref forState, -1) = forState;
                            context.Pc += instruction.SBx;
                        }

                        continue;
                    case OpCode.SetList:
                        Markers.SetList();
                        SetList(context);
                        continue;
                    case OpCode.Closure:
                        Markers.Closure();

                        ra1 = iA + frameBase + 1;
                        stack.EnsureCapacity(ra1);
                        stack.Get(ra1 - 1) = new LuaClosure(
                            context.State,
                            context.Prototype.ChildPrototypes[instruction.Bx],
                            context.LuaClosure,
                            frameBase
                        );
                        stack.NotifyTop(ra1);

                        continue;
                    case OpCode.VarArg:
                        Markers.VarArg();

                        VarArg(context);

                        [MethodImpl(MethodImplOptions.NoInlining)]
                        static void VarArg(VirtualMachineExecutionContext context)
                        {
                            var instruction = context.Instruction;
                            var iA = instruction.A;
                            var frameBase = context.FrameBase;
                            var frameVariableArgumentCount = context.VariableArgumentCount;
                            var count =
                                instruction.B == 0 ? frameVariableArgumentCount : instruction.B - 1;
                            var ra = iA + frameBase;
                            var stack = context.Stack;
                            stack.EnsureCapacity(ra + count);
                            ref var stackHead = ref stack.Get(0);
                            for (var i = 0; i < count; i++)
                            {
                                Unsafe.Add(ref stackHead, ra + i) =
                                    frameVariableArgumentCount > i
                                        ? Unsafe.Add(
                                            ref stackHead,
                                            frameBase - (frameVariableArgumentCount - i)
                                        )
                                        : default;
                            }

                            stack.NotifyTop(ra + count);
                        }

                        continue;
                    default:
                        if (opCode == DebuggerBreakOpCode && context.DebugCode is { } code)
                        {
                            instruction = code.Prototype.Code[context.Pc];
                            if (instruction.OpCode == DebuggerBreakOpCode)
                            {
                                ThrowLuaNotImplementedException(context, instruction.OpCode);
                                return true;
                            }
                            context.Instruction = instruction;
                            if (code.Enabled && ExecuteDebuggerCheckpoint(context, code))
                                return true;
                            goto Dispatch;
                        }
                        ThrowLuaNotImplementedException(context, context.Instruction.OpCode);
                        return true;
                }
            }

            End:
            context.PostOperation = PostOperationType.None;
            return false;
        }
        catch (Exception e)
        {
            // The caller unwinds upvalues and frames once an error handler has seen them.
            if (
                e is not (LuaRuntimeException or LuaCanceledException)
                && context.PostOperation != PostOperationType.Return
            )
            {
                Exception newException = e is OperationCanceledException cancelled
                    ? new LuaCanceledException(
                        context.State,
                        context.State.GetCancellationOrigin(cancelled.CancellationToken),
                        e
                    )
                    : new LuaRuntimeException(context.State, e);
                throw newException;
            }

            throw;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool OpForPrep(VirtualMachineExecutionContext context, LuaStack stack, int iA, int frameBase,
        Instruction instruction)
    {
        Markers.ForPrep();
        ref var indexRef = ref stack.Get(iA + frameBase);

        // Integer fast path: all three control values are already integers,
        // so keep them Integer and iterate with long arithmetic (the loop
        // variable stays an integer; no double round-trip).
        if (
            indexRef.Type == LuaValueType.Integer
            && Unsafe.Add(ref indexRef, 1).Type == LuaValueType.Integer
            && Unsafe.Add(ref indexRef, 2).Type == LuaValueType.Integer
        )
        {
            indexRef =
                indexRef.ReadAsInt64()
                - Unsafe.Add(ref indexRef, 2).ReadAsInt64();
            stack.NotifyTop(iA + frameBase + 1);
            context.Pc += instruction.SBx;
            return false;
        }

        if (!indexRef.TryReadDouble(out var init))
        {
            ThrowLuaRuntimeException(
                context,
                "'for' initial value must be a number"
            );
            return true;
        }

        if (!Unsafe.Add(ref indexRef, 1).TryReadDouble(out var limitValue))
        {
            ThrowLuaRuntimeException(context, "'for' limit must be a number");
            return true;
        }

        if (!Unsafe.Add(ref indexRef, 2).TryReadDouble(out var step))
        {
            ThrowLuaRuntimeException(context, "'for' step must be a number");
            return true;
        }

        indexRef = init - step;
        // Normalize the control slots to Number (double) so ForLoop's
        // ReadAsDouble fast path works even when the bounds were
        // Integer literals (e.g. `for i = 1, #t`).
        Unsafe.Add(ref indexRef, 1) = limitValue;
        Unsafe.Add(ref indexRef, 2) = step;
        stack.NotifyTop(iA + frameBase + 1);
        context.Pc += instruction.SBx;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OpForLoop(VirtualMachineExecutionContext context, LuaStack stack, int iA, int frameBase,
        Instruction instruction)
    {
        Markers.ForLoop();

        ref var indexRef = ref stack.Get(iA + frameBase);

        // Integer fast path. ForPrep guarantees all control slots share a
        // type, so an Integer index implies Integer limit and step.
        if (indexRef.Type == LuaValueType.Integer)
        {
            var intLimit = Unsafe.Add(ref indexRef, 1).ReadAsInt64();
            var intStep = Unsafe.Add(ref indexRef, 2).ReadAsInt64();
            var intIndex = indexRef.ReadAsInt64() + intStep;

            if (intStep > 0 ? intIndex <= intLimit : intLimit <= intIndex)
            {
                context.Pc += instruction.SBx;
                indexRef = intIndex;
                Unsafe.Add(ref indexRef, 3) = intIndex;
                stack.NotifyTop(iA + frameBase + 4);
                context.ThrowIfCancellationRequested();
                return;
            }

            stack.NotifyTop(iA + frameBase + 1);
            return;
        }

        var limit = Unsafe.Add(ref indexRef, 1).ReadAsDouble();
        var step = Unsafe.Add(ref indexRef, 2).ReadAsDouble();
        var index = indexRef.ReadAsDouble() + step;

        if (step > 0 ? index <= limit : limit <= index)
        {
            context.Pc += instruction.SBx;
            indexRef = index;
            Unsafe.Add(ref indexRef, 3) = index;
            stack.NotifyTop(iA + frameBase + 4);
            context.ThrowIfCancellationRequested();
            return;
        }

        stack.NotifyTop(iA + frameBase + 1);
        return;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OpTestSet(VirtualMachineExecutionContext context, LuaStack stack, Instruction instruction,
        int frameBase, int iA)
    {
        Markers.TestSet();
        ref readonly var vb = ref stack.Get(instruction.B + frameBase);
        if (vb.ToBoolean() != (instruction.C == 1))
        {
            context.Pc++;
        }
        else
        {
            stack.GetWithNotifyTop(iA + frameBase) = vb;
        }

        return;
    }

    private static void OpTest(VirtualMachineExecutionContext context, LuaStack stack, int iA, int frameBase,
        Instruction instruction)
    {
        Markers.Test();
        if (stack.Get(iA + frameBase).ToBoolean() != (instruction.C == 1))
        {
            context.Pc++;
        }

        return;
    }

    private static void OpJmpIf(
        VirtualMachineExecutionContext context,
        ref Instruction instructionsHead,
        LuaStack stack,
        int iA,
        int frameBase,
        ref LuaValue constHead,
        OpCode opCode,
        Instruction instruction)
    {
        // Fused compare+branch for `x == <const>` / `x ~= <const>`: the
        // constant side's type (nil/bool/number/string, enforced at compile
        // time in EncodeComparison) means __eq is categorically unreachable
        // here regardless of the register's runtime type, so this is always a
        // raw LuaValue equality check -- no metamethod probe needed, unlike the
        // general Eq case above.
        //
        // instruction.SBx was fixed up (FixJump) against this instruction's OWN
        // pc, but consuming the following ExtraArg advances context.Pc by 1
        // first -- capture the main instruction's pc before that so the branch
        // target math matches what FixJump actually computed.
        var jmpIfKPc = context.Pc;
        var jmpIfKExtra = Unsafe.Add(ref instructionsHead, ++context.Pc).Ax;
        ref readonly var vb = ref stack.Get(iA + frameBase);
        // Low 8 bits: constant-pool index (guaranteed <= MaxIndexRK, 8 bits, by
        // EncodeComparison -- the fast path only fires when the constant already
        // fit an RK operand). High bits: an optional upvalue-close level, packed
        // in here (instead of this instruction's own A, which holds the compare
        // register) by PatchClose when this jump is used as a `break`/`goto`
        // that exits a scope with captured locals -- see PatchClose.
        ref readonly var vc = ref Unsafe.Add(ref constHead, jmpIfKExtra & 0xFF);
        if ((vb == vc) == (opCode == OpCode.JmpIfEqK))
        {
            // Only close on the branch actually being taken -- unlike plain
            // Jmp (always taken), this compare only exits the enclosing scope
            // when it fires; closing unconditionally would freeze captured
            // locals for a scope that's still active on the fall-through path.
            if (jmpIfKExtra >> 8 is var closeLevel and not 0)
            {
                context.State.CloseUpValues(frameBase + closeLevel - 1);
            }

            context.Pc = jmpIfKPc + instruction.SBx;
        }
    }

    interface IBinaryCmp
    {
        static abstract bool BOpI(long left, long right);
        static abstract bool BOpN(double left, double right);
#if NFM_WORLD
        static abstract bool BOpF64(Fixed64 left, Fixed64 right);
        static abstract bool BOpF64Angle(f64AngleSingle left, f64AngleSingle right);
#endif
        static abstract bool BOpS(string left, string right);
    }

    readonly struct BinaryCmpLt : IBinaryCmp
    {
        public static bool BOpI(long left, long right) => left < right;
        public static bool BOpN(double left, double right) => left < right;
#if NFM_WORLD
        public static bool BOpF64(Fixed64 left, Fixed64 right) => left < right;
        public static bool BOpF64Angle(f64AngleSingle left, f64AngleSingle right) => left < right;
#endif
        public static bool BOpS(string left, string right) => StringComparer.Ordinal.Compare(left, right) < 0;
    }

    readonly struct BinaryCmpLe : IBinaryCmp
    {
        public static bool BOpI(long left, long right) => left <= right;
        public static bool BOpN(double left, double right) => left <= right;
#if NFM_WORLD
        public static bool BOpF64(Fixed64 left, Fixed64 right) => left <= right;
        public static bool BOpF64Angle(f64AngleSingle left, f64AngleSingle right) => left <= right;
#endif
        public static bool BOpS(string left, string right) => StringComparer.Ordinal.Compare(left, right) <= 0;
    }

    private static bool OpBinaryCmp<TCmp>(VirtualMachineExecutionContext context, LuaStack stack, int frameBase,
        ref LuaValue constHead, Instruction instruction, OpCode opCode, int iA, out bool doRestart)
        where TCmp : struct, IBinaryCmp
    {
        Markers.Lt();
        Markers.Le();
        doRestart = false;

        ref var stackHead = ref stack.Get(frameBase);
        ref readonly var vb = ref RKB(ref stackHead, ref constHead, instruction);
        ref readonly var vc = ref RKC(ref stackHead, ref constHead, instruction);

        // Integer comparison fast path (no double round-trip).
        if (vb.Type == LuaValueType.Integer && vc.Type == LuaValueType.Integer)
        {
            var compareResult = TCmp.BOpI(vb.ReadAsInt64(), vc.ReadAsInt64());
            if (compareResult != (iA == 1))
            {
                context.Pc++;
            }

            return true;
        }

        if (vb.TryReadNumber(out var numB) && vc.TryReadNumber(out var numC))
        {
            var compareResult = TCmp.BOpN(numB, numC);
            if (compareResult != (iA == 1))
            {
                context.Pc++;
            }

            return true;
        }

#if NFM_WORLD
        // Fixed64 comparison (TryReadFixed64 converts Number → Fixed64)
        if (vb.TryReadFixed64(out var f64B) && vc.TryReadFixed64(out var f64C))
        {
            var compareResult = TCmp.BOpF64(f64B, f64C);
            if (compareResult != (iA == 1))
            {
                context.Pc++;
            }

            return true;
        }

        // f64AngleSingle comparison
        if (vb.TryReadFixed64Angle(out var angB) && vc.TryReadFixed64Angle(out var angC))
        {
            var compareResult = TCmp.BOpF64Angle(angB, angC);
            if (compareResult != (iA == 1))
            {
                context.Pc++;
            }

            return true;
        }
#endif

        if (vb.TryReadString(out var strB) && vc.TryReadString(out var strC))
        {
            var compareResult = TCmp.BOpS(strB, strC);
            if (compareResult != (iA == 1))
            {
                context.Pc++;
            }

            return true;
        }

        if (
            context.GlobalState.TryGetMetatable(vb, out _)
            || context.GlobalState.TryGetMetatable(vc, out _)
        )
        {
            if (
                ExecuteCompareOperationMetaMethod(
                    vb,
                    vc,
                    context,
                    opCode,
                    out doRestart
                )
            )
            {
                return true;
            }

            return false;
        }

        // Neither operand carries a metatable that could provide __lt/__le,
        // so the comparison is invalid — raise the same error the metamethod
        // path would have produced.
        LuaRuntimeException.AttemptInvalidOperation(
            GetstateWithCurrentPc(context),
            "compare",
            vb,
            vc
        );
        return false;
    }

    private static bool OpEq(VirtualMachineExecutionContext context, LuaStack stack, int frameBase, ref LuaValue constHead,
        Instruction instruction, int iA, out bool doRestart)
    {
        doRestart = false;
        
        Markers.Eq();

        ref var stackHead = ref stack.Get(frameBase);
        ref readonly var vb = ref RKB(ref stackHead, ref constHead, instruction);
        ref readonly var vc = ref RKC(ref stackHead, ref constHead, instruction);
        if (vb == vc)
        {
            if (iA != 1)
            {
                context.Pc++;
            }

            doRestart = false;
            return true;
        }

        // Lua 5.2 semantics: __eq is only consulted when both operands are
        // the same kind (table or userdata) and at least one carries a
        // metatable. Mixed-type and primitive comparisons are never equal via
        // a metamethod, so resolve them directly and skip the probe.
        if (
            vb.Type == vc.Type
            && vb.Type
                is LuaValueType.Table
                or LuaValueType.UserData
                or LuaValueType.UserData2
            && (
                context.GlobalState.TryGetMetatable(vb, out _)
                || context.GlobalState.TryGetMetatable(vc, out _)
            )
        )
        {
            if (
                ExecuteCompareOperationMetaMethod(
                    vb,
                    vc,
                    context,
                    OpCode.Eq,
                    out doRestart
                )
            )
            {
                return true;
            }

            return false;
        }

        if (iA == 1)
        {
            context.Pc++;
        }

        // Not equal and not metamethod-eligible (mismatched primitive types, e.g.) -- handled
        // synchronously, same as the vb==vc case above; must return true (continue the loop),
        // not false (which the caller reads as "suspend/restart needed", incorrectly halting
        // MoveNext on every unequal primitive comparison).
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OpJmp(VirtualMachineExecutionContext context, Instruction instruction, int iA, int frameBase)
    {
        Markers.Jmp();

        context.Pc += instruction.SBx;
        if (iA != 0)
        {
            context.State.CloseUpValues(frameBase + iA - 1);
        }

        context.ThrowIfCancellationRequested();
        return;
    }

    private static bool OpLen(VirtualMachineExecutionContext context, LuaStack stack, int frameBase,
        Instruction instruction, int iA, out bool doRestart)
    {
        Markers.Len();
        ref var stackHead = ref stack.FastGet(frameBase);
        ref readonly var vb = ref Unsafe.Add(ref stackHead, instruction.B);

        if (vb.TryReadString(out var str))
        {
            var ra1 = iA + frameBase + 1;
            Unsafe.Add(ref stackHead, iA) = str.Length;
            stack.NotifyTop(ra1);
            doRestart = false;
            return true;
        }

        // A table without a metatable has no __len, so its length is the array length.
        if (vb.Type is LuaValueType.Table && vb.TryReadTable(out var table) && table.Metatable is null)
        {
            Unsafe.Add(ref stackHead, iA) = table.ArrayLength;
            stack.NotifyTop(iA + frameBase + 1);
            doRestart = false;
            return true;
        }

        if (ExecuteUnaryOperationMetaMethod(vb, context, OpCode.Len, out doRestart))
        {
            return true;
        }

        return false;
    }

    private static bool OpSelf(VirtualMachineExecutionContext context, LuaStack stack, int frameBase, ref LuaValue constHead,
        Instruction instruction, int iA, out bool doRestart)
    {
        doRestart = false;
        Markers.Self();

        ref var stackHead = ref stack.FastGet(frameBase);
        var table = Unsafe.Add(ref stackHead, instruction.B);

        // SELF must save its receiver before __index can call, yield or reuse
        // stack slots. This also keeps self intact if lookup changes register B.
        Unsafe.Add(ref stackHead, iA + 1) = table;
        stack.NotifyTop(iA + frameBase + 2);

        if (table.TryReadTable(out var luaTable))
        {
            ref readonly var found = ref FindField(
                context,
                luaTable,
                ref stackHead,
                ref constHead,
                instruction.C
            );
            if (!Unsafe.IsNullRef(in found) && found.Type is not LuaValueType.Nil)
            {
                Unsafe.Add(ref stackHead, iA) = found;
                return true;
            }
        }

        return GetTableMissing(context, table, instruction, out doRestart);
    }

    private static bool OpGetTable(VirtualMachineExecutionContext context, LuaStack stack, int frameBase,
        ref LuaValue constHead, Instruction instruction, out bool doRestart)
    {
        Markers.GetTabUp();
        Markers.GetTable();

        ref var stackHead = ref stack.FastGet(frameBase);
        ref readonly var vb = ref instruction.OpCode == OpCode.GetTable
            ? ref Unsafe.Add(ref stackHead, instruction.B)
            : ref context.LuaClosure.GetUpValueRef(instruction.B);
        doRestart = false;
        if (vb.TryReadTable(out var luaTable))
        {
            var c = instruction.C;
            ref readonly var found = ref c < 256
                ? ref luaTable.FindIndexed(Unsafe.Add(ref stackHead, c))
                : ref FindField(context, luaTable, ref stackHead, ref constHead, c);
            if (!Unsafe.IsNullRef(in found) && found.Type is not LuaValueType.Nil)
            {
                stack.GetWithNotifyTop(instruction.A + frameBase) = found;
                return true;
            }
        }

        return GetTableMissing(context, vb, instruction, out doRestart);
    }

    /// <summary>
    /// Raw lookup of <c>RK(C)</c>. Constant string keys go through their prototype's
    /// <see cref="StringKey"/>, which saves hashing them.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ref readonly LuaValue FindField(
        VirtualMachineExecutionContext context,
        LuaTable table,
        ref LuaValue stackHead,
        ref LuaValue constHead,
        int c
    )
    {
        if (c < 256)
        {
            return ref table.FindValue(Unsafe.Add(ref stackHead, c));
        }

        ref var key = ref context.Prototype.ConstantKeys[c - 256];
        return ref key.Value is { } name
            ? ref table.FindString(name, key.Hash, ref key.Slot)
            : ref table.FindValue(Unsafe.Add(ref constHead, c - 256));
    }

    /// <summary>GETTABLE, GETTABUP and SELF once the raw lookup found nothing.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool GetTableMissing(
        VirtualMachineExecutionContext context,
        LuaValue table,
        Instruction instruction,
        out bool doRestart
    )
    {
        var stack = context.Stack;
        var c = instruction.C;
        LuaValue result;
        if (c >= 256)
        {
            ref var key = ref context.Prototype.ConstantKeys[c - 256];
            if (key.Value != null && TryGetInherited(table, ref key, out result))
            {
                doRestart = false;
                stack.GetWithNotifyTop(instruction.A + context.FrameBase) = result;
                return true;
            }
        }

        var keyValue =
            c >= 256 ? context.Prototype.Constants[c - 256] : stack.FastGet(context.FrameBase + c);
        if (!GetTableValueSlowPath(table, keyValue, context, out result, out doRestart))
        {
            return false;
        }

        if (!doRestart)
        {
            // A synchronous C# metamethod may have grown the stack buffer.
            stack.GetWithNotifyTop(instruction.A + context.FrameBase) = result;
        }

        return true;
    }

    /// <summary>
    /// Follows a chain of <c>__index</c> tables from <paramref name="value"/>, which does not have
    /// the key itself. False when the chain leaves plain tables, which is for the slow path.
    /// </summary>
    static bool TryGetInherited(in LuaValue value, ref StringKey key, out LuaValue result)
    {
        result = default;
        if (!value.TryReadTable(out var table))
        {
            return false;
        }

        for (var i = 0; i < 100; i++)
        {
            if (
                table.Metatable is not { } metatable
                || !metatable.TryGetValue(MetamethodKeys.Index, out var index)
            )
            {
                return true;
            }

            if (!index.TryReadTable(out table))
            {
                return false;
            }

            ref var found = ref table.FindString(key.Value!, key.Hash, ref key.Slot);
            if (!Unsafe.IsNullRef(ref found) && found.Type is not LuaValueType.Nil)
            {
                result = found;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Fused two-level import read, <c>R(A) := UpValue[B][RK(C)][Kst(extra)]</c> -- the
    /// <c>math.floor</c> / <c>M.nested.x</c> shape (see <see cref="OpCode.GetImport"/>).
    ///
    /// Fast-path-only, per the compiler-rewrite plan's Milestone 3 decision. Both levels are done
    /// as raw table reads -- the very same <see cref="FindField"/>
    /// <see cref="OpGetTable"/> uses, so this cannot succeed anywhere the unfused pair would have
    /// taken its own fast path, nor fail where it would have. On any miss it *rewrites itself in
    /// place* back into that pair (level 1's destination, level 2's table, and level 2's
    /// destination are all register A, so the rewrite is exact) and restarts at the same pc, which
    /// hands the rest of the work to the existing, proven machinery:
    /// <see cref="GetTableValueSlowPath"/>, <c>__index</c> chains, <see cref="CallGetTableFunc"/>'s
    /// restart/frame handling, <c>PostOperation</c>, and -- because the rewritten instructions are
    /// a real GetTabUp and a real GetTable -- the upvalue-vs-stack-register distinction in
    /// <c>ThrowInvalidOperationForNoIndex</c> and the exact "attempt to index" error text.
    ///
    /// The rewrite is permanent for this instruction, but permanently correct: the rewritten pair
    /// is literally the unfused compilation of the same expression, so a transient miss (say,
    /// <c>_ENV.math</c> being a proxy on the first iteration and a plain table later) costs speed
    /// and never behavior.
    /// </summary>
    private static bool OpGetImport(VirtualMachineExecutionContext context, LuaStack stack, int frameBase,
        ref LuaValue constHead, ref Instruction instructionsHead, Instruction instruction, out bool doRestart)
    {
        Markers.GetImport();
        doRestart = false;

        // Same pc-capture discipline as OpJmpIf: instruction.SBx-style pc-relative math aside,
        // consuming the trailing ExtraArg below advances context.Pc, and the deopt needs this
        // instruction's own pc to rewrite and re-execute it.
        var importPc = context.Pc;
        var key2Index = Unsafe.Add(ref instructionsHead, ++context.Pc).Ax;

        ref var stackHead = ref stack.FastGet(frameBase);
        ref readonly var vb = ref context.LuaClosure.GetUpValueRef(instruction.B);

        if (vb.TryReadTable(out var level1Table))
        {
            ref readonly var level1 = ref FindField(
                context,
                level1Table,
                ref stackHead,
                ref constHead,
                instruction.C
            );
            if (!Unsafe.IsNullRef(in level1) && level1.TryReadTable(out var level2Table))
            {
                ref readonly var result = ref FindField(
                    context,
                    level2Table,
                    ref stackHead,
                    ref constHead,
                    Instruction.AsConstant(key2Index)
                );
                if (!Unsafe.IsNullRef(in result) && result.Type is not LuaValueType.Nil)
                {
                    stack.GetWithNotifyTop(instruction.A + frameBase) = result;
                    return true;
                }
            }
        }

        // Deopt: back to the ordinary two-step lookup, in place. key2Index is guaranteed to fit an
        // RK operand by the compiler (Function.GetImport asserts it), so this is always encodable
        // in the two words this instruction already occupies.
        UnfuseImport(ref Unsafe.Add(ref instructionsHead, importPc));

        // Re-execute this same pc. The dispatcher fetches with a pre-increment
        // (`Unsafe.Add(ref instructionsHead, ++context.Pc)`), so aiming one below does that.
        context.Pc = importPc - 1;
        doRestart = true;
        return true;
    }

    static void UnfuseImport(ref Instruction import)
    {
        var instruction = import;
        ref var extra = ref Unsafe.Add(ref import, 1);
        var key2Index = extra.Ax;
        import = Instruction.CreateABC(OpCode.GetTabUp, instruction.A, instruction.B, instruction.C);
        extra = Instruction.CreateABC(
            OpCode.GetTable,
            instruction.A,
            instruction.A,
            Instruction.AsConstant(key2Index)
        );
    }

    /// <summary>
    /// Permanently splits every fused import of <paramref name="prototype"/>. The debugger runs a
    /// private copy of the code and restores instructions from the original one, so the two must
    /// not diverge the way an import that rewrites itself in place would make them.
    /// </summary>
    internal static void UnfuseImports(Prototype prototype)
    {
        var code = prototype.Code;
        for (var pc = 0; pc < code.Length; pc++)
        {
            if (code[pc].OpCode == OpCode.GetImport)
            {
                UnfuseImport(ref Unsafe.AsRef(in code[pc]));
            }
        }
    }

    private static void OpMove(LuaStack stack, int frameBase, int iA, Instruction instruction)
    {
        Markers.Move();
        ref var stackHead = ref stack.FastGet(frameBase);
        Unsafe.Add(ref stackHead, iA) = Unsafe.Add(ref stackHead, instruction.B);
        stack.NotifyTop(iA + frameBase + 1);
        return;
    }

    private static void OpLoadK(LuaStack stack, int iA, int frameBase, ref LuaValue constHead, Instruction instruction)
    {
        Markers.LoadK();
        stack.GetWithNotifyTop(iA + frameBase) = Unsafe.Add(
            ref constHead,
            instruction.Bx
        );
        return;
    }

    private static void OpLoadKX(VirtualMachineExecutionContext context, LuaStack stack, int iA, int frameBase,
        ref LuaValue constHead, ref Instruction instructionsHead)
    {
        Markers.LoadKX();
        stack.GetWithNotifyTop(iA + frameBase) = Unsafe.Add(
            ref constHead,
            Unsafe.Add(ref instructionsHead, ++context.Pc).Ax
        );
    }

    private static void OpLoadBool(VirtualMachineExecutionContext context, LuaStack stack, int iA, int frameBase,
        Instruction instruction)
    {
        Markers.LoadBool();
        stack.GetWithNotifyTop(iA + frameBase) = instruction.B != 0;
        if (instruction.C != 0)
        {
            context.Pc++;
        }

        return;
    }

    private static void OpLoadBuiltin(VirtualMachineExecutionContext context, LuaStack stack, int iA, int frameBase,
        Instruction instruction)
    {
        Markers.LoadBuiltin();
        stack.GetWithNotifyTop(iA + frameBase) = context.GlobalState.GetBuiltin(
            instruction.Bx
        );
        return;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OpLoadNil(int iA, int frameBase, Instruction instruction, LuaStack stack)
    {
        Markers.LoadNil();
        var ra1 = iA + frameBase + 1;
        var iB = instruction.B;
        ref var stackHead = ref stack.FastGet(ra1 - 1);
        for (var i = 0; i <= iB; i++)
        {
            Unsafe.Add(ref stackHead, i) = default;
        }

        stack.NotifyTop(ra1 + iB);
        return;
    }

    private static void OpGetUpVal(VirtualMachineExecutionContext context, LuaStack stack, int iA, int frameBase,
        Instruction instruction)
    {
        Markers.GetUpVal();
        stack.GetWithNotifyTop(iA + frameBase) = context.LuaClosure.GetUpValue(
            instruction.B
        );
        return;
    }

    private static bool OpSetTable(VirtualMachineExecutionContext context, LuaStack stack, int frameBase,
        ref LuaValue constHead, Instruction instruction, OpCode opCode, int iA, out bool doRestart)
    {
        doRestart = false;
        
        Markers.SetTabUp();
        Markers.SetTable();

        ref var stackHead = ref stack.FastGet(frameBase);
        ref readonly var vb = ref RKB(ref stackHead, ref constHead, instruction);
        ref readonly var table = ref opCode == OpCode.SetTabUp
            ? ref context.LuaClosure.GetUpValueRef(iA)
            : ref Unsafe.Add(ref stackHead, iA);

        var b = instruction.B;
        if (b >= 256 && context.Prototype.ConstantKeys[b - 256].Value != null)
        {
            if (table.TryReadTable(out var luaTable))
            {
                ref var key = ref context.Prototype.ConstantKeys[b - 256];
                ref var valueRef = ref luaTable.FindStringForWrite(key.Value!, key.Hash, ref key.Slot);
                if (!Unsafe.IsNullRef(ref valueRef) && valueRef.Type is not LuaValueType.Nil)
                {
                    luaTable.SetExistingValue(
                        vb,
                        ref valueRef,
                        RKC(ref stackHead, ref constHead, instruction)
                    );
                    LuaTableDiagnostics.RecordSetTableFast();
                    return true;
                }
            }
        }
        else
        {
            if (vb.Type is LuaValueType.Number && double.IsNaN(vb.ReadAsDouble()))
            {
                ThrowLuaRuntimeException(context, "table index is NaN");
                return false;
            }

            if (table.TryReadTable(out var luaTable))
            {
                ref readonly var newValue = ref RKC(ref stackHead, ref constHead, instruction);
                if (luaTable.TrySetArraySlot(vb, newValue))
                {
                    LuaTableDiagnostics.RecordSetTableFast();
                    return true;
                }

                if (
                    luaTable.Metatable is null
                    && luaTable.TrySetNewArrayValue(vb, newValue)
                )
                {
                    LuaTableDiagnostics.RecordSetTableFast();
                    return true;
                }

                ref var valueRef = ref luaTable.FindValueForWrite(vb);
                if (!Unsafe.IsNullRef(ref valueRef) && valueRef.Type != LuaValueType.Nil)
                {
                    luaTable.SetExistingValue(vb, ref valueRef, newValue);
                    LuaTableDiagnostics.RecordSetTableFast();
                    return true;
                }
            }
        }

        ref readonly var vc = ref RKC(ref stackHead, ref constHead, instruction);
#if LUA_VM_DIAGNOSTICS
        var __diagStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        var __slowResult = SetTableValueSlowPath(table, vb, vc, context, out doRestart);
#if LUA_VM_DIAGNOSTICS
        LuaTableDiagnostics.RecordSetTableSlow(System.Diagnostics.Stopwatch.GetTimestamp() - __diagStart);
#endif
        if (__slowResult)
        {
            return true;
        }

        return false;
    }

    private static void OpSetUpVal(VirtualMachineExecutionContext context, Instruction instruction, LuaStack stack, int iA,
        int frameBase)
    {
        Markers.SetUpVal();
        context.LuaClosure.SetUpValue(instruction.B, stack.FastGet(iA + frameBase));
        return;
    }

    private static void OpNewTable(LuaStack stack, int iA, int frameBase, Instruction instruction)
    {
        Markers.NewTable();
        stack.GetWithNotifyTop(iA + frameBase) = new LuaTable(
            instruction.B,
            instruction.C
        );
        return;
    }

    /// <summary>
    /// Compiler-rewrite plan Milestone 4: R(A) := a fresh copy of the all-constant table template
    /// named by the trailing ExtraArg. See <see cref="OpCode.DupTable"/> for why sharing the
    /// template across executions is safe, and <c>LuaTable.CloneTemplate</c> for what a copy is.
    /// </summary>
    private static void OpDupTable(VirtualMachineExecutionContext context, LuaStack stack, int iA,
        int frameBase, ref Instruction instructionsHead)
    {
        Markers.DupTable();
        // Consumes the trailing ExtraArg word with the same convention LoadKX and OpGetImport use,
        // leaving context.Pc *on* that word: the dispatcher fetches with a pre-increment
        // (`Unsafe.Add(ref instructionsHead, ++context.Pc)`, line 441), so the next iteration steps
        // over it correctly and nothing else can observe it.
        var templateIndex = Unsafe.Add(ref instructionsHead, ++context.Pc).Ax;
        stack.GetWithNotifyTop(iA + frameBase) = context
            .Prototype.Templates[templateIndex]
            .CloneTemplate();
        return;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OpNot(LuaStack stack, int frameBase, int iA, Instruction instruction)
    {
        Markers.Not();
        ref var stackHead = ref stack.FastGet(frameBase);
        Unsafe.Add(ref stackHead, iA) = !Unsafe
            .Add(ref stackHead, instruction.B)
            .ToBoolean();
        stack.NotifyTop(iA + frameBase + 1);
    }

    private static bool OpUnaryArith(VirtualMachineExecutionContext context,
        LuaStack stack,
        int frameBase,
        Instruction instruction,
        int iA,
        out bool doRestart)
    {
        doRestart = false;
        
        Markers.Unm();
        ref var stackHead = ref stack.FastGet(frameBase);
        ref var vb = ref Unsafe.Add(ref stackHead, instruction.B);

        // Integer unary minus (wraps on long.MinValue, matching Lua 5.3)
        if (vb.Type == LuaValueType.Integer)
        {
            var ra1 = iA + frameBase + 1;
            Unsafe.Add(ref stackHead, iA) = -vb.ReadAsInt64();
            stack.NotifyTop(ra1);
            return true;
        }

#if NFM_WORLD
        // Fixed64 unary minus (must precede TryReadDouble to preserve type)
        if (vb.Type == LuaValueType.Fixed64)
        {
            var ra1 = iA + frameBase + 1;
            Unsafe.Add(ref stackHead, iA) = -vb.ReadAsFixed64();
            stack.NotifyTop(ra1);
            return true;
        }

        // Fixed64Vector3 unary minus (must precede TryReadDouble)
        if (vb.Type == LuaValueType.Fixed64Vector3)
        {
            var ra1 = iA + frameBase + 1;
            Unsafe.Add(ref stackHead, iA) = -vb.ReadAsF64Vector3();
            stack.NotifyTop(ra1);
            return true;
        }

        // f64Euler unary minus (component negation, wrapped)
        if (vb.Type == LuaValueType.Fixed64Euler)
        {
            var ra1 = iA + frameBase + 1;
            Unsafe.Add(ref stackHead, iA) = -vb.ReadAsF64Euler();
            stack.NotifyTop(ra1);
            return true;
        }

        // f64AngleSingle unary minus
        if (vb.Type == LuaValueType.Fixed64Angle)
        {
            var ra1 = iA + frameBase + 1;
            Unsafe.Add(ref stackHead, iA) = -vb.ReadAsF64Angle();
            stack.NotifyTop(ra1);
            return true;
        }
#endif

        if (vb.TryReadDouble(out var numB))
        {
            var ra1 = iA + frameBase + 1;
            Unsafe.Add(ref stackHead, iA) = -numB;
            stack.NotifyTop(ra1);
            return true;
        }

        return ExecuteUnaryOperationMetaMethod(vb, context, OpCode.Unm, out doRestart);
    }

    interface IBinaryArith
    {
        static abstract long BArith(long left, long right);
        static abstract double BArith(double left, double right);
        static abstract double BArith(long left, double right);
        static abstract double BArith(double left, long right);
#if NFM_WORLD
        static abstract Fixed64 BArith(Fixed64 left, Fixed64 right);
        static abstract f64AngleSingle BArith(f64AngleSingle left, f64AngleSingle right);
        static abstract Vector3d BArith(Vector3d left, Vector3d right);
        static abstract f64Euler BArith(f64Euler left, f64Euler right);
#endif
    }

    readonly struct BinaryArithAdd : IBinaryArith
    {
        public static long BArith(long left, long right) => left + right;
        public static double BArith(double left, double right) => left + right;
        public static double BArith(long left, double right) => left + right;
        public static double BArith(double left, long right) => left + right;
#if NFM_WORLD
        public static Fixed64 BArith(Fixed64 left, Fixed64 right) => left + right;
        public static f64AngleSingle BArith(f64AngleSingle left, f64AngleSingle right) => left + right;
        public static Vector3d BArith(Vector3d left, Vector3d right) => left + right;
        public static f64Euler BArith(f64Euler left, f64Euler right) => left + right;
#endif
    }

    readonly struct BinaryArithSub : IBinaryArith
    {
        public static long BArith(long left, long right) => left - right;
        public static double BArith(double left, double right) => left - right;
        public static double BArith(long left, double right) => left - right;
        public static double BArith(double left, long right) => left - right;
#if NFM_WORLD
        public static Fixed64 BArith(Fixed64 left, Fixed64 right) => left - right;
        public static f64AngleSingle BArith(f64AngleSingle left, f64AngleSingle right) => left - right;
        public static Vector3d BArith(Vector3d left, Vector3d right) => left - right;
        public static f64Euler BArith(f64Euler left, f64Euler right) => left - right;
#endif
    }

    readonly struct BinaryArithMul : IBinaryArith
    {
        public static long BArith(long left, long right) => left * right;
        public static double BArith(double left, double right) => left * right;
        public static double BArith(long left, double right) => left * right;
        public static double BArith(double left, long right) => left * right;
#if NFM_WORLD
        public static Fixed64 BArith(Fixed64 left, Fixed64 right) => left * right;
        public static f64AngleSingle BArith(f64AngleSingle left, f64AngleSingle right) => left * right;
        public static Vector3d BArith(Vector3d left, Vector3d right) => left * right;
        public static f64Euler BArith(f64Euler left, f64Euler right) => throw new InvalidOperationException("f64Euler multiplication is not defined");
#endif
    }

    readonly struct BinaryArithDiv : IBinaryArith
    {
        public static long BArith(long left, long right) => left / right;
        public static double BArith(double left, double right) => left / right;
        public static double BArith(long left, double right) => left / right;
        public static double BArith(double left, long right) => left / right;
#if NFM_WORLD
        public static Fixed64 BArith(Fixed64 left, Fixed64 right) => left / right;
        public static f64AngleSingle BArith(f64AngleSingle left, f64AngleSingle right) => left / right;
        public static Vector3d BArith(Vector3d left, Vector3d right) => left / right;
        public static f64Euler BArith(f64Euler left, f64Euler right) => throw new InvalidOperationException("f64Euler division is not defined");
#endif
    }

    readonly struct BinaryArithMod : IBinaryArith
    {
        public static long BArith(long left, long right)
        {
            var mod = left % right;
            if ((right > 0 && mod < 0) || (right < 0 && mod > 0))
            {
                mod += right;
            }

            return mod;
        }

        public static double BArith(double left, double right) => Mod(left, right);
        public static double BArith(long left, double right) => BArith((double)left, (double)right);
        public static double BArith(double left, long right) => BArith((double)left, (double)right);
#if NFM_WORLD
        public static Fixed64 BArith(Fixed64 left, Fixed64 right) => left % right;
        public static f64AngleSingle BArith(f64AngleSingle left, f64AngleSingle right) => throw new InvalidOperationException("Modulus operation is not defined for f64AngleSingle.");
        public static Vector3d BArith(Vector3d left, Vector3d right) => throw new InvalidOperationException("Modulus operation is not defined for Vector3d.");
        public static f64Euler BArith(f64Euler left, f64Euler right) => throw new InvalidOperationException("Modulus operation is not defined for f64Euler.");
#endif
    }

    readonly struct BinaryArithPow : IBinaryArith
    {
        public static long BArith(long left, long right) => throw new InvalidOperationException("Power operation is not defined for Int64.");
        public static double BArith(double left, double right) => Math.Pow(left, right);
        public static double BArith(long left, double right) => Math.Pow(left, right);
        public static double BArith(double left, long right) => Math.Pow(left, right);
#if NFM_WORLD
        public static Fixed64 BArith(Fixed64 left, Fixed64 right) => FixedMath.Pow(left, right);
        public static f64AngleSingle BArith(f64AngleSingle left, f64AngleSingle right) => throw new InvalidOperationException("Power operation is not defined for f64AngleSingle.");
        public static Vector3d BArith(Vector3d left, Vector3d right) => throw new InvalidOperationException("Power operation is not defined for Vector3d.");
        public static f64Euler BArith(f64Euler left, f64Euler right) => throw new InvalidOperationException("Power operation is not defined for f64Euler.");
#endif
    }

    readonly struct BinaryArithIDiv : IBinaryArith
    {
        public static long BArith(long left, long right)
        {
            var quotient = left / right;
            if ((left % right != 0) && ((left < 0) != (right < 0)))
            {
                quotient--;
            }

            return quotient;
        }
        
        public static double BArith(double left, double right) => Math.Floor(left / right);
        public static double BArith(long left, double right) => Math.Floor(left / right);
        public static double BArith(double left, long right) => Math.Floor(left / right);
#if NFM_WORLD
        public static Fixed64 BArith(Fixed64 left, Fixed64 right) => FixedMath.Floor(left / right);
        public static f64AngleSingle BArith(f64AngleSingle left, f64AngleSingle right) => throw new InvalidOperationException("Integer division is not defined for f64AngleSingle.");
        public static Vector3d BArith(Vector3d left, Vector3d right) => throw new InvalidOperationException("Integer division is not defined for Vector3d.");
        public static f64Euler BArith(f64Euler left, f64Euler right) => throw new InvalidOperationException("Integer division is not defined for f64Euler.");
#endif
    }

    private static bool OpBinaryArith<TArith>(
        VirtualMachineExecutionContext context,
        LuaStack stack,
        int frameBase,
        ref LuaValue constHead,
        Instruction instruction,
        int iA,
        OpCode opCode,
        out bool doRestart)
        where TArith : struct, IBinaryArith
    {
        doRestart = false;
        
        Markers.Add();
        Markers.Sub();
        Markers.Mul();
        Markers.Div();
        Markers.Mod();
        Markers.Pow();
        Markers.IDiv();

        ref LuaValue stackHead = ref stack.FastGet(frameBase);
        ref readonly LuaValue vb = ref RKB(ref stackHead, ref constHead, instruction);
        ref readonly LuaValue vc = ref RKC(ref stackHead, ref constHead, instruction);

        // Number + Number fast path
        if (vb.Type == LuaValueType.Number && vc.Type == LuaValueType.Number)
        {
            double b = vc.ReadAsDouble();
            Unsafe.Add(ref stackHead, iA) = TArith.BArith(vb.ReadAsDouble(), b);
            stack.NotifyTop(iA + frameBase + 1);
            return true;
        }

        // Integer + Integer (Lua 5.3 semantics: + - * % stay integer; / and ^ always produce
        // float). Mod by zero falls through to the double path (NaN), matching existing
        // behavior. For '//' (Luau) a zero divisor yields ±inf/NaN through the float path, and
        // long.MinValue // -1 would overflow, so both fall through too.
        if (vb.Type == LuaValueType.Integer && vc.Type == LuaValueType.Integer)
        {
            var a = vb.ReadAsInt64();
            var b = vc.ReadAsInt64();
            if (
                typeof(TArith) == typeof(BinaryArithAdd)
                || typeof(TArith) == typeof(BinaryArithSub)
                || typeof(TArith) == typeof(BinaryArithMul)
                || typeof(TArith) == typeof(BinaryArithMod) && b != 0
                || typeof(TArith) == typeof(BinaryArithIDiv)
                    && b != 0
                    && !(a == long.MinValue && b == -1)
            )
            {
                Unsafe.Add(ref stackHead, iA) = TArith.BArith(a, b);
                stack.NotifyTop(iA + frameBase + 1);
                return true;
            }
        }

        if (vb.TryReadNumber(out var mixedB) && vc.TryReadNumber(out var mixedC))
        {
            Unsafe.Add(ref stackHead, iA) = TArith.BArith(mixedB, mixedC);
            stack.NotifyTop(iA + frameBase + 1);
            return true;
        }

        return OpBinaryArithSlow<TArith>(context, vb, vc, iA, opCode, out doRestart);
    }

    /// <summary>
    /// Everything but two plain numbers: fixed-point types, numeric strings and metamethods.
    /// Kept out of <see cref="MoveNext"/> so it does not cost the dispatch loop registers.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool OpBinaryArithSlow<TArith>(
        VirtualMachineExecutionContext context,
        in LuaValue vb,
        in LuaValue vc,
        int iA,
        OpCode opCode,
        out bool doRestart)
        where TArith : struct, IBinaryArith
    {
        doRestart = false;
        var stack = context.Stack;
        var frameBase = context.FrameBase;
        ref var stackHead = ref stack.FastGet(frameBase);

#if NFM_WORLD
        // Fixed64 + Fixed64 fast path (same-type only, no cross-type coercion).
        // '//' has no Fixed64 form, so it falls through to the double path.
        if (
            opCode != OpCode.IDiv
            && vb.Type == LuaValueType.Fixed64
            && vc.Type == LuaValueType.Fixed64
        )
        {
            Fixed64 b = vc.ReadAsFixed64();
            Unsafe.Add(ref stackHead, iA) = TArith.BArith(vb.ReadAsFixed64(), b);
            stack.NotifyTop(iA + frameBase + 1);
            return true;
        }

        // Fixed64Vector3 + Fixed64Vector3 (add/sub only)
        if ((opCode == OpCode.Add || opCode == OpCode.Sub)
            && vb.Type == LuaValueType.Fixed64Vector3
            && vc.Type == LuaValueType.Fixed64Vector3)
        {
            var vecA = vb.ReadAsF64Vector3();
            var vecB = vc.ReadAsF64Vector3();
            Unsafe.Add(ref stackHead, iA) = opCode == OpCode.Add ? vecA + vecB : vecA - vecB;
            stack.NotifyTop(iA + frameBase + 1);
            return true;
        }

        // Fixed64Vector3 * Fixed64 scalar, Fixed64Vector3 / Fixed64 scalar
        if ((opCode == OpCode.Mul || opCode == OpCode.Div)
            && vb.Type == LuaValueType.Fixed64Vector3
            && vc.Type == LuaValueType.Fixed64)
        {
            var vec = vb.ReadAsF64Vector3();
            var scalar = vc.ReadAsFixed64();
            Unsafe.Add(ref stackHead, iA) = opCode == OpCode.Mul ? vec * scalar : vec / scalar;
            stack.NotifyTop(iA + frameBase + 1);
            return true;
        }

        // Fixed64 * Fixed64Vector3 (commutative mul only)
        if (opCode == OpCode.Mul
            && vb.Type == LuaValueType.Fixed64
            && vc.Type == LuaValueType.Fixed64Vector3)
        {
            var scalar = vb.ReadAsFixed64();
            var vec = vc.ReadAsF64Vector3();
            Unsafe.Add(ref stackHead, iA) = scalar * vec;
            stack.NotifyTop(iA + frameBase + 1);
            return true;
        }

        // Fixed64Vector3 * Fixed64Vector3 component-wise, Fixed64Vector3 / Fixed64Vector3 component-wise
        if ((opCode == OpCode.Mul || opCode == OpCode.Div)
            && vb.Type == LuaValueType.Fixed64Vector3
            && vc.Type == LuaValueType.Fixed64Vector3)
        {
            var vecA = vb.ReadAsF64Vector3();
            var vecB = vc.ReadAsF64Vector3();
            Unsafe.Add(ref stackHead, iA) = opCode == OpCode.Mul ? vecA * vecB : vecA / vecB;
            stack.NotifyTop(iA + frameBase + 1);
            return true;
        }

        // f64Euler + f64Euler (component-wise, wrapped)
        if ((opCode == OpCode.Add || opCode == OpCode.Sub)
            && vb.Type == LuaValueType.Fixed64Euler
            && vc.Type == LuaValueType.Fixed64Euler)
        {
            var a = vb.ReadAsF64Euler();
            var b = vc.ReadAsF64Euler();
            Unsafe.Add(ref stackHead, iA) = opCode == OpCode.Add ? a + b : a - b;
            stack.NotifyTop(iA + frameBase + 1);
            return true;
        }

        // f64Euler * f64AngleSingle scalar, f64Euler / f64AngleSingle scalar (wrapped)
        if ((opCode == OpCode.Mul || opCode == OpCode.Div)
            && vb.Type == LuaValueType.Fixed64Euler
            && vc.Type == LuaValueType.Fixed64Angle)
        {
            var euler = vb.ReadAsF64Euler();
            var scalar = vc.ReadAsF64Angle();
            Unsafe.Add(ref stackHead, iA) = opCode == OpCode.Mul ? euler * scalar : euler / scalar;
            stack.NotifyTop(iA + frameBase + 1);
            return true;
        }

        // f64AngleSingle * f64Euler (commutative scalar mul)
        if (opCode == OpCode.Mul
            && vb.Type == LuaValueType.Fixed64Angle
            && vc.Type == LuaValueType.Fixed64Euler)
        {
            var scalar = vb.ReadAsF64Angle();
            var euler = vc.ReadAsF64Euler();
            Unsafe.Add(ref stackHead, iA) = scalar * euler;
            stack.NotifyTop(iA + frameBase + 1);
            return true;
        }

        // f64AngleSingle + f64AngleSingle (radians-based)
        if (
            opCode is OpCode.Add or OpCode.Sub or OpCode.Mul or OpCode.Div
            && vb.Type == LuaValueType.Fixed64Angle
            && vc.Type == LuaValueType.Fixed64Angle
        )
        {
            var a = vb.ReadAsF64Angle();
            var b = vc.ReadAsF64Angle();
            Unsafe.Add(ref stackHead, iA) = TArith.BArith(a, b);
            stack.NotifyTop(iA + frameBase + 1);
            return true;
        }

        // Cross-type (Fixed64/Number/Fixed64Angle with different types) is intentionally not supported.
        // Skip TryReadDouble coercion so the metamethod fallback produces the error.
        var skipCoercion =
            ((vb.Type == LuaValueType.Fixed64 || vc.Type == LuaValueType.Fixed64)
             && vb.Type != vc.Type)
            || ((vb.Type == LuaValueType.Fixed64Angle || vc.Type == LuaValueType.Fixed64Angle)
                && vb.Type != vc.Type);
#else
        const bool skipCoercion = false;
#endif

        if (!skipCoercion && vb.TryReadDouble(out var numB) && vc.TryReadDouble(out var numC))
        {
            Unsafe.Add(ref stackHead, iA) = TArith.BArith(numB, numC);
            stack.NotifyTop(iA + frameBase + 1);
            return true;
        }

        return ExecuteBinaryOperationMetaMethod(vb, vc, context, opCode, out doRestart);
    }

    static void ThrowLuaRuntimeException(VirtualMachineExecutionContext context, string message)
    {
        throw new LuaRuntimeException(GetstateWithCurrentPc(context), message);
    }

    static void ThrowLuaNotImplementedException(
        VirtualMachineExecutionContext context,
        OpCode opcode
    )
    {
        throw new LuaRuntimeException(
            GetstateWithCurrentPc(context),
            $"OpCode {opcode} is not implemented"
        );
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double Mod(double a, double b)
    {
        // Lua 5.2 uses this expression, including its floating-point rounding.
        // A sign-adjusted remainder differs for values such as 5 and 0.1.
        return a - (Math.Floor(a / b) * b);
    }

    static void SelfPostOperation(
        VirtualMachineExecutionContext context,
        int lastTop,
        Span<LuaValue> results
    )
    {
        var stack = context.Stack;
        var instruction = context.Instruction;
        var RA = instruction.A + context.FrameBase;
        ref var stackHead = ref stack.Get(0);
        Unsafe.Add(ref stackHead, RA) = results.Length == 0 ? LuaValue.Nil : results[0];
        stack.PopUntil(Math.Max(RA + 2, lastTop));
        stack.NotifyTop(RA + 2);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool Concat(VirtualMachineExecutionContext context)
    {
        var instruction = context.Instruction;
        var stack = context.Stack;
        var b = instruction.B;
        var c = instruction.C;
        stack.SetTop(context.FrameBase + c + 1);
        var a = instruction.A;
        var total = ConcatStrings(stack, c - b + 1, context.State.Platform.NumberFormat);
        if (total == 1)
        {
            stack.Get(context.FrameBase + a) = stack.AsSpan()[^1];
            return true;
        }

        // Concat owns and pops its metamethod frames, including on suspension, so the resume code
        // must not pop another one. Say so *before* starting the task below, never after.
        //
        // Every opcode handler parks its pending work in context.Task and returns to
        // ExecuteClosureAsyncImpl, which is what awaits it -- so from the moment that task exists,
        // a thread-pool thread may already be running its continuation while this thread is still
        // unwinding out of MoveNext. Concat's task is an async helper that closes over *this*
        // context, so nothing the resume code or that helper reads may be written once it runs.
        // On the synchronously-completing path the value is never read.
        context.PostOperation = PostOperationType.DontPop;

        var task = Concat(context, context.FrameBase + a, total);
        if (task.IsCompleted)
        {
            _ = task.Result;
            return true;
        }

#if DEBUG
        // Test seam for ConcatDispatchRaceTests. Sits at the *top* of the window described above
        // -- the task exists and may already be running elsewhere, and this thread has not yet
        // done its remaining bookkeeping -- so a test can stall here and make the ordering
        // requirement deterministic instead of waiting on a once-per-few-dozen-suite-runs flake.
        // Keep it above every remaining write, or a handler that reintroduced a post-task write
        // would slip past it. Debug-only, and only on the suspending-concat path, so Release
        // dispatch is untouched.
        ConcatSuspendedHookForTests?.Invoke();
#endif

        context.Task = task;

        return false;
    }

#if DEBUG
    internal static Action? ConcatSuspendedHookForTests;
#endif

    [AsyncMethodBuilder(typeof(LightAsyncValueTaskMethodBuilder<>))]
    static async ValueTask<int> Concat(
        VirtualMachineExecutionContext context,
        int target,
        int total
    )
    {
        var stack = context.Stack;
        do
        {
            var top = stack.Count;
            await ExecuteBinaryOperationMetaMethod(
                top - 2,
                stack.Get(top - 2),
                stack.Get(top - 1),
                context,
                OpCode.Concat
            );
            stack.PopUntil(top - 1);
            total--;
        } while ((total = ConcatStrings(stack, total, context.State.Platform.NumberFormat)) > 1);

        stack.Get(target) = stack.AsSpan()[^1];

        return 1;
    }

    [AsyncMethodBuilder(typeof(LightAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<LuaValue> Concat(
        LuaState state,
        int total,
        CancellationToken ct
    )
    {
        var stack = state.Stack;
        if ((uint)total > (uint)stack.Count)
            throw new ArgumentOutOfRangeException(nameof(total));
        var returnBase = stack.Count - total;
        try
        {
            if (total == 0)
            {
                stack.Push("");
                return "";
            }
            while ((total = ConcatStrings(stack, total, state.Platform.NumberFormat)) > 1)
            {
                var top = stack.Count;
                var value = await ExecuteBinaryOperationMetaMethod(
                    state,
                    stack.Get(top - 2),
                    stack.Get(top - 1),
                    OpCode.Concat,
                    ct
                );
                stack.Get(top - 2) = value;
                stack.PopUntil(top - 1);
                total--;
            }
            return stack.AsSpan()[^1];
        }
        catch
        {
            stack.PopUntil(returnBase);
            throw;
        }
    }

    // Reduce the primitive suffix synchronously. A remaining pair needs __concat.
    static int ConcatStrings(LuaStack stack, int total, LuaNumberFormat numberFormat)
    {
        static bool ToString(ref LuaValue v, LuaNumberFormat numberFormat)
        {
            if (v.Type == LuaValueType.String)
            {
                return true;
            }

            if (v.Type is LuaValueType.Number or LuaValueType.Integer)
            {
                v = v.ToLuaString(numberFormat);
                return true;
            }

            return false;
        }

        while (total > 1)
        {
            var top = stack.Count;
            var n = 2;
            ref var lhs = ref stack.Get(top - 2);
            ref var rhs = ref stack.Get(top - 1);
            if (
                !(lhs.Type is LuaValueType.String or LuaValueType.Number or LuaValueType.Integer)
                || !ToString(ref rhs, numberFormat)
            )
            {
                return total;
            }
            else if (rhs.ReadAsString().Length == 0)
            {
                ToString(ref lhs, numberFormat);
            }
            else if (lhs.TryReadString(out var str) && str.Length == 0)
            {
                lhs = rhs;
            }
            else
            {
                var tl = rhs.ReadAsString().Length;

                var i = 1;
                for (; i < total; i++)
                {
                    ref var v = ref stack.Get(top - i - 1);
                    if (!ToString(ref v, numberFormat))
                    {
                        break;
                    }

                    tl += v.ReadAsString().Length;
                }

                n = i;
                ref var first = ref stack.Get(top - n);
                var firstText = first.ReadAsString();
                first = n switch
                {
                    2 => string.Concat(firstText, rhs.ReadAsString()),
                    3 => string.Concat(
                        firstText,
                        stack.Get(top - 2).ReadAsString(),
                        rhs.ReadAsString()
                    ),
                    4 => string.Concat(
                        firstText,
                        stack.Get(top - 3).ReadAsString(),
                        stack.Get(top - 2).ReadAsString(),
                        rhs.ReadAsString()
                    ),
                    _ => string.Create(
                        tl,
                        (stack, top - n),
                        static (span, pair) =>
                        {
                            var (stack, index) = pair;
                            var end = stack.Count;
                            for (var i = index; i < end; i++)
                            {
                                var s = stack.FastGet(i).ReadAsString();
                                if (s.Length <= 32)
                                {
                                    for (var j = 0; j < s.Length; j++)
                                    {
                                        span[j] = s[j];
                                    }

                                    span = span[s.Length..];
                                }
                                else
                                {
                                    s.AsSpan().CopyTo(span);
                                    span = span[s.Length..];
                                }
                            }
                        }
                    ),
                };
            }

            total -= n - 1;
            stack.PopUntil(top - (n - 1));
        }

        return total;
    }

    [AsyncMethodBuilder(typeof(LightAsyncValueTaskMethodBuilder))]
    static async ValueTask ExecuteBinaryOperationMetaMethod(
        int target,
        LuaValue vb,
        LuaValue vc,
        VirtualMachineExecutionContext context,
        OpCode opCode
    )
    {
        context.ThrowIfCancellationRequested();
        var (name, description) = opCode.GetNameAndDescription();
        if (
            vb.TryGetMetamethod(context.GlobalState, name, out var metamethod)
            || vc.TryGetMetamethod(context.GlobalState, name, out metamethod)
        )
        {
            var stack = context.Stack;
            var newBase = stack.Count;
            var func = PrepareOperationMetamethod(context.State, metamethod, vb, vc, context);
            var (argCount, varArgCount) = PrepareForFunctionCall(context.State, func, newBase);
            newBase += varArgCount;

            var newFrame = func.CreateNewFrame(context, newBase, target, varArgCount);
            var state = context.State;
            state.PushCallStackFrame(newFrame);
            try
            {
                var functionContext = new LuaFunctionExecutionContext
                {
                    State = state,
                    ArgumentCount = argCount,
                    ReturnFrameBase = target,
                };
                if (state.CallOrReturnHookMask.Value != 0 && !state.IsInHook)
                {
                    await ExecuteCallHook(functionContext, context.CancellationToken);
                }
                else
                {
                    await func.Func(functionContext, context.CancellationToken);
                }

                stack.SetTop(target + 1);
                context.ThrowIfCancellationRequested();
                return;
            }
            catch (Exception exception)
                when (state.ErrorHandlerIndex != 0 && exception is not OperationCanceledException)
            {
                throw await state.HandleErrorAsync(exception, context.CancellationToken);
            }
            finally
            {
                state.PopCallStackFrame();
            }
        }

        LuaRuntimeException.AttemptInvalidOperation(
            GetstateWithCurrentPc(context),
            description,
            vb,
            vc
        );
        return;
    }

    static bool Call(VirtualMachineExecutionContext context, out bool doRestart)
    {
        context.ThrowIfCancellationRequested();
        var instruction = context.Instruction;
        var RA = instruction.A + context.FrameBase;
        var newBase = RA + 1;
        var va = context.Stack.Get(RA);
        var isMetamethod = false;
        if (!va.TryReadFunction(out var func))
        {
            if (
                va.TryGetMetamethod(context.GlobalState, MetamethodKeys.Call, out var metamethod)
                && metamethod.TryReadFunction(out func)
            )
            {
                newBase -= 1;
                isMetamethod = true;
            }
            else
            {
                LuaRuntimeException.AttemptInvalidOperationOnLuaStack(
                    GetstateWithCurrentPc(context),
                    "call",
                    context.Pc,
                    instruction.A
                );
            }
        }

        var state = context.State;
        var (argumentCount, variableArgumentCount) = PrepareForFunctionCall(
            state,
            func,
            instruction,
            newBase,
            isMetamethod
        );
        newBase += variableArgumentCount;
        state.Stack.PopUntil(newBase + argumentCount);

        var newFrame = func.CreateNewFrame(context, newBase, RA, variableArgumentCount);

        state.PushCallStackFrame(newFrame);
        if (state.CallOrReturnHookMask.Value != 0 && !context.State.IsInHook)
        {
            context.PostOperation = PostOperationType.Call;
            context.Task = ExecuteCallHook(context, newFrame, argumentCount);
            doRestart = false;
            return false;
        }

        if (func is LuaClosure)
        {
            context.Push(newFrame);
            doRestart = true;
            return true;
        }

        doRestart = false;
        return FuncCall(context, state, func, argumentCount, newFrame.ReturnBase);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool FuncCall(
            VirtualMachineExecutionContext context,
            LuaState state,
            LuaFunction func,
            int argumentCount,
            int returnBase
        )
        {
            var task = func.Func(
                new()
                {
                    State = state,
                    ArgumentCount = argumentCount,
                    ReturnFrameBase = returnBase,
                },
                context.CancellationToken
            );

            if (!task.IsCompleted)
            {
                context.PostOperation = PostOperationType.Call;
                context.Task = task;
                return false;
            }

            var awaiter = task.GetAwaiter();

            awaiter.GetResult();
            context.State.ThrowIfCancellationRequested(context.CancellationToken);
            var instruction = context.Instruction;
            var ic = instruction.C;

            if (ic != 0)
            {
                var resultCount = ic - 1;
                var stack = context.Stack;
                var top = instruction.A + context.FrameBase + resultCount;
                stack.EnsureCapacity(top);
                stack.PopUntil(top);
                stack.NotifyTop(top);
            }

            context.State.PopCallStackFrame();
            return true;
        }
    }

    [AsyncMethodBuilder(typeof(LightAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<int> Call(
        LuaState state,
        int funcIndex,
        int returnBase,
        CancellationToken cancellationToken
    )
    {
        state.ThrowIfCancellationRequested(cancellationToken);
        var stack = state.Stack;
        var newBase = funcIndex + 1;
        var va = stack.Get(funcIndex);
        if (!va.TryReadFunction(out var func))
        {
            if (
                va.TryGetMetamethod(state.GlobalState, MetamethodKeys.Call, out va)
                && va.TryReadFunction(out func)
            )
            {
                newBase--;
            }
            else
            {
                LuaRuntimeException.AttemptInvalidOperation(state, "call", va);
            }
        }

        var (argCount, variableArgumentCount) = PrepareForFunctionCall(state, func, newBase);
        newBase += variableArgumentCount;
        var newFrame = new CallStackFrame
        {
            Base = newBase,
            VariableArgumentCount = variableArgumentCount,
            Function = func,
            ReturnBase = returnBase,
        };

        state.PushCallStackFrame(newFrame);
        var entered = state.EnterExecution();
        try
        {
            var functionContext = new LuaFunctionExecutionContext
            {
                State = state,
                ArgumentCount = argCount,
                ReturnFrameBase = returnBase,
            };
            if (state.CallOrReturnHookMask.Value != 0 && !state.IsInHook)
                await ExecuteCallHook(functionContext, cancellationToken);
            else
                await func.Func(functionContext, cancellationToken);

            state.ThrowIfCancellationRequested(cancellationToken);
            return state.Stack.Count - returnBase;
        }
        catch (OperationCanceledException operationCanceledException)
        {
            if (operationCanceledException is not LuaCanceledException)
            {
                throw new LuaCanceledException(
                    state,
                    cancellationToken,
                    operationCanceledException
                );
            }

            throw;
        }
        catch (Exception exception) when (state.ErrorHandlerIndex != 0)
        {
            var handled = await state.HandleErrorAsync(exception, cancellationToken);
            throw handled;
        }
        finally
        {
            state.PopCallStackFrame();
            state.ExitExecution(entered);
        }
    }

    static void CallPostOperation(VirtualMachineExecutionContext context)
    {
        var instruction = context.Instruction;
        var ic = instruction.C;

        if (ic != 0)
        {
            var resultCount = ic - 1;
            var stack = context.Stack;
            var top = instruction.A + context.FrameBase + resultCount;
            stack.EnsureCapacity(top);
            stack.PopUntil(top);
            stack.NotifyTop(top);
        }
    }

    static bool TailCall(VirtualMachineExecutionContext context, out bool doRestart)
    {
        context.ThrowIfCancellationRequested();
        var instruction = context.Instruction;
        var stack = context.Stack;
        var RA = instruction.A + context.FrameBase;
        var newBase = RA + 1;
        var isMetamethod = false;
        var state = context.State;

        state.CloseUpValues(context.FrameBase);

        var va = stack.Get(RA);
        if (!va.TryReadFunction(out var func))
        {
            if (
                va.TryGetMetamethod(state.GlobalState, MetamethodKeys.Call, out var metamethod)
                && metamethod.TryReadFunction(out func)
            )
            {
                isMetamethod = true;
                newBase -= 1;
            }
            else
            {
                LuaRuntimeException.AttemptInvalidOperation(
                    GetstateWithCurrentPc(context),
                    "call",
                    metamethod
                );
            }
        }

        var (argumentCount, variableArgumentCount) = PrepareForFunctionTailCall(
            state,
            func,
            instruction,
            newBase,
            isMetamethod
        );
        var argumentBase = context.FrameBase - context.VariableArgumentCount;
        newBase = argumentBase + variableArgumentCount;
        stack.PopUntil(newBase + argumentCount);

        var lastFrame = state.GetCurrentFrame();
        // Ordinary calls reserve a callable/result slot immediately before their arguments.
        if (lastFrame.ReturnBase == argumentBase - 1)
            stack.Get(lastFrame.ReturnBase) = func;
        state.LastPc = context.Pc;
        state.LastCallerPrototype = context.Prototype;
        var newFrame = func.CreateNewTailCallFrame(
            context,
            newBase,
            lastFrame.ReturnBase,
            variableArgumentCount
        );

        newFrame.CallerInstructionIndex = lastFrame.CallerInstructionIndex;
        newFrame.Flags |= lastFrame.Flags & CallStackFrameFlags.ReversedLe;
        state.ReplaceCallStackFrame(newFrame);
        // Release the replaced closure before a hook or native tail callee can suspend.
        context.LuaClosure = null!;

        var isLuaClosure = func is LuaClosure;
        if (!isLuaClosure)
            context.RecordNativeTailCaller(lastFrame.IsTailCall);

        if (state.CallOrReturnHookMask.Value != 0 && !context.State.IsInHook)
        {
            context.PostOperation = PostOperationType.TailCall;
            context.Task = ExecuteCallHook(context, newFrame, argumentCount, true);
            doRestart = false;
            return false;
        }

        if (isLuaClosure)
        {
            context.Push(newFrame);
            doRestart = true;
            return true;
        }

        doRestart = false;
        var task = func.Func(
            new()
            {
                State = state,
                ArgumentCount = argumentCount,
                ReturnFrameBase = lastFrame.ReturnBase,
            },
            context.CancellationToken
        );

        if (!task.IsCompleted)
        {
            context.PostOperation = PostOperationType.TailCall;
            context.Task = task;
            return false;
        }

        task.GetAwaiter().GetResult();
        context.ThrowIfCancellationRequested();
        if (
            !context.PopFromBuffer(lastFrame.ReturnBase, context.Stack.Count - lastFrame.ReturnBase)
        )
        {
            return true;
        }

        doRestart = true;
        return true;
    }

    static bool TForCall(VirtualMachineExecutionContext context, out bool doRestart)
    {
        context.ThrowIfCancellationRequested();
        doRestart = false;
        var instruction = context.Instruction;
        var stack = context.Stack;
        var RA = instruction.A + context.FrameBase;
        var isMetamethod = false;
        var iteratorRaw = stack.Get(RA);
        if (!iteratorRaw.TryReadFunction(out var iterator))
        {
            if (
                iteratorRaw.TryGetMetamethod(
                    context.GlobalState,
                    MetamethodKeys.Call,
                    out var metamethod
                ) && metamethod.TryReadFunction(out iterator)
            )
            {
                isMetamethod = true;
            }
            else
            {
                LuaRuntimeException.AttemptInvalidOperation(
                    GetstateWithCurrentPc(context),
                    "call",
                    metamethod
                );
            }
        }

        // Fast path: a loop over a builtin iterator, i.e. `for k, v in pairs(t)` or `ipairs(t)`.
        // Those are C# functions, so the generic path below pays a full Lua->C# call per
        // KEY (frame push, argument marshalling through the generic `TryRead` dispatch
        // chain, delegate invoke, frame pop). Traversing the table in place removes that
        // call entirely; the observable result (the two values written at RA+3/RA+4 and the
        // final stack top) is identical. Skipped whenever a hook or a pending exception
        // needs the frame to exist, and for `__call`-dispatched iterators, where the
        // arguments differ.
        if (
            iterator.BuiltinIterator is not BuiltinIterator.None
            && !isMetamethod
            && context.State.CurrentException is null
            && (context.State.CallOrReturnHookMask.Value == 0 || context.State.IsInHook)
            && stack.Get(RA + 1).TryReadTable(out var iteratedTable)
            && (
                iterator.BuiltinIterator is BuiltinIterator.Next
                    ? TForCallNext(context, iteratedTable, RA)
                    : TForCallIPairs(context, iteratedTable, RA)
            )
        )
        {
            return true;
        }

        var newBase = RA + 3 + instruction.C;
        // Iterator arguments are scratch slots beyond the loop variables and
        // can extend past the prototype's reserved register window.
        stack.EnsureCapacity(newBase + (isMetamethod ? 3 : 2));

        if (isMetamethod)
        {
            stack.Get(newBase) = iteratorRaw;
            stack.Get(newBase + 1) = stack.Get(RA + 1);
            stack.Get(newBase + 2) = stack.Get(RA + 2);
            stack.SetTop(newBase + 3);
        }
        else
        {
            stack.Get(newBase) = stack.Get(RA + 1);
            stack.Get(newBase + 1) = stack.Get(RA + 2);
            stack.SetTop(newBase + 2);
        }

        var (argumentCount, variableArgumentCount) = PrepareForFunctionCall(
            context.State,
            iterator,
            newBase
        );
        newBase += variableArgumentCount;

        stack.PopUntil(newBase + argumentCount);

        var newFrame = iterator.CreateNewFrame(context, newBase, RA + 3, variableArgumentCount);
        context.State.PushCallStackFrame(newFrame);
        if (context.State.CallOrReturnHookMask.Value != 0 && !context.State.IsInHook)
        {
            context.PostOperation = PostOperationType.TForCall;
            context.Task = ExecuteCallHook(context, newFrame, stack.Count - newBase);
            doRestart = false;
            return false;
        }

        if (iterator is LuaClosure)
        {
            context.Push(newFrame);
            doRestart = true;
            return true;
        }

        var task = iterator.Func(
            new()
            {
                State = context.State,
                ArgumentCount = stack.Count - newBase,
                ReturnFrameBase = newFrame.ReturnBase,
            },
            context.CancellationToken
        );
        if (!task.IsCompleted)
        {
            context.PostOperation = PostOperationType.TForCall;
            context.Task = task;

            return false;
        }

        task.GetAwaiter().GetResult();
        context.ThrowIfCancellationRequested();
        context.State.PopCallStackFrame();
        TForCallPostOperation(context);
        return true;
    }

    /// <summary>
    /// Runs one step of a loop over the builtin <c>next</c>: exactly what
    /// <c>BasicLibrary.Next</c> plus <see cref="TForCallPostOperation"/> do, but without
    /// entering the C# function. Returns false, having changed nothing, when the control key is not
    /// in the table: the generic path then raises the error with <c>next</c>'s own frame in place.
    /// </summary>
    static bool TForCallNext(VirtualMachineExecutionContext context, LuaTable table, int RA)
    {
        var stack = context.Stack;
        var control = stack.Get(RA + 2);

        // Fast path: a table whose storage is array-only. `next` is then a scan of the array part,
        // which this walks directly instead of paying the storage dispatch and key/value pair
        // copies of the generic path on every step.
        if (table.TryGetArrayOnlySpan(out var array))
        {
            int start;
            if (control.Type is LuaValueType.Nil)
            {
                start = 0;
            }
            else if (!LuaTableArrayPart.TryGetIndex(control, array.Length, out start))
            {
                // Not a key of this table: let the generic path raise "invalid key to 'next'".
                return false;
            }

            for (var i = start; i < array.Length; i++)
            {
                var value = array[i];
                if (value.Type is LuaValueType.Nil)
                {
                    continue;
                }

                WriteIteratorResults(context, RA, new LuaValue(i + 1), value);
                context.NextIteratorTable = null;
                context.NextIteratorSlot = -1;
                return true;
            }

            WriteIteratorResults(context, RA, default, default);
            context.NextIteratorTable = null;
            context.NextIteratorSlot = -1;
            return true;
        }

        KeyValuePair<LuaValue, LuaValue> pair = default;
        var slot = -1;
        bool hasPair;

        // `next` is handed the key the previous step returned, so the slot that key occupies
        // is already known. Validate it instead of re-hashing the key: slots only move on a
        // swap-erase removal (which string tables have no production caller for) and vanish
        // on clear, so a stale cursor reads as a miss and falls back to the hash path.
        if (
            ReferenceEquals(table, context.NextIteratorTable)
            && table.SlotStillHolds(context.NextIteratorSlot, control)
        )
        {
            hasPair = table.TryNextFromSlot(context.NextIteratorSlot, out pair, out slot);
        }
        else
        {
            // No cursor to resume from -- the first step (control is nil), or a key whose slot is
            // not where the cursor says. Take the entry the ordinary way, but keep the slot it
            // reports: that is what arms the cursor for the following steps, so the walk pays for
            // re-hashing the control key once per table instead of once per step.
            var status = table.TryGetNextStatus(control, out pair, out slot);
            if (status == LuaNextStatus.InvalidKey)
            {
                return false;
            }

            hasPair = status == LuaNextStatus.Found;
        }

        WriteIteratorResults(context, RA, pair.Key, pair.Value);
        context.NextIteratorTable = hasPair ? table : null;
        context.NextIteratorSlot = slot;
        return true;
    }

    /// <summary>One step of the iterator <c>ipairs</c> returns. False when the control variable is
    /// not a number, which is for the iterator itself to report.</summary>
    static bool TForCallIPairs(VirtualMachineExecutionContext context, LuaTable table, int RA)
    {
        ref var control = ref context.Stack.Get(RA + 2);
        double index;
        if (control.Type is LuaValueType.Number)
        {
            index = Math.Truncate(control.ReadAsDouble());
        }
        else if (control.Type is LuaValueType.Integer)
        {
            index = control.ReadAsInt64();
        }
        else
        {
            return false;
        }

        LuaValue key = index + 1;
        ref readonly var value = ref table.FindIndexed(key);
        if (Unsafe.IsNullRef(in value) || value.Type is LuaValueType.Nil)
        {
            WriteIteratorResults(context, RA, default, default);
        }
        else
        {
            WriteIteratorResults(context, RA, key, value);
        }

        return true;
    }

    /// <summary>
    /// Same write sequence as <c>Return(key, value)</c> followed by
    /// <see cref="TForCallPostOperation"/>: results over the return base, then the top at A + 3 + C so
    /// that extra loop variables read as nil.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void WriteIteratorResults(
        VirtualMachineExecutionContext context,
        int RA,
        in LuaValue key,
        in LuaValue value
    )
    {
        var stack = context.Stack;
        var returnBase = RA + 3;
        var c = context.Instruction.C;
        if (c == 2)
        {
            stack.SetTop(returnBase + 2);
            stack.FastGet(returnBase) = key;
            stack.FastGet(returnBase + 1) = value;
            return;
        }

        if (c == 1)
        {
            stack.SetTop(returnBase + 1);
            stack.FastGet(returnBase) = key;
            return;
        }

        stack.SetTop(returnBase + 2);
        stack.FastGet(returnBase) = key;
        stack.FastGet(returnBase + 1) = value;
        stack.SetTop(returnBase + c);
    }

    // ReSharper disable once InconsistentNaming
    static void TForCallPostOperation(VirtualMachineExecutionContext context)
    {
        var stack = context.Stack;
        var instruction = context.Instruction;
        var RA = instruction.A + context.FrameBase;
        stack.SetTop(RA + instruction.C + 3);
    }

    static void SetList(VirtualMachineExecutionContext context)
    {
        var instruction = context.Instruction;
        var stack = context.Stack;
        var RA = instruction.A + context.FrameBase;

        if (!stack.Get(RA).TryReadTable(out var table))
        {
            throw new LuaRuntimeException(GetstateWithCurrentPc(context), "internal error");
        }

        var count = instruction.B == 0 ? stack.Count - (RA + 1) : instruction.B;
        var c = instruction.C;
        if (c == 0)
        {
            context.Pc++;
            c = context.Prototype.Code[context.Pc].Ax;
        }

        table.SetArrayValues((c - 1) * 50, stack.GetBuffer().Slice(RA + 1, count));
        stack.PopUntil(RA + 1);
    }

    static void ComparePostOperation(
        VirtualMachineExecutionContext context,
        int lastTop,
        Span<LuaValue> results,
        CallStackFrameFlags flags
    )
    {
        var compareResult = results.Length != 0 && results[0].ToBoolean();
        if ((flags & CallStackFrameFlags.ReversedLe) != 0)
        {
            compareResult = !compareResult;
        }
        if (compareResult != (context.Instruction.A == 1))
        {
            context.Pc++;
        }

        results.Clear();
        context.Stack.PopUntil(lastTop);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ref readonly LuaValue RKB(
        ref LuaValue stack,
        ref LuaValue constants,
        Instruction instruction
    )
    {
        var index = instruction.B;
        return ref index >= 256
            ? ref Unsafe.Add(ref constants, index - 256)
            : ref Unsafe.Add(ref stack, index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ref readonly LuaValue RKC(
        ref LuaValue stack,
        ref LuaValue constants,
        Instruction instruction
    )
    {
        var index = instruction.C;
        return ref index >= 256
            ? ref Unsafe.Add(ref constants, index - 256)
            : ref Unsafe.Add(ref stack, index);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool GetTableValueSlowPath(
        LuaValue table,
        LuaValue key,
        VirtualMachineExecutionContext context,
        out LuaValue value,
        out bool doRestart
    )
    {
        const int MAX_LOOP = 100;
        doRestart = false;
        var skip = table.Type == LuaValueType.Table;
        for (var i = 0; i < MAX_LOOP; i++)
        {
            var targetTable = table;
            if (table.TryReadTable(out var luaTable))
            {
                if (!skip && luaTable.TryGetValue(key, out value))
                {
                    return true;
                }

                skip = false;

                var metatable = luaTable.Metatable;
                if (metatable != null && metatable.TryGetValue(MetamethodKeys.Index, out table))
                {
                    goto Function;
                }

                value = default;
                return true;
            }

            if (
                !table.TryGetMetamethod(
                    context.GlobalState,
                    MetamethodKeys.Index,
                    out var metatableValue
                )
            )
            {
                ThrowInvalidOperationForNoIndex(context, i, table);
            }

            table = metatableValue;
            Function:
            if (table.TryReadFunction(out var function))
            {
                return CallGetTableFunc(
                    targetTable,
                    function,
                    key,
                    context,
                    out value,
                    out doRestart
                );
            }
        }

        throw new LuaRuntimeException(GetstateWithCurrentPc(context), "loop in gettable");

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ThrowInvalidOperationForNoIndex(
            VirtualMachineExecutionContext context,
            int loopCount,
            in LuaValue table
        )
        {
            if (loopCount != 0)
            {
                LuaRuntimeException.AttemptInvalidOperation(
                    GetstateWithCurrentPc(context),
                    "index",
                    table
                );
            }
            else if (context.Instruction.OpCode != OpCode.GetTabUp)
            {
                LuaRuntimeException.AttemptInvalidOperationOnLuaStack(
                    GetstateWithCurrentPc(context),
                    "index",
                    context.Pc,
                    context.Instruction.B
                );
            }
            else
            {
                LuaRuntimeException.AttemptInvalidOperationOnUpValues(
                    GetstateWithCurrentPc(context),
                    "index",
                    context.Instruction.B
                );
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool CallGetTableFunc(
        LuaValue table,
        LuaFunction indexTable,
        LuaValue key,
        VirtualMachineExecutionContext context,
        out LuaValue result,
        out bool doRestart
    )
    {
        doRestart = false;
        var stack = context.Stack;
        var newBase = stack.Count;
        stack.Push(table);
        stack.Push(key);
        var (argCount, varArgCount) = PrepareForFunctionCall(context.State, indexTable, newBase);
        newBase += varArgCount;
        var newFrame = indexTable.CreateNewFrame(context, newBase, newBase, varArgCount);

        context.State.PushCallStackFrame(newFrame);
        if (context.State.CallOrReturnHookMask.Value != 0 && !context.State.IsInHook)
        {
            context.PostOperation =
                context.Instruction.OpCode == OpCode.Self
                    ? PostOperationType.Self
                    : PostOperationType.SetResult;
            context.Task = ExecuteCallHook(context, newFrame, argCount);
            doRestart = false;
            result = default;
            return false;
        }

        if (indexTable is LuaClosure)
        {
            context.Push(newFrame);
            doRestart = true;
            result = default;
            return true;
        }

        var task = indexTable.Func(
            new()
            {
                State = context.State,
                ArgumentCount = argCount,
                ReturnFrameBase = newFrame.ReturnBase,
            },
            context.CancellationToken
        );

        if (!task.IsCompleted)
        {
            context.PostOperation =
                context.Instruction.OpCode == OpCode.Self
                    ? PostOperationType.Self
                    : PostOperationType.SetResult;
            context.Task = task;
            result = default;
            return false;
        }

        task.GetAwaiter().GetResult();
        var results = stack.AsSpan()[newFrame.ReturnBase..];
        result = results.Length == 0 ? default : results[0];
        context.State.PopCallStackFrameWithStackPop();
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static ValueTask<LuaValue> ExecuteGetTableSlowPath(
        LuaState state,
        LuaValue table,
        LuaValue key,
        CancellationToken ct,
        bool isHostCall = false
    )
    {
        const int MAX_LOOP = 100;
        var skip = table.Type == LuaValueType.Table;
        for (var i = 0; i < MAX_LOOP; i++)
        {
            var targetTable = table;
            if (table.TryReadTable(out var luaTable))
            {
                if (!skip && luaTable.TryGetValue(key, out var value))
                {
                    return new(value);
                }

                skip = false;

                var metatable = luaTable.Metatable;
                if (metatable != null && metatable.TryGetValue(MetamethodKeys.Index, out table))
                {
                    goto Function;
                }

                return default;
            }

            if (
                !table.TryGetMetamethod(
                    state.GlobalState,
                    MetamethodKeys.Index,
                    out var metatableValue
                )
            )
            {
                LuaRuntimeException.AttemptInvalidOperation(state, "index", table);
            }

            table = metatableValue;
            Function:
            if (table.TryReadFunction(out var function))
            {
                return CallGetTableFunc(state, function, targetTable, key, ct, isHostCall);
            }
        }

        throw new LuaRuntimeException(state, "loop in gettable");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [AsyncMethodBuilder(typeof(LightAsyncValueTaskMethodBuilder<>))]
    static async ValueTask<LuaValue> CallGetTableFunc(
        LuaState state,
        LuaFunction indexTable,
        LuaValue table,
        LuaValue key,
        CancellationToken ct,
        bool isHostCall
    )
    {
        var stack = state.Stack;
        var top = stack.Count;
        var framePushed = false;
        var entered = state.EnterExecution();
        var previousHandler = isHostCall ? state.ErrorHandlerIndex : 0;
        if (previousHandler != 0)
            state.ErrorHandlerIndex = 0;
        try
        {
            stack.Push(table);
            stack.Push(key);
            var (argCount, varArgCount) = PrepareForFunctionCall(state, indexTable, top);

            var newFrame = new CallStackFrame
            {
                Base = top + varArgCount,
                VariableArgumentCount = varArgCount,
                Function = indexTable,
                ReturnBase = top,
            };

            state.PushCallStackFrame(newFrame);
            framePushed = true;
            var functionContext = new LuaFunctionExecutionContext
            {
                State = state,
                ArgumentCount = argCount,
                ReturnFrameBase = top,
            };
            if (state.CallOrReturnHookMask.Value != 0 && !state.IsInHook)
                await ExecuteCallHook(functionContext, ct);
            else
                await indexTable.Func(functionContext, ct);
            var results = stack.AsSpan()[top..];
            return results.Length == 0 ? default : results[0];
        }
        catch (Exception exception)
            when (state.ErrorHandlerIndex != 0 && exception is not OperationCanceledException)
        {
            throw await state.HandleErrorAsync(exception, ct);
        }
        finally
        {
            if (previousHandler != 0)
                state.ErrorHandlerIndex = previousHandler;
            if (framePushed)
                state.PopCallStackFrameWithStackPop(top);
            else
                stack.PopUntil(top);
            state.ExitExecution(entered);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool SetTableValueSlowPath(
        LuaValue table,
        LuaValue key,
        LuaValue value,
        VirtualMachineExecutionContext context,
        out bool doRestart
    )
    {
        const int MAX_LOOP = 100;
        doRestart = false;
        var skip = table.Type == LuaValueType.Table;
        for (var i = 0; i < MAX_LOOP; i++)
        {
            var targetTable = table;
            if (table.TryReadTable(out var luaTable))
            {
                ref var valueRef = ref skip
                    ? ref Unsafe.NullRef<LuaValue>()
                    : ref luaTable.FindValueForWrite(key);
                skip = false;
                if (!Unsafe.IsNullRef(ref valueRef) && valueRef.Type != LuaValueType.Nil)
                {
                    luaTable.SetExistingValue(key, ref valueRef, value);
                    return true;
                }

                var metatable = luaTable.Metatable;
                if (metatable == null || !metatable.TryGetValue(MetamethodKeys.NewIndex, out table))
                {
                    luaTable[key] = value;
                    return true;
                }

                goto Function;
            }

            if (
                !table.TryGetMetamethod(
                    context.GlobalState,
                    MetamethodKeys.NewIndex,
                    out var metatableValue
                )
            )
            {
                ThrowInvalidOperationForNoNewIndex(context, i, table);
            }

            table = metatableValue;

            Function:
            if (table.TryReadFunction(out var function))
            {
                context.PostOperation = PostOperationType.DiscardResults;
                return CallSetTableFunc(targetTable, function, key, value, context, out doRestart);
            }
        }

        throw new LuaRuntimeException(GetstateWithCurrentPc(context), "loop in settable");

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ThrowInvalidOperationForNoNewIndex(
            VirtualMachineExecutionContext context,
            int loopCount,
            in LuaValue table
        )
        {
            if (loopCount != 0)
            {
                LuaRuntimeException.AttemptInvalidOperation(
                    GetstateWithCurrentPc(context),
                    "index",
                    table
                );
            }
            else if (context.Instruction.OpCode != OpCode.SetTabUp)
            {
                LuaRuntimeException.AttemptInvalidOperationOnLuaStack(
                    GetstateWithCurrentPc(context),
                    "index",
                    context.Pc,
                    context.Instruction.A
                );
            }
            else
            {
                LuaRuntimeException.AttemptInvalidOperationOnUpValues(
                    GetstateWithCurrentPc(context),
                    "index",
                    context.Instruction.A
                );
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool CallSetTableFunc(
        LuaValue table,
        LuaFunction newIndexFunction,
        LuaValue key,
        LuaValue value,
        VirtualMachineExecutionContext context,
        out bool doRestart
    )
    {
        doRestart = false;
        var state = context.State;
        var stack = state.Stack;
        var newBase = stack.Count;
        stack.Push(table);
        stack.Push(key);
        stack.Push(value);
        var (argCount, varArgCount) = PrepareForFunctionCall(state, newIndexFunction, newBase);
        newBase += varArgCount;
        var newFrame = newIndexFunction.CreateNewFrame(context, newBase, newBase, varArgCount);

        context.State.PushCallStackFrame(newFrame);
        if (context.State.CallOrReturnHookMask.Value != 0 && !context.State.IsInHook)
        {
            context.PostOperation = PostOperationType.DiscardResults;
            context.Task = ExecuteCallHook(context, newFrame, argCount);
            doRestart = false;
            return false;
        }

        if (newIndexFunction is LuaClosure)
        {
            context.Push(newFrame);
            doRestart = true;
            return true;
        }

        var task = newIndexFunction.Func(
            new()
            {
                State = state,
                ArgumentCount = argCount,
                ReturnFrameBase = newFrame.ReturnBase,
            },
            context.CancellationToken
        );
        if (!task.IsCompleted)
        {
            context.PostOperation = PostOperationType.DiscardResults;
            context.Task = task;
            return false;
        }

        task.GetAwaiter().GetResult();
        state.PopCallStackFrameWithStackPop();
        return true;
    }

    internal static ValueTask ExecuteSetTableSlowPath(
        LuaState state,
        LuaValue table,
        LuaValue key,
        LuaValue value,
        CancellationToken ct,
        bool isHostCall = false
    )
    {
        const int MAX_LOOP = 100;
        var skip = table.Type == LuaValueType.Table;
        for (var i = 0; i < MAX_LOOP; i++)
        {
            var targetTable = table;
            if (table.TryReadTable(out var luaTable))
            {
                ref var valueRef = ref skip
                    ? ref Unsafe.NullRef<LuaValue>()
                    : ref luaTable.FindValueForWrite(key);
                skip = false;
                if (!Unsafe.IsNullRef(ref valueRef) && valueRef.Type != LuaValueType.Nil)
                {
                    luaTable.SetExistingValue(key, ref valueRef, value);
                    return default;
                }

                var metatable = luaTable.Metatable;
                if (metatable == null || !metatable.TryGetValue(MetamethodKeys.NewIndex, out table))
                {
                    luaTable[key] = value;
                    return default;
                }

                goto Function;
            }

            if (
                !table.TryGetMetamethod(
                    state.GlobalState,
                    MetamethodKeys.NewIndex,
                    out var metatableValue
                )
            )
            {
                LuaRuntimeException.AttemptInvalidOperation(state, "index", table);
            }

            table = metatableValue;

            Function:
            if (table.TryReadFunction(out var function))
            {
                return CallSetTableFunc(state, function, targetTable, key, value, ct, isHostCall);
            }
        }

        throw new LuaRuntimeException(state, "loop in settable");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [AsyncMethodBuilder(typeof(LightAsyncValueTaskMethodBuilder))]
    static async ValueTask CallSetTableFunc(
        LuaState state,
        LuaFunction newIndexFunction,
        LuaValue table,
        LuaValue key,
        LuaValue value,
        CancellationToken ct,
        bool isHostCall
    )
    {
        var stack = state.Stack;
        var top = stack.Count;
        var framePushed = false;
        var entered = state.EnterExecution();
        var previousHandler = isHostCall ? state.ErrorHandlerIndex : 0;
        if (previousHandler != 0)
            state.ErrorHandlerIndex = 0;
        try
        {
            stack.Push(table);
            stack.Push(key);
            stack.Push(value);
            var (argCount, varArgCount) = PrepareForFunctionCall(state, newIndexFunction, top);

            var newFrame = new CallStackFrame
            {
                Base = top + varArgCount,
                VariableArgumentCount = varArgCount,
                Function = newIndexFunction,
                ReturnBase = top,
            };

            state.PushCallStackFrame(newFrame);
            framePushed = true;
            var functionContext = new LuaFunctionExecutionContext
            {
                State = state,
                ArgumentCount = argCount,
                ReturnFrameBase = top,
            };
            if (state.CallOrReturnHookMask.Value != 0 && !state.IsInHook)
            {
                await ExecuteCallHook(functionContext, ct);
            }
            else
            {
                await newIndexFunction.Func(functionContext, ct);
            }
        }
        catch (Exception exception)
            when (state.ErrorHandlerIndex != 0 && exception is not OperationCanceledException)
        {
            throw await state.HandleErrorAsync(exception, ct);
        }
        finally
        {
            if (previousHandler != 0)
                state.ErrorHandlerIndex = previousHandler;
            if (framePushed)
                state.PopCallStackFrameWithStackPop(top);
            else
                stack.PopUntil(top);
            state.ExitExecution(entered);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool ExecuteBinaryOperationMetaMethod(
        LuaValue vb,
        LuaValue vc,
        VirtualMachineExecutionContext context,
        OpCode opCode,
        out bool doRestart
    )
    {
        var (name, description) = opCode.GetNameAndDescription();
        doRestart = false;
        if (
            vb.TryGetMetamethod(context.GlobalState, name, out var metamethod)
            || vc.TryGetMetamethod(context.GlobalState, name, out metamethod)
        )
        {
            var stack = context.Stack;
            var newBase = stack.Count;
            var func = PrepareOperationMetamethod(context.State, metamethod, vb, vc, context);
            var (argCount, variableArgumentCount) = PrepareForFunctionCall(
                context.State,
                func,
                newBase
            );
            newBase += variableArgumentCount;
            var newFrame = func.CreateNewFrame(context, newBase, newBase, variableArgumentCount);

            context.State.PushCallStackFrame(newFrame);
            if (context.State.CallOrReturnHookMask.Value != 0 && !context.State.IsInHook)
            {
                context.PostOperation = PostOperationType.SetResult;
                context.Task = ExecuteCallHook(context, newFrame, argCount);
                doRestart = false;
                return false;
            }

            if (func is LuaClosure)
            {
                context.Push(newFrame);
                doRestart = true;
                return true;
            }

            var task = func.Func(
                new()
                {
                    State = context.State,
                    ArgumentCount = argCount,
                    ReturnFrameBase = newFrame.ReturnBase,
                },
                context.CancellationToken
            );

            if (!task.IsCompleted)
            {
                context.PostOperation = PostOperationType.SetResult;
                context.Task = task;
                return false;
            }

            var resultCount = task.GetAwaiter().GetResult();
            var destIndex = context.Instruction.A + context.FrameBase;
            if (newFrame.ReturnBase != destIndex)
            {
                stack.Get(destIndex) =
                    resultCount != 0 ? stack.FastGet(newFrame.ReturnBase) : default;
            }

            stack.PopUntil(Math.Max(destIndex + 1, newFrame.Base - newFrame.VariableArgumentCount));
            context.State.PopCallStackFrame();
            return true;
        }

        LuaRuntimeException.AttemptInvalidOperationOnLuaStack(
            GetstateWithCurrentPc(context),
            description,
            context.Pc,
            context.Instruction.B,
            context.Instruction.C
        );
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static ValueTask<LuaValue> ExecuteBinaryOperationMetaMethod(
        LuaState state,
        LuaValue vb,
        LuaValue vc,
        OpCode opCode,
        CancellationToken ct
    )
    {
        try
        {
            var (name, description) = opCode.GetNameAndDescription();

            if (
                vb.TryGetMetamethod(state.GlobalState, name, out var metamethod)
                || vc.TryGetMetamethod(state.GlobalState, name, out metamethod)
            )
            {
                return InvokeOperationMetamethod(state, metamethod, vb, vc, ct, isHostCall: true);
            }

            LuaRuntimeException.AttemptInvalidOperation(state, description, vb, vc);
            return default;
        }
        catch (Exception exception)
        {
            // Match the async entry point's faulted-ValueTask behavior.
            return new(Task.FromException<LuaValue>(exception));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool ExecuteUnaryOperationMetaMethod(
        LuaValue vb,
        VirtualMachineExecutionContext context,
        OpCode opCode,
        out bool doRestart
    )
    {
        var (name, description) = opCode.GetNameAndDescription();
        doRestart = false;
        var stack = context.Stack;
        if (vb.TryGetMetamethod(context.GlobalState, name, out var metamethod))
        {
            var newBase = stack.Count;
            var func = PrepareOperationMetamethod(context.State, metamethod, vb, vb, context);
            var (argCount, variableArgumentCount) = PrepareForFunctionCall(
                context.State,
                func,
                newBase
            );
            newBase += variableArgumentCount;

            var newFrame = func.CreateNewFrame(context, newBase, newBase, variableArgumentCount);

            context.State.PushCallStackFrame(newFrame);
            if (context.State.CallOrReturnHookMask.Value != 0 && !context.State.IsInHook)
            {
                context.PostOperation = PostOperationType.SetResult;
                context.Task = ExecuteCallHook(context, newFrame, argCount);
                doRestart = false;
                return false;
            }

            if (func is LuaClosure)
            {
                context.Push(newFrame);
                doRestart = true;
                return true;
            }

            var task = func.Func(
                new()
                {
                    State = context.State,
                    ArgumentCount = argCount,
                    ReturnFrameBase = newFrame.ReturnBase,
                },
                context.CancellationToken
            );

            if (!task.IsCompleted)
            {
                context.PostOperation = PostOperationType.SetResult;
                context.Task = task;
                return false;
            }

            var resultCount = task.GetAwaiter().GetResult();
            var destIndex = context.Instruction.A + context.FrameBase;
            if (newFrame.ReturnBase != destIndex)
            {
                stack.Get(destIndex) =
                    resultCount != 0 ? stack.FastGet(newFrame.ReturnBase) : default;
            }

            stack.PopUntil(Math.Max(destIndex + 1, newFrame.Base - newFrame.VariableArgumentCount));
            context.State.PopCallStackFrame();
            return true;
        }

        if (opCode == OpCode.Len && vb.TryReadTable(out var table))
        {
            var RA = context.Instruction.A + context.FrameBase;
            stack.Get(RA) = table.ArrayLength;
            stack.NotifyTop(RA + 1);
            return true;
        }

        LuaRuntimeException.AttemptInvalidOperationOnLuaStack(
            GetstateWithCurrentPc(context),
            description,
            context.Pc,
            context.Instruction.B
        );
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static ValueTask<LuaValue> ExecuteUnaryOperationMetaMethod(
        LuaState state,
        LuaValue vb,
        OpCode opCode,
        CancellationToken cancellationToken,
        bool isHostCall
    )
    {
        try
        {
            state.ThrowIfCancellationRequested(cancellationToken);

            var (name, description) = opCode.GetNameAndDescription();

            if (vb.TryGetMetamethod(state.GlobalState, name, out var metamethod))
            {
                return InvokeOperationMetamethod(
                    state,
                    metamethod,
                    vb,
                    vb,
                    cancellationToken,
                    isHostCall
                );
            }

            if (opCode == OpCode.Len && vb.TryReadTable(out var table))
                return new(table.ArrayLength);

            LuaRuntimeException.AttemptInvalidOperation(state, description, vb);
            return default;
        }
        catch (Exception exception)
        {
            // Match the async entry point's faulted-ValueTask behavior.
            return new(Task.FromException<LuaValue>(exception));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static LuaFunction PrepareOperationMetamethod(
        LuaState state,
        LuaValue metamethod,
        LuaValue left,
        LuaValue right,
        VirtualMachineExecutionContext? context = null
    )
    {
        var stack = state.Stack;
        var callable = metamethod;
        if (!metamethod.TryReadFunction(out var function))
        {
            if (
                !metamethod.TryGetMetamethod(state.GlobalState, MetamethodKeys.Call, out metamethod)
                || !metamethod.TryReadFunction(out function)
            )
                LuaRuntimeException.AttemptInvalidOperation(
                    context == null ? state : GetstateWithCurrentPc(context),
                    "call",
                    metamethod
                );
            stack.PushRange(callable, left, right);
        }
        else
            stack.PushRange(left, right);

        return function;
    }

    static ValueTask<LuaValue> InvokeOperationMetamethod(
        LuaState state,
        LuaValue metamethod,
        LuaValue left,
        LuaValue right,
        CancellationToken cancellationToken,
        bool isHostCall
    )
    {
        var top = state.Stack.Count;
        var function = PrepareOperationMetamethod(state, metamethod, left, right);
        return InvokeOperationMetamethod(state, function, top, cancellationToken, isHostCall);
    }

    [AsyncMethodBuilder(typeof(LightAsyncValueTaskMethodBuilder<>))]
    static async ValueTask<LuaValue> InvokeOperationMetamethod(
        LuaState state,
        LuaFunction function,
        int top,
        CancellationToken cancellationToken,
        bool isHostCall
    )
    {
        var stack = state.Stack;
        var framePushed = false;
        var entered = state.EnterExecution();
        var previousHandler = isHostCall ? state.ErrorHandlerIndex : 0;
        if (previousHandler != 0)
            state.ErrorHandlerIndex = 0;
        try
        {
            state.ThrowIfCancellationRequested(cancellationToken);
            var (argumentCount, variableArgumentCount) = PrepareForFunctionCall(
                state,
                function,
                top
            );
            var frame = new CallStackFrame
            {
                Base = top + variableArgumentCount,
                ReturnBase = top,
                VariableArgumentCount = variableArgumentCount,
                Function = function,
            };
            state.PushCallStackFrame(frame);
            framePushed = true;
            var functionContext = new LuaFunctionExecutionContext
            {
                State = state,
                ArgumentCount = argumentCount,
                ReturnFrameBase = top,
            };
            if (state.CallOrReturnHookMask.Value != 0 && !state.IsInHook)
                await ExecuteCallHook(functionContext, cancellationToken);
            else
                await function.Func(functionContext, cancellationToken);
            state.ThrowIfCancellationRequested(cancellationToken);
            return stack.Count > top ? stack.Get(top) : default;
        }
        catch (Exception exception)
            when (state.ErrorHandlerIndex != 0 && exception is not OperationCanceledException)
        {
            throw await state.HandleErrorAsync(exception, cancellationToken);
        }
        finally
        {
            if (previousHandler != 0)
                state.ErrorHandlerIndex = previousHandler;
            if (framePushed)
                state.PopCallStackFrameWithStackPop(top);
            else
                stack.PopUntil(top);
            state.ExitExecution(entered);
        }
    }

    static bool TryGetCompareMetamethod(
        LuaGlobalState state,
        LuaValue left,
        LuaValue right,
        in StringKey name,
        out LuaValue metamethod
    )
    {
        if (name.Value == Metamethods.Eq)
        {
            metamethod = default;
            return left.Type == right.Type
                && left.Type
                    is LuaValueType.Table
                        or LuaValueType.UserData
                        or LuaValueType.UserData2
                && state.TryGetMetatable(left, out var leftMetatable)
                && leftMetatable.TryGetValue(name, out metamethod)
                && state.TryGetMetatable(right, out var rightMetatable)
                && (
                    leftMetatable == rightMetatable
                    || rightMetatable.TryGetValue(name, out var other) && metamethod == other
                );
        }

        return left.TryGetMetamethod(state, name, out metamethod)
            || right.TryGetMetamethod(state, name, out metamethod);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool ExecuteCompareOperationMetaMethod(
        LuaValue vb,
        LuaValue vc,
        VirtualMachineExecutionContext context,
        OpCode opCode,
        out bool doRestart
    )
    {
        var name = opCode.GetName();
        doRestart = false;
        var reverseLe = false;
        ReCheck:
        if (TryGetCompareMetamethod(context.GlobalState, vb, vc, name, out var metamethod))
        {
            var stack = context.Stack;
            var newBase = stack.Count;
            var func = PrepareOperationMetamethod(context.State, metamethod, vb, vc, context);
            var (argCount, varArgCount) = PrepareForFunctionCall(context.State, func, newBase);
            newBase += varArgCount;
            var newFrame = func.CreateNewFrame(context, newBase, newBase, varArgCount);
            if (reverseLe)
            {
                newFrame.Flags |= CallStackFrameFlags.ReversedLe;
            }

            context.State.PushCallStackFrame(newFrame);
            if (context.State.CallOrReturnHookMask.Value != 0 && !context.State.IsInHook)
            {
                context.PostOperation = PostOperationType.Compare;
                context.Task = ExecuteCallHook(context, newFrame, argCount);
                doRestart = false;
                return false;
            }

            if (func is LuaClosure)
            {
                context.Push(newFrame);
                doRestart = true;
                return true;
            }

            var task = func.Func(
                new()
                {
                    State = context.State,
                    ArgumentCount = argCount,
                    ReturnFrameBase = newFrame.ReturnBase,
                },
                context.CancellationToken
            );

            if (!task.IsCompleted)
            {
                context.PostOperation = PostOperationType.Compare;
                context.Task = task;
                return false;
            }

            task.GetAwaiter().GetResult();
            var results = stack.AsSpan()[newFrame.ReturnBase..];
            var compareResult = results.Length > 0 && results[0].ToBoolean();
            compareResult = reverseLe ? !compareResult : compareResult;
            if (compareResult != (context.Instruction.A == 1))
            {
                context.Pc++;
            }

            stack.PopUntil(newFrame.Base - newFrame.VariableArgumentCount);
            context.State.PopCallStackFrame();

            return true;
        }

        if (opCode == OpCode.Le && !reverseLe)
        {
            reverseLe = true;
            name = MetamethodKeys.Lt;
            (vb, vc) = (vc, vb);
            goto ReCheck;
        }

        if (opCode != OpCode.Eq)
        {
            if (reverseLe)
            {
                (vb, vc) = (vc, vb);
            }

            LuaRuntimeException.AttemptInvalidOperation(
                GetstateWithCurrentPc(context),
                "compare",
                vb,
                vc
            );
        }
        else
        {
            if (context.Instruction.A == 1)
            {
                context.Pc++;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [AsyncMethodBuilder(typeof(LightAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<bool> ExecuteCompareOperationMetaMethod(
        LuaState state,
        LuaValue vb,
        LuaValue vc,
        OpCode opCode,
        CancellationToken cancellationToken,
        bool isHostCall
    )
    {
        state.ThrowIfCancellationRequested(cancellationToken);

        var name = opCode.GetName();
        var reverseLe = false;
        ReCheck:
        if (TryGetCompareMetamethod(state.GlobalState, vb, vc, name, out var metamethod))
        {
            var result = await InvokeOperationMetamethod(
                state,
                metamethod,
                vb,
                vc,
                cancellationToken,
                isHostCall
            );
            return reverseLe ? !result.ToBoolean() : result.ToBoolean();
        }

        if (opCode == OpCode.Le && !reverseLe)
        {
            reverseLe = true;
            name = MetamethodKeys.Lt;
            (vb, vc) = (vc, vb);
            goto ReCheck;
        }

        if (opCode != OpCode.Eq)
        {
            if (reverseLe)
            {
                (vb, vc) = (vc, vb);
            }

            var (_, description) = opCode.GetNameAndDescription();
            LuaRuntimeException.AttemptInvalidOperation(state, description, vb, vc);
        }

        return default;
    }

    /// <summary>
    /// Moves <paramref name="argumentCount"/> arguments right by <paramref name="variableArgumentCount"/>
    /// and the variable arguments they shifted past to the front of <paramref name="stackBuffer"/>.
    /// </summary>
    static void MoveVarArgs(Span<LuaValue> stackBuffer, int argumentCount, int variableArgumentCount)
    {
        if (argumentCount <= 8 && variableArgumentCount <= 8)
        {
            // Both moves overlap when either count is small, so copy right-to-left then left-to-right.
            for (var i = argumentCount - 1; i >= 0; i--)
            {
                stackBuffer[i + variableArgumentCount] = stackBuffer[i];
            }

            for (var i = 0; i < variableArgumentCount; i++)
            {
                stackBuffer[i] = stackBuffer[argumentCount + i];
            }
        }
        else
        {
            stackBuffer[..argumentCount].CopyTo(stackBuffer[variableArgumentCount..]);
            stackBuffer.Slice(argumentCount, variableArgumentCount).CopyTo(stackBuffer);
        }
    }

    // If there are variable arguments, the base of the stack is moved by that number and the values of the variable arguments are placed in front of it.
    // see: https://wubingzheng.github.io/build-lua-in-rust/en/ch08-02.arguments.html
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void PrepareVariableArgument(
        LuaStack stack,
        int argumentCount,
        int variableArgumentCount
    )
    {
        var top = stack.Count;
        var newBase = stack.Count - argumentCount;
        var temp = newBase;
        newBase += variableArgumentCount;
        stack.EnsureCapacity(newBase + argumentCount);
        stack.NotifyTop(newBase + argumentCount);
        var stackBuffer = stack.GetBuffer()[temp..];
        MoveVarArgs(stackBuffer, argumentCount, variableArgumentCount);

        stack.PopUntil(top);
    }

    // If there are variable arguments, the base of the stack is moved by that number and the values of the variable arguments are placed in front of it.
    // see: https://wubingzheng.github.io/build-lua-in-rust/en/ch08-02.arguments.html
    [MethodImpl(MethodImplOptions.NoInlining)]
    static (int ArgumentCount, int VariableArgumentCount) PrepareVariableArgument(
        LuaStack stack,
        int newBase,
        int argumentCount,
        int variableArgumentCount
    )
    {
        var temp = newBase;
        newBase += variableArgumentCount;

        stack.EnsureCapacity(newBase + argumentCount);
        stack.NotifyTop(newBase + argumentCount);

        var stackBuffer = stack.GetBuffer()[temp..];
        MoveVarArgs(stackBuffer, argumentCount, variableArgumentCount);

        return (argumentCount, variableArgumentCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static (int ArgumentCount, int VariableArgumentCount) PrepareForFunctionCall(
        LuaState state,
        LuaFunction function,
        Instruction instruction,
        int newBase,
        bool isMetamethod
    )
    {
        var argumentCount = instruction.B - 1;
        if (argumentCount == -1)
        {
            argumentCount = state.Stack.Count - newBase;
        }
        else
        {
            if (isMetamethod)
            {
                argumentCount += 1;
            }

            state.Stack.SetTop(newBase + argumentCount);
        }

        var variableArgumentCount = function.GetArgumentAdjustment(argumentCount);

        if (variableArgumentCount < 0)
        {
            state.Stack.SetTop(state.Stack.Count - variableArgumentCount);
            argumentCount -= variableArgumentCount;
            variableArgumentCount = 0;
        }

        if (variableArgumentCount == 0)
        {
            return (argumentCount, 0);
        }

        return PrepareVariableArgument(state.Stack, newBase, argumentCount, variableArgumentCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static (int ArgumentCount, int VariableArgumentCount) PrepareForFunctionCall(
        LuaState state,
        LuaFunction function,
        int newBase
    )
    {
        var argumentCount = (int)(state.Stack.Count - newBase);

        var variableArgumentCount = function.GetArgumentAdjustment(argumentCount);

        if (variableArgumentCount < 0)
        {
            state.Stack.SetTop(state.Stack.Count - variableArgumentCount);
            argumentCount -= variableArgumentCount;
            variableArgumentCount = 0;
        }

        if (variableArgumentCount == 0)
        {
            return (argumentCount, 0);
        }

        return PrepareVariableArgument(state.Stack, newBase, argumentCount, variableArgumentCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static (int ArgumentCount, int VariableArgumentCount) PrepareForFunctionTailCall(
        LuaState state,
        LuaFunction function,
        Instruction instruction,
        int newBase,
        bool isMetamethod
    )
    {
        var stack = state.Stack;

        var argumentCount = instruction.B - 1;
        if (instruction.B == 0)
        {
            argumentCount = stack.Count - newBase;
        }
        else
        {
            if (isMetamethod)
            {
                argumentCount += 1;
            }

            state.Stack.SetTop(newBase + argumentCount);
        }

        // Reuse the caller's entire argument area, including its vararg prefix.
        ref readonly var currentFrame = ref state.GetCurrentFrame();
        var currentBase = currentFrame.Base - currentFrame.VariableArgumentCount;
        {
            var stackBuffer = stack.GetBuffer();
            if (argumentCount > 0)
            {
                MemoryMarshalEx.MoveValues(stackBuffer, newBase, currentBase, argumentCount);
            }

            newBase = currentBase;
        }

        var variableArgumentCount = function.GetArgumentAdjustment(argumentCount);

        if (variableArgumentCount == 0)
            return (argumentCount, 0);

        if (variableArgumentCount < 0)
        {
            stack.PopUntil(newBase + argumentCount);
            argumentCount -= variableArgumentCount;
            stack.SetTop(newBase + argumentCount);
            return (argumentCount, 0);
        }

        return PrepareVariableArgument(state.Stack, newBase, argumentCount, variableArgumentCount);
    }

    static LuaState GetstateWithCurrentPc(VirtualMachineExecutionContext context)
    {
        GetstateWithCurrentPc(context.State, context.Pc);
        return context.State;
    }

    static void GetstateWithCurrentPc(LuaState state, int pc)
    {
        var frame = state.GetCurrentFrame();
        state.PushCallStackFrame(
            frame with
            {
                CallerInstructionIndex = pc,
                Flags = frame.Flags & (0 ^ CallStackFrameFlags.TailCall),
            }
        );
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static CallStackFrame CreateNewFrame(
        this LuaFunction function,
        VirtualMachineExecutionContext context,
        int newBase
    )
    {
        return new()
        {
            Base = newBase,
            ReturnBase = newBase,
            Function = function,
            VariableArgumentCount = 0,
            CallerInstructionIndex = context.Pc,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static CallStackFrame CreateNewFrame(
        this LuaFunction function,
        VirtualMachineExecutionContext context,
        int newBase,
        int returnBase,
        int variableArgumentCount
    )
    {
        return new()
        {
            Base = newBase,
            ReturnBase = returnBase,
            Function = function,
            VariableArgumentCount = variableArgumentCount,
            CallerInstructionIndex = context.Pc,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static CallStackFrame CreateNewTailCallFrame(
        this LuaFunction function,
        VirtualMachineExecutionContext context,
        int newBase,
        int returnBase,
        int variableArgumentCount
    )
    {
        return new()
        {
            Base = newBase,
            ReturnBase = returnBase,
            Function = function,
            VariableArgumentCount = variableArgumentCount,
            CallerInstructionIndex = context.Pc,
            Flags = CallStackFrameFlags.TailCall,
        };
    }
}
