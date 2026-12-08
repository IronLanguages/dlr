// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;

namespace Microsoft.Scripting.Interpreter {
    /// <summary>
    /// Calls a non-virtual instance method of a reference type, throwing if the instance is null.
    /// </summary>
    /// <remarks>
    /// The open instance delegate of a non-virtual method accepts a null instance, unlike the callvirt
    /// instruction emitted by the compiler. The delegate of a virtual method needs no check.
    /// </remarks>
    internal sealed class NonVirtualCallInstruction : Instruction {
        private readonly CallInstruction _call;

        internal NonVirtualCallInstruction(CallInstruction call) {
            _call = call;
        }

        public override int ConsumedStack => _call.ArgumentCount;
        public override int ProducedStack => _call.ProducedStack;

        public override int Run(InterpretedFrame frame) {
            // the instance lies below the arguments
            if (frame.Data[frame.StackIndex - _call.ArgumentCount] is null) {
                throw new NullReferenceException();
            }
            return _call.Run(frame);
        }

        public override string ToString() => "NonVirtualCall(" + _call.Info + ")";
    }
}
