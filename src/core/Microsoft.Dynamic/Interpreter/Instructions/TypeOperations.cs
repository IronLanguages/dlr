// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Reflection;
using System.Runtime.CompilerServices;

using Microsoft.Scripting.Runtime;

namespace Microsoft.Scripting.Interpreter {
    internal sealed class CreateDelegateInstruction : Instruction {
        private readonly LightDelegateCreator _creator;

        internal CreateDelegateInstruction(LightDelegateCreator delegateCreator) {
            _creator = delegateCreator;
        }

        // a lambda which can't be interpreted has no interpreter and no closure: it is compiled on its own
        public override int ConsumedStack => _creator.Interpreter?.ClosureSize ?? 0;
        public override int ProducedStack => 1;

        public override int Run(InterpretedFrame frame) {
            StrongBox<object?>[]? closure;
            if (ConsumedStack > 0) {
                closure = new StrongBox<object?>[ConsumedStack];
                for (int i = closure.Length - 1; i >= 0; i--) {
                    closure[i] = (StrongBox<object?>)frame.Pop()!; // the boxes of the closure variables
                }
            } else {
                closure = null;
            }

            Delegate d = _creator.CreateDelegate(closure);

            frame.Push(d);
            return +1;
        }
    }

    internal sealed class NewInstruction : Instruction {
        private readonly ConstructorInfo _constructor;
        private readonly int _argCount;

        public NewInstruction(ConstructorInfo constructor) {
            _constructor = constructor;
            _argCount = constructor.GetParameters().Length;

        }
        public override int ConsumedStack => _argCount;
        public override int ProducedStack => 1;

        public override int Run(InterpretedFrame frame) {
            object?[] args = new object?[_argCount];
            for (int i = _argCount - 1; i >= 0; i--) {
                args[i] = frame.Pop();
            }

            object ret;
            try {
                ret = _constructor.Invoke(args);
            } catch (TargetInvocationException e) {
                throw ExceptionHelpers.UpdateForRethrow(e.InnerException!); // reflection wraps the exception thrown by the invoked constructor
            }

            frame.Push(ret);
            return +1;
        }

        public override string ToString() {
            return "New " + _constructor.DeclaringType!.Name + "(" + _constructor + ")"; // constructors always have a declaring type
        }
    }

    internal sealed class DefaultValueInstruction<T> : Instruction {

        public override int ConsumedStack => 0;
        public override int ProducedStack => 1;

        public override int Run(InterpretedFrame frame) {
            frame.Push(default(T));
            return +1;
        }

        public override string ToString() {
            return "New " + typeof(T);
        }
    }

    internal sealed class TypeIsInstruction<T> : Instruction {

        public override int ConsumedStack => 1;
        public override int ProducedStack => 1;

        public override int Run(InterpretedFrame frame) {
            // unfortunately Type.IsInstanceOfType() is 35-times slower than "is T" so we use generic code:
            frame.Push(frame.Pop() is T);
            return +1;
        }

        public override string ToString() {
            return "TypeIs " + typeof(T).Name; 
        }
    }

    internal sealed class TypeAsInstruction<T> : Instruction {

        public override int ConsumedStack => 1;
        public override int ProducedStack => 1;

        public override int Run(InterpretedFrame frame) {
            // can't use as w/o generic constraint
            object? value = frame.Pop();
            if (value is T) {
                frame.Push(value);
            } else {
                frame.Push(null);
            }
            return +1;
        }

        public override string ToString() {
            return "TypeAs " + typeof(T).Name;
        }
    }

    internal sealed class CastInstruction<T> : Instruction {
        // the type of the boxed value, or null for reference types
        private static readonly Type? _boxType = typeof(T).IsValueType ? Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T) : null;

        public override int ConsumedStack => 1;
        public override int ProducedStack => 1;

        public override int Run(InterpretedFrame frame) {
            object? value = frame.Peek();
            // throws InvalidCastException or NullReferenceException like the compiled code does
            T? result = (T?)value;
            // The box is kept, as code relies on the identity of boxed values. It only has to be replaced
            // when unboxing changes the type, as between an enum and its underlying type.
            if (_boxType is not null && value is not null && value.GetType() != _boxType) {
                frame.Pop();
                frame.Push(result);
            }
            return +1;
        }

        public override string ToString() {
            return "Cast " + typeof(T).Name;
        }
    }

    internal sealed class NullableHasValueInstruction : Instruction {
        public static readonly NullableHasValueInstruction Instance = new();

        public override int ConsumedStack => 1;
        public override int ProducedStack => 1;

        private NullableHasValueInstruction() {
        }

        public override int Run(InterpretedFrame frame) {
            frame.Push(frame.Pop() is not null);
            return +1;
        }
    }

    internal sealed class RequireNullableValueInstruction : Instruction {
        public static readonly RequireNullableValueInstruction Instance = new();

        public override int ConsumedStack => 1;
        public override int ProducedStack => 1;

        private RequireNullableValueInstruction() {
        }

        public override int Run(InterpretedFrame frame) {
            if (frame.Peek() is null) {
                throw new InvalidOperationException("Nullable object must have a value.");
            }
            return +1;
        }

        public override string InstructionName => "RequireNullableValue";
    }

    internal sealed class ToEnumInstruction : Instruction {
        private readonly Type _enumType;

        internal ToEnumInstruction(Type enumType) {
            _enumType = enumType;
        }

        public override int ConsumedStack => 1;
        public override int ProducedStack => 1;

        public override int Run(InterpretedFrame frame) {
            frame.Push(Enum.ToObject(_enumType, frame.Pop()!)); // an integral value
            return +1;
        }

        public override string ToString() {
            return "ToEnum " + _enumType.Name;
        }
    }

    internal sealed class TypeEqualsInstruction : Instruction {
        public static readonly TypeEqualsInstruction Instance = new();

        public override int ConsumedStack => 2;
        public override int ProducedStack => 1;

        private TypeEqualsInstruction() {
        }

        public override int Run(InterpretedFrame frame) {
            object? type = frame.Pop();
            object? obj = frame.Pop();
            frame.Push((object?)obj?.GetType() == type);
            return +1;
        }

        public override string InstructionName => "TypeEquals()";
    }
}
