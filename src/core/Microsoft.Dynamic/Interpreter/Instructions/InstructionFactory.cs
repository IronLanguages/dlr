// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Numerics;

using Microsoft.Scripting.Utils;

namespace Microsoft.Scripting.Interpreter {
    public abstract class InstructionFactory {
        // TODO: weak table for types in a collectible assembly?
        // Not created by a field initializer: Mono can run the type initializer of this class while it initializes
        // InstructionFactory<T>, so the initializer would read InstructionFactory<T>.Factory before it is set.
        private static Dictionary<Type, InstructionFactory>? _factories;
        private static readonly Lock _lock = new();

        internal static InstructionFactory GetFactory(Type type) {
            lock (_lock) {
                var factories = _factories ??= CreateFactoryTable();
                if (!factories.TryGetValue(type, out InstructionFactory? factory)) {
                    // InstructionFactory<T>.Factory is declared and initialized below
                    factory = (InstructionFactory)typeof(InstructionFactory<>).MakeGenericType(type).GetDeclaredField(nameof(InstructionFactory<object>.Factory))!.GetValue(null)!;
                    factories[type] = factory;
                }
                return factory;
            }
        }

        private static Dictionary<Type, InstructionFactory> CreateFactoryTable() {
            return new Dictionary<Type, InstructionFactory>() {
                { typeof(object), InstructionFactory<object>.Factory },
                { typeof(bool), InstructionFactory<bool>.Factory },
                { typeof(byte), InstructionFactory<byte>.Factory },
                { typeof(sbyte), InstructionFactory<sbyte>.Factory },
                { typeof(short), InstructionFactory<short>.Factory },
                { typeof(ushort), InstructionFactory<ushort>.Factory },
                { typeof(int), InstructionFactory<int>.Factory },
                { typeof(uint), InstructionFactory<uint>.Factory },
                { typeof(long), InstructionFactory<long>.Factory },
                { typeof(ulong), InstructionFactory<ulong>.Factory },
                { typeof(float), InstructionFactory<float>.Factory },
                { typeof(double), InstructionFactory<double>.Factory },
                { typeof(char), InstructionFactory<char>.Factory },
                { typeof(string), InstructionFactory<string>.Factory },
                { typeof(BigInteger), InstructionFactory<BigInteger>.Factory }
            };
        }

        protected internal abstract Instruction GetArrayItem();
        protected internal abstract Instruction SetArrayItem();
        protected internal abstract Instruction TypeIs();
        protected internal abstract Instruction TypeAs();
        protected internal abstract Instruction DefaultValue();
        internal abstract Instruction Cast();
        protected internal abstract Instruction NewArray();
        protected internal abstract Instruction NewArrayInit(int elementCount);
    }

    public sealed class InstructionFactory<T> : InstructionFactory {
        public static readonly InstructionFactory Factory = new InstructionFactory<T>();

        private Instruction? _getArrayItem;
        private Instruction? _setArrayItem;
        private Instruction? _typeIs;
        private Instruction? _defaultValue;
        private Instruction? _newArray;
        private Instruction? _typeAs;
        private Instruction? _cast;

        private InstructionFactory() { }

        protected internal override Instruction GetArrayItem() {
            return _getArrayItem ??= new GetArrayItemInstruction<T>();
        }

        protected internal override Instruction SetArrayItem() {
            return _setArrayItem ??= new SetArrayItemInstruction<T>();
        }

        protected internal override Instruction TypeIs() {
            return _typeIs ??= new TypeIsInstruction<T>();
        }

        protected internal override Instruction TypeAs() {
            return _typeAs ??= new TypeAsInstruction<T>();
        }

        internal override Instruction Cast() {
            return _cast ??= new CastInstruction<T>();
        }

        protected internal override Instruction DefaultValue() {
            return _defaultValue ??= new DefaultValueInstruction<T>();
        }

        protected internal override Instruction NewArray() {
            return _newArray ??= new NewArrayInstruction<T>();
        }

        protected internal override Instruction NewArrayInit(int elementCount) {
            return new NewArrayInitInstruction<T>(elementCount);
        }
    }
}
