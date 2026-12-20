// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

using Microsoft.Scripting.Utils;
using Microsoft.Scripting.Runtime;
using System.Linq;

namespace Microsoft.Scripting.Interpreter {
    using InterpretedFrameThreadLocal = Microsoft.Scripting.Utils.ThreadLocal<InterpretedFrame?>;

    public sealed class InterpretedFrame {
        public static readonly InterpretedFrameThreadLocal CurrentFrame = new();

        internal readonly Interpreter Interpreter;

        private readonly int[] _continuations;
        private int _continuationIndex;
        private int _pendingContinuation;
        private object? _pendingValue;

        public readonly object?[] Data;

        public readonly StrongBox<object?>[]? Closure;

        public int StackIndex;
        public int InstructionIndex;

        /// <summary>
        ///   While a loop that the interpreter compiled runs, the instruction index of the last sequence point in the loop that it passed,
        ///   or of the loop itself until it passes one.
        /// </summary>
        /// <remarks>
        ///   A compiled loop doesn't update <see cref="InstructionIndex"/>, which stays at the loop while the loop runs, so it records its
        ///   sequence points here instead (see <see cref="GetCurrentDebugInfo"/>). It doesn't use <see cref="InstructionIndex"/> for that,
        ///   because the interpreter finds the handler of an exception that leaves the loop by <see cref="InstructionIndex"/>.
        /// </remarks>
        public int LoopSequencePointIndex;

        internal static FieldInfo LoopSequencePointIndexField => _LoopSequencePointIndex ??= typeof(InterpretedFrame).GetField(nameof(LoopSequencePointIndex))!;
        private static FieldInfo? _LoopSequencePointIndex;

        // When a ThreadAbortException is raised from interpreted code this is the first frame that caught it.
        // No handlers within this handler re-abort the current thread when left.
        public ExceptionHandler? CurrentAbortHandler;

        // An exception rethrown when there is no handler for it in this frame.
        // Interpreter.Run throws it once the frame reaches the "return and rethrow" label.
        internal Exception? PendingRethrow;

        internal InterpretedFrame(Interpreter interpreter, StrongBox<object?>[]? closure) {
            Interpreter = interpreter;
            StackIndex = interpreter.LocalCount;
            Data = new object?[StackIndex + interpreter.Instructions.MaxStackDepth];

            int c = interpreter.Instructions.MaxContinuationDepth;
            _continuations = c > 0 ? new int[c] : Array.Empty<int>();

            Closure = closure;
        }

        public DebugInfo? GetDebugInfo(int instructionIndex) {
            return DebugInfo.GetMatchingDebugInfo(Interpreter._debugInfos, instructionIndex);
        }

        /// <summary>
        ///   Gets the debug info of the instruction that the frame is running, or, while a loop that the interpreter compiled runs, of the
        ///   last sequence point in the loop that it passed.
        /// </summary>
        /// <remarks>
        ///   The frame may run on another thread, so the result may be out of date by the time it is used.
        /// </remarks>
        public DebugInfo? GetCurrentDebugInfo() {
            int index = InstructionIndex;
            Instruction[] instructions = Interpreter.Instructions.Instructions;
            if ((uint)index < (uint)instructions.Length && instructions[index] is CompiledLoopInstruction) {
                index = LoopSequencePointIndex;
            }
            return GetDebugInfo(index);
        }

        public string? Name => Interpreter._name;

        #region Data Stack Operations

        public void Push(object? value) {
            Data[StackIndex++] = value;
        }

        public void Push(bool value) {
            Data[StackIndex++] = value ? ScriptingRuntimeHelpers.True : ScriptingRuntimeHelpers.False;
        }

        public void Push(int value) {
            Data[StackIndex++] = ScriptingRuntimeHelpers.Int32ToObject(value);
        }

        internal void Push(byte value) {
            Data[StackIndex++] = value;
        }

        internal void Push(sbyte value) {
            Data[StackIndex++] = value;
        }

        internal void Push(short value) {
            Data[StackIndex++] = value;
        }

        internal void Push(ushort value) {
            Data[StackIndex++] = value;
        }

        public object? Pop() {
            var val = Data[--StackIndex];
            Data[StackIndex] = null;
            return val;
        }

        public object? Pop(int n) {
            StackIndex -= n;
            var val = Data[StackIndex];
            Array.Clear(Data, StackIndex, n);
            return val;
        }

        internal void SetStackDepth(int depth) {
            StackIndex = Interpreter.LocalCount + depth;
        }

        public object? Peek() {
            return Data[StackIndex - 1];
        }

        public void Dup() {
            int i = StackIndex;
            Data[i] = Data[i - 1];
            StackIndex = i + 1;
        }

        #endregion

        #region Stack Trace

        public InterpretedFrame? Parent { get; private set; }

        public static bool IsInterpretedFrame(MethodBase method) {
            ContractUtils.RequiresNotNull(method, nameof(method));
            return method.DeclaringType == typeof(Interpreter) && method.Name == "Run";
        }

#if FEATURE_STACK_TRACE
        /// <summary>
        /// A single interpreted frame might be represented by multiple subsequent Interpreter.Run CLR frames.
        /// This method filters out the duplicate CLR frames.
        /// </summary>
        public static IEnumerable<StackFrame> GroupStackFrames(IEnumerable<StackFrame> stackTrace) {
            bool inInterpretedFrame = false;
            foreach (StackFrame frame in stackTrace) {
                MethodBase? method = frame.GetMethod();

                // mono sets the method to null for dynamic methods
                // IsInterpretedFrame doesn't allow null methods
                if(method is null) {
                    continue;
                }

                if (InterpretedFrame.IsInterpretedFrame(method)) {
                    if (inInterpretedFrame) {
                        continue;
                    }
                    inInterpretedFrame = true;
                } else {
                    inInterpretedFrame = false;
                }
                yield return frame;
            }
        }
#endif

        public IEnumerable<InterpretedFrameInfo> GetStackTraceDebugInfo() {
            InterpretedFrame? frame = this;
            do {
                yield return new InterpretedFrameInfo(frame.Name, frame.GetCurrentDebugInfo());
                frame = frame.Parent;
            } while (frame is not null);
        }

        internal void SaveTraceToException(Exception exception) {
            if (exception.GetData(typeof(InterpretedFrameInfo)) is null) {
                exception.SetData(typeof(InterpretedFrameInfo), GetStackTraceDebugInfo().ToArray());
            }
        }

        public static InterpretedFrameInfo[]? GetExceptionStackTrace(Exception exception) {
            return exception.GetData(typeof(InterpretedFrameInfo)) as InterpretedFrameInfo[];
        }

#if DEBUG
        internal string?[] Trace {
            get {
                var trace = new List<string?>();
                InterpretedFrame? frame = this;
                do {
                    trace.Add(frame.Name);
                    frame = frame.Parent;
                } while (frame is not null);
                return trace.ToArray();
            }
        }
#endif

        internal InterpretedFrameThreadLocal.StorageInfo Enter() {
            var currentFrame = InterpretedFrame.CurrentFrame.GetStorageInfo();
            Parent = currentFrame.Value;
            currentFrame.Value = this;
            return currentFrame;
        }

        internal void Leave(InterpretedFrameThreadLocal.StorageInfo currentFrame) {
            currentFrame.Value = Parent;
        }

        #endregion

        #region Continuations

        public void RemoveContinuation() {
            _continuationIndex--;
        }

        public void PushContinuation(int continuation) {
            _continuations[_continuationIndex++] = continuation;
        }

        public int YieldToCurrentContinuation() {
            var target = Interpreter._labels[_continuations[_continuationIndex - 1]];
            SetStackDepth(target.StackDepth);
            return target.Index - InstructionIndex;
        }

        public int YieldToPendingContinuation() {
            Debug.Assert(_pendingContinuation >= 0);

            RuntimeLabel pendingTarget = Interpreter._labels[_pendingContinuation];

            // the current continuation might have higher priority (continuationIndex is the depth of the current continuation):
            if (pendingTarget.ContinuationStackDepth < _continuationIndex) {
                RuntimeLabel currentTarget = Interpreter._labels[_continuations[_continuationIndex - 1]];
                SetStackDepth(currentTarget.StackDepth);
                return currentTarget.Index - InstructionIndex;
            }

            SetStackDepth(pendingTarget.StackDepth);
            if (_pendingValue != Interpreter.NoValue) {
                Data[StackIndex - 1] = _pendingValue;
            }
            return pendingTarget.Index - InstructionIndex;
        }

        internal void PushPendingContinuation() {
            Push(_pendingContinuation);
            Push(_pendingValue);
#if DEBUG
            _pendingContinuation = -1;
#endif
        }

        internal void PopPendingContinuation() {
            _pendingValue = Pop();
            _pendingContinuation = (int)Pop()!; // pushed by PushPendingContinuation
        }

        private static MethodInfo? _Goto;
        private static MethodInfo? _VoidGoto;

        internal static MethodInfo GotoMethod => _Goto ??= typeof(InterpretedFrame).GetMethod(nameof(Goto))!; // declared below

        internal static MethodInfo VoidGotoMethod => _VoidGoto ??= typeof(InterpretedFrame).GetMethod(nameof(VoidGoto))!; // declared below

        public int VoidGoto(int labelIndex) {
            return Goto(labelIndex, Interpreter.NoValue);
        }

        public int Goto(int labelIndex, object? value) {
            // TODO: we know this at compile time (except for compiled loop):
            RuntimeLabel target = Interpreter._labels[labelIndex];
            if (_continuationIndex == target.ContinuationStackDepth) {
                SetStackDepth(target.StackDepth);
                if (value != Interpreter.NoValue) {
                    Data[StackIndex - 1] = value;
                }
                return target.Index - InstructionIndex;
            }

            // if we are in the middle of executing jump we forget the previous target and replace it by a new one:
            _pendingContinuation = labelIndex;
            _pendingValue = value;
            return YieldToCurrentContinuation();
        }

        #endregion
    }
}
