// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

namespace Microsoft.Scripting.Interpreter {
    /// <summary>
    /// Calls the method of a lifted operator, unless some of the operands are null,
    /// in which case the method is not called and a predetermined result is produced.
    /// </summary>
    internal sealed class LiftedCallInstruction : Instruction {
        private readonly CallInstruction _call;
        private readonly int _operandCount;
        private readonly object? _someNullResult, _allNullResult;

        internal LiftedCallInstruction(CallInstruction call, int operandCount, object? someNullResult, object? allNullResult) {
            _call = call;
            _operandCount = operandCount;
            _someNullResult = someNullResult;
            _allNullResult = allNullResult;
        }

        public override int ConsumedStack => _operandCount;
        public override int ProducedStack => 1;

        public override string InstructionName => "LiftedCall";

        public override int Run(InterpretedFrame frame) {
            int nullCount = 0;
            for (int i = 1; i <= _operandCount; i++) {
                if (frame.Data[frame.StackIndex - i] is null) {
                    nullCount++;
                }
            }

            if (nullCount == 0) {
                return _call.Run(frame);
            }

            for (int i = 0; i < _operandCount; i++) {
                frame.Pop();
            }
            frame.Push(nullCount == _operandCount ? _allNullResult : _someNullResult);
            return +1;
        }

        public override string ToString() => "LiftedCall(" + _call.Info + ")";
    }
}
