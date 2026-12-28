// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security;

using Microsoft.Scripting.Ast;
using Microsoft.Scripting.Runtime;
using Microsoft.Scripting.Utils;
using AstUtils = Microsoft.Scripting.Ast.Utils;

namespace Microsoft.Scripting.Interpreter {
    public sealed class ExceptionHandler {
        public readonly Type? ExceptionType;
        public readonly int StartIndex;
        public readonly int EndIndex;
        public readonly int LabelIndex;
        public readonly int HandlerStartIndex;

        [MemberNotNullWhen(false, nameof(ExceptionType))]
        public bool IsFault => ExceptionType is null;

        internal ExceptionHandler(int start, int end, int labelIndex, int handlerStartIndex, Type? exceptionType) {
            StartIndex = start;
            EndIndex = end;
            LabelIndex = labelIndex;
            ExceptionType = exceptionType;
            HandlerStartIndex = handlerStartIndex;
        }

        public bool Matches(Type exceptionType, int index) {
            if (index < StartIndex || index >= EndIndex)
                return false;
            if (ExceptionType is null || ExceptionType.IsAssignableFrom(exceptionType)) {
                return true;
            }
            return false;
        }

        public bool IsBetterThan(ExceptionHandler? other) {
            if (other is null) return true;

            if (StartIndex == other.StartIndex && EndIndex == other.EndIndex) {
                return HandlerStartIndex < other.HandlerStartIndex;
            }

            if (StartIndex > other.StartIndex) {
                Debug.Assert(EndIndex <= other.EndIndex);
                return true;
            }

            if (EndIndex < other.EndIndex) {
                Debug.Assert(StartIndex == other.StartIndex);
                return true;
            }

            return false;
        }

        internal bool IsInside(int index) {
            return index >= StartIndex && index < EndIndex;
        }

        public override string ToString() {
            return $"{(IsFault ? "fault" : "catch(" + ExceptionType.Name + ")")} [{StartIndex}-{EndIndex}] [{HandlerStartIndex}->]";
        }
    }

    [Serializable]
    public class DebugInfo {
        // TODO: readonly

        public int StartLine, EndLine;
        public int Index;
        public string? FileName;
        public bool IsClear;
        private static readonly DebugInfoComparer _debugComparer = new();

        private sealed class DebugInfoComparer : IComparer<DebugInfo> {
            //We allow comparison between int and DebugInfo here
            int IComparer<DebugInfo>.Compare(DebugInfo? d1, DebugInfo? d2) {
                // the key and the elements of the DebugInfo[] searched are not null
                if (d1!.Index > d2!.Index) return 1;
                if (d1.Index == d2.Index) return 0;
                return -1;
            }
        }
        
        public static DebugInfo? GetMatchingDebugInfo(DebugInfo[] debugInfos, int index) {
            //Create a faked DebugInfo to do the search
            DebugInfo d = new DebugInfo { Index = index };

            //to find the closest debug info before the current index

            int i = Array.BinarySearch<DebugInfo>(debugInfos, d, _debugComparer);
            if (i < 0) {
                //~i is the index for the first bigger element
                //if there is no bigger element, ~i is the length of the array
                i = ~i;
                if (i == 0) {
                    return null;
                }
                //return the last one that is smaller
                i--;
            } else {
                //several debug infos can have the same index, such as a clearance and the sequence point that follows it
                //the binary search finds any one of them, but the last one is in effect
                while (i + 1 < debugInfos.Length && debugInfos[i + 1].Index == index) {
                    i++;
                }
            }

            return debugInfos[i];
        }

        public override string ToString()
        {
            return IsClear ? $"{Index}: clear" : $"{Index}: [{StartLine}-{EndLine}] '{FileName}'";
        }
    }

    // TODO:
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Performance", "CA1815:OverrideEqualsAndOperatorEqualsOnValueTypes")]
    [Serializable]
    public readonly struct InterpretedFrameInfo {
        public readonly string? MethodName;
        
        // TODO:
        public readonly DebugInfo? DebugInfo;

        public InterpretedFrameInfo(string? methodName, DebugInfo? info) {
            MethodName = methodName;
            DebugInfo = info;
        }

        public override string ToString() {
            return MethodName + (DebugInfo is not null ? ": " + DebugInfo : null);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Maintainability", "CA1506:AvoidExcessiveClassCoupling")]
    public sealed class LightCompiler {
        internal const int DefaultCompilationThreshold = 32;

        // zero: sync compilation
        private readonly int _compilationThreshold;

        private readonly LocalVariables _locals = new();

        private readonly List<ExceptionHandler> _handlers = new();
        
        private readonly List<DebugInfo> _debugInfos = new();
        private readonly HybridReferenceDictionary<LabelTarget, LabelInfo> _treeLabels = new();
        private LabelScopeInfo _labelBlock = new(null, LabelScopeKind.Lambda);

        private readonly Stack<ParameterExpression> _exceptionForRethrowStack = new();

        // the loops being compiled, which record the labels their jumps go to
        private readonly Stack<EnterLoopInstruction> _loops = new();

        // Set to true to force compiliation of this lambda.
        // This disables the interpreter for this lambda. We still need to
        // walk it, however, to resolve variables closed over from the parent
        // lambdas (because they may be interpreted).
        private bool _forceCompile;

        private readonly LightCompiler? _parent;

        private static readonly LocalDefinition[] EmptyLocals = Array.Empty<LocalDefinition>();

        internal LightCompiler(int compilationThreshold) {
            Instructions = new InstructionList();
            _compilationThreshold = compilationThreshold < 0 ? DefaultCompilationThreshold : compilationThreshold;
        }

        private LightCompiler(LightCompiler parent)
            : this(parent._compilationThreshold) {
            _parent = parent;
        }

        public InstructionList Instructions { get; }

        public LocalVariables Locals => _locals;

        internal static Expression Unbox(Expression strongBoxExpression) {
            return Expression.Field(strongBoxExpression, typeof(StrongBox<object>).GetDeclaredField(nameof(StrongBox<object>.Value))!); // a public field
        }

        internal LightDelegateCreator CompileTop(LambdaExpression node) {
            foreach (var p in node.Parameters) {
                var local = _locals.DefineLocal(p, 0);
                Instructions.EmitInitializeParameter(local.Index);
            }

            Compile(node.Body);
            
            // pop the result of the last expression:
            if (node.Body.Type != typeof(void) && node.ReturnType == typeof(void)) {
                Instructions.EmitPop();
            }

            Debug.Assert(Instructions.CurrentStackDepth == (node.ReturnType != typeof(void) ? 1 : 0));

            return new LightDelegateCreator(MakeInterpreter(node.Name), node);
        }

        internal LightDelegateCreator CompileTop(LightLambdaExpression node) {
            foreach (var p in node.Parameters) {
                var local = _locals.DefineLocal(p, 0);
                Instructions.EmitInitializeParameter(local.Index);
            }

            Compile(node.Body);

            // pop the result of the last expression:
            if (node.Body.Type != typeof(void) && node.ReturnType == typeof(void)) {
                Instructions.EmitPop();
            }

            Debug.Assert(Instructions.CurrentStackDepth == (node.ReturnType != typeof(void) ? 1 : 0));

            return new LightDelegateCreator(MakeInterpreter(node.Name), node);
        }

        private Interpreter? MakeInterpreter(string? lambdaName) {
            if (_forceCompile) {
                return null;
            }

            var handlers = _handlers.ToArray();
            var debugInfos = _debugInfos.ToArray();

            return new Interpreter(lambdaName, _locals, Instructions.ToArray(), handlers, debugInfos, _compilationThreshold);
        }

        private void CompileConstantExpression(Expression expr) {
            var node = (ConstantExpression)expr;
            Instructions.EmitLoad(node.Value, node.Type);
        }

        private void CompileDefaultExpression(Expression expr) {
            CompileDefaultExpression(expr.Type);
        }

        private void CompileDefaultExpression(Type type) {
            if (type == typeof(void))
                return;
            if (type.IsValueType) {
                object? value = ScriptingRuntimeHelpers.GetPrimitiveDefaultValue(type);
                if (value is not null) {
                    Instructions.EmitLoad(value);
                } else {
                    Instructions.EmitDefaultValue(type);
                }
            } else {
                Instructions.EmitLoad(null);
            }
        }

        private LocalVariable EnsureAvailableForClosure(ParameterExpression expr) {
            if (_locals.TryGetLocalOrClosure(expr, out LocalVariable? local)) {
                if (!local.InClosure && !local.IsBoxed) {
                    _locals.Box(expr, Instructions);
                }
                return local;
            }

            if (_parent is not null) {
                _parent.EnsureAvailableForClosure(expr);
                return _locals.AddClosureVariable(expr);
            }

            throw new InvalidOperationException("unbound variable: " + expr);
        }

        private void EnsureVariable(ParameterExpression variable) {
            if (!_locals.ContainsVariable(variable)) {
                EnsureAvailableForClosure(variable);
            }
        }

        private LocalVariable ResolveLocal(ParameterExpression variable) {
            if (!_locals.TryGetLocalOrClosure(variable, out LocalVariable? local)) {
                local = EnsureAvailableForClosure(variable);
            }
            return local;
        }

        public void CompileGetVariable(ParameterExpression variable) {
            LocalVariable local = ResolveLocal(variable);

            if (local.InClosure) {
                Instructions.EmitLoadLocalFromClosure(local.Index);
            } else if (local.IsBoxed) {
                Instructions.EmitLoadLocalBoxed(local.Index);
            } else {
                Instructions.EmitLoadLocal(local.Index);
            }

            Instructions.SetDebugCookie(variable.Name);
        }

        public void CompileGetBoxedVariable(ParameterExpression variable) {
            LocalVariable local = ResolveLocal(variable);

            if (local.InClosure) {
                Instructions.EmitLoadLocalFromClosureBoxed(local.Index);
            } else {
                Debug.Assert(local.IsBoxed);
                Instructions.EmitLoadLocal(local.Index);
            }

            Instructions.SetDebugCookie(variable.Name);
        }

        public void CompileSetVariable(ParameterExpression variable, bool isVoid) {
            LocalVariable local = ResolveLocal(variable);

            if (local.InClosure) {
                if (isVoid) {
                    Instructions.EmitStoreLocalToClosure(local.Index);
                } else {
                    Instructions.EmitAssignLocalToClosure(local.Index);
                }
            } else if (local.IsBoxed) {
                if (isVoid) {
                    Instructions.EmitStoreLocalBoxed(local.Index);
                } else {
                    Instructions.EmitAssignLocalBoxed(local.Index);
                }
            } else {
                if (isVoid) {
                    Instructions.EmitStoreLocal(local.Index);
                } else {
                    Instructions.EmitAssignLocal(local.Index);
                }
            }

            Instructions.SetDebugCookie(variable.Name);
        }

        public void CompileParameterExpression(Expression expr) {
            var node = (ParameterExpression)expr;
            CompileGetVariable(node);
        }

        private void CompileBlockExpression(Expression expr, bool asVoid) {
            var node = (BlockExpression)expr;
            var end = CompileBlockStart(node);

            var lastExpression = node.Expressions[node.Expressions.Count - 1];
            Compile(lastExpression, asVoid);
            CompileBlockEnd(end);
        }

        private LocalDefinition[] CompileBlockStart(BlockExpression node) {
            var start = Instructions.Count;
            
            LocalDefinition[] locals;
            var variables = node.Variables;
            if (variables.Count != 0) {
                // TODO: basic flow analysis so we don't have to initialize all
                // variables.
                locals = new LocalDefinition[variables.Count];
                int localCnt = 0;
                foreach (var variable in variables) {
                    var local = _locals.DefineLocal(variable, start);
                    locals[localCnt++] = local;

                    Instructions.EmitInitializeLocal(local.Index, variable.Type);
                    Instructions.SetDebugCookie(variable.Name);
                }
            } else {
                locals = EmptyLocals;
            }

            for (int i = 0; i < node.Expressions.Count - 1; i++) {
                CompileAsVoid(node.Expressions[i]);
            }
            return locals;
        }

        private void CompileBlockEnd(LocalDefinition[] locals) {
            foreach (var local in locals) {
                _locals.UndefineLocal(local, Instructions.Count);
            }
        }

        private void CompileIndexExpression(Expression expr) {
            var index = (IndexExpression)expr;

            // instance:
            if (index.Object is not null) {
                Compile(index.Object);
            }

            // indexes, byref args not allowed.
            foreach (var arg in index.Arguments) {
                Compile(arg);
            }

            if (index.Indexer is not null) {
                EmitCall(index.Indexer.GetGetMethod(true) ?? throw new InvalidOperationException($"Indexer {index.Indexer.Name} has no get accessor."));
            } else if (index.Arguments.Count != 1) {
                // array access, Object is the array; multidimensional arrays have Get
                EmitCall(index.Object!.Type.GetMethod("Get", BindingFlags.Public | BindingFlags.Instance)!);
            } else {
                Instructions.EmitGetArrayItem(index.Object!.Type); // array access
            }
        }

        private void CompileIndexAssignment(BinaryExpression node, bool asVoid) {
            var index = (IndexExpression)node.Left;

            // instance:
            if (index.Object is not null) {
                Compile(index.Object);
            }

            // indexes, byref args not allowed.
            foreach (var arg in index.Arguments) {
                Compile(arg);
            }

            // value:
            Compile(node.Right);
            LocalDefinition local = default;
            if (!asVoid) {
                local = _locals.DefineLocal(Expression.Parameter(node.Right.Type), Instructions.Count);
                Instructions.EmitAssignLocal(local.Index);
            }

            if (index.Indexer is not null) {
                EmitCall(index.Indexer.GetSetMethod(true)!); // Expression.Assign requires a writable indexer
            } else if (index.Arguments.Count != 1) {
                // array access, Object is the array; multidimensional arrays have Set
                EmitCall(index.Object!.Type.GetMethod("Set", BindingFlags.Public | BindingFlags.Instance)!);
            } else {
                Instructions.EmitSetArrayItem(index.Object!.Type); // array access
            }

            if (!asVoid) {
                Instructions.EmitLoadLocal(local.Index);
                _locals.UndefineLocal(local, Instructions.Count);
            }
        }

        private void CompileMemberAssignment(BinaryExpression node, bool asVoid) {
            var member = (MemberExpression)node.Left;

            if (member.Member is PropertyInfo pi) {
                var method = pi.GetSetMethod(true)!; // Expression.Assign requires a writable property
                if (member.Expression is not null) {
                    Compile(member.Expression);
                }
                Compile(node.Right);

                int start = Instructions.Count;
                if (!asVoid) {
                    LocalDefinition local = _locals.DefineLocal(Expression.Parameter(node.Right.Type), start);
                    Instructions.EmitAssignLocal(local.Index);
                    EmitCall(method);
                    Instructions.EmitLoadLocal(local.Index);
                    _locals.UndefineLocal(local, Instructions.Count);
                } else {
                    EmitCall(method);
                }
                return;
            }

            if (member.Member is FieldInfo fi) {
                if (member.Expression is not null) {
                    Compile(member.Expression);
                    if (fi.DeclaringType!.IsValueType && member.Expression.NodeType is not (ExpressionType.Parameter or ExpressionType.Unbox)) { // instance fields have a declaring type
                        // the instance is a temporary value so the store must not update the original boxed value
                        EmitCall(typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.GetObjectValue))!); // a public method
                    }
                }
                Compile(node.Right);

                int start = Instructions.Count;
                if (!asVoid) {
                    LocalDefinition local = _locals.DefineLocal(Expression.Parameter(node.Right.Type), start);
                    Instructions.EmitAssignLocal(local.Index);
                    Instructions.EmitStoreField(fi);
                    Instructions.EmitLoadLocal(local.Index);
                    _locals.UndefineLocal(local, Instructions.Count);
                } else {
                    Instructions.EmitStoreField(fi);
                }
                return;
            }

            throw new NotImplementedException();
        }

        private void CompileVariableAssignment(BinaryExpression node, bool asVoid) {
            Compile(node.Right);

            var target = (ParameterExpression)node.Left;
            CompileSetVariable(target, asVoid);
        }

        private void CompileAssignBinaryExpression(Expression expr, bool asVoid) {
            var node = (BinaryExpression)expr;

            switch (node.Left.NodeType) {
                case ExpressionType.Index:
                    CompileIndexAssignment(node, asVoid); 
                    break;
                case ExpressionType.MemberAccess:
                    CompileMemberAssignment(node, asVoid); 
                    break;
                case ExpressionType.Parameter:
                case ExpressionType.Extension:
                    CompileVariableAssignment(node, asVoid); 
                    break;
                default:
                    throw new InvalidOperationException("Invalid lvalue for assignment: " + node.Left.NodeType);
            }
        }

        private void CompileBinaryExpression(Expression expr) {
            var node = (BinaryExpression)expr;

            if (node.Method is not null) {
                Compile(node.Left);
                Compile(node.Right);
                if (node.IsLifted) {
                    EmitLiftedBinaryCall(node, node.Method);
                } else {
                    EmitCall(node.Method);
                }
            } else {
                switch (node.NodeType) {
                    case ExpressionType.ArrayIndex:
                        Debug.Assert(node.Right.Type == typeof(int));
                        Compile(node.Left);
                        Compile(node.Right);
                        Instructions.EmitGetArrayItem(node.Left.Type);
                        return;

                    case ExpressionType.Add:
                    case ExpressionType.AddChecked:
                    case ExpressionType.Subtract:
                    case ExpressionType.SubtractChecked:
                    case ExpressionType.Multiply:
                    case ExpressionType.MultiplyChecked:
                    case ExpressionType.Divide:
                    case ExpressionType.Modulo:
                        CompileArithmetic(node.NodeType, node.Left, node.Right);
                        return;

                    case ExpressionType.ExclusiveOr:
                        Compile(node.Left);
                        Compile(node.Right);
                        Instructions.EmitExclusiveOr(node.Left.Type);
                        return;

                    case ExpressionType.Or:
                        Compile(node.Left);
                        Compile(node.Right);
                        Instructions.EmitOr(node.Left.Type);
                        return;

                    case ExpressionType.And:
                        Compile(node.Left);
                        Compile(node.Right);
                        Instructions.EmitAnd(node.Left.Type);
                        return;

                    case ExpressionType.LeftShift:
                        Compile(node.Left);
                        Compile(node.Right);
                        Instructions.EmitLeftShift(node.Left.Type);
                        return;

                    case ExpressionType.RightShift:
                        Compile(node.Left);
                        Compile(node.Right);
                        Instructions.EmitRightShift(node.Left.Type);
                        return;

                    case ExpressionType.Equal:
                        CompileEqual(node.Left, node.Right, node.IsLiftedToNull);
                        return;

                    case ExpressionType.NotEqual:
                        CompileNotEqual(node.Left, node.Right, node.IsLiftedToNull);
                        return;

                    case ExpressionType.LessThan:
                    case ExpressionType.LessThanOrEqual:
                    case ExpressionType.GreaterThan:
                    case ExpressionType.GreaterThanOrEqual:
                        CompileComparison(node);
                        return;

                    default:
                        throw new NotImplementedException(node.NodeType.ToString());
                }
            }
        }

#if DEBUG
        private static bool IsNullComparison(Expression left, Expression right) {
            return IsNullConstant(left)
                ? !IsNullConstant(right) && right.Type.IsNullableType()
                : IsNullConstant(right) && left.Type.IsNullableType();
        }

        private static bool IsNullConstant(Expression e) {
            return e is ConstantExpression c && c.Value is null;
        }
#endif

        private void CompileEqual(Expression left, Expression right, bool liftedToNull) {
#if DEBUG
            Debug.Assert(IsNullComparison(left, right) || left.Type == right.Type || !left.Type.IsValueType && !right.Type.IsValueType);
#endif
            Compile(left);
            Compile(right);
            Instructions.EmitEqual(left.Type, liftedToNull);
        }

        private void CompileNotEqual(Expression left, Expression right, bool liftedToNull) {
#if DEBUG
            Debug.Assert(IsNullComparison(left, right) || left.Type == right.Type || !left.Type.IsValueType && !right.Type.IsValueType);
#endif
            Compile(left);
            Compile(right);
            Instructions.EmitNotEqual(left.Type, liftedToNull);
        }

        private void CompileComparison(BinaryExpression node) {
            Expression left = node.Left;
            Expression right = node.Right;
            Debug.Assert(left.Type == right.Type && left.Type.IsNumeric());

            Compile(left);
            Compile(right);

            switch (node.NodeType) {
                case ExpressionType.LessThan: Instructions.EmitLessThan(left.Type, node.IsLiftedToNull); break;
                case ExpressionType.LessThanOrEqual: Instructions.EmitLessThanOrEqual(left.Type, node.IsLiftedToNull); break;
                case ExpressionType.GreaterThan: Instructions.EmitGreaterThan(left.Type, node.IsLiftedToNull); break;
                case ExpressionType.GreaterThanOrEqual: Instructions.EmitGreaterThanOrEqual(left.Type, node.IsLiftedToNull); break;
                default: throw Assert.Unreachable;
            }
        }

        private void CompileArithmetic(ExpressionType nodeType, Expression left, Expression right) {
            Debug.Assert(left.Type == right.Type && left.Type.IsArithmetic());
            Compile(left);
            Compile(right);
            switch (nodeType) {
                case ExpressionType.Add: Instructions.EmitAdd(left.Type, false); break;
                case ExpressionType.AddChecked: Instructions.EmitAdd(left.Type, true); break;
                case ExpressionType.Subtract: Instructions.EmitSub(left.Type, false); break;
                case ExpressionType.SubtractChecked: Instructions.EmitSub(left.Type, true); break;
                case ExpressionType.Multiply: Instructions.EmitMul(left.Type, false); break;
                case ExpressionType.MultiplyChecked: Instructions.EmitMul(left.Type, true); break;
                case ExpressionType.Divide: Instructions.EmitDiv(left.Type); break;
                case ExpressionType.Modulo: Instructions.EmitModulo(left.Type); break;
                default: throw Assert.Unreachable;
            }
        }

        private void CompileConvertUnaryExpression(Expression expr) {
            var node = (UnaryExpression)expr;
            if (node.Method is not null) {
                Compile(node.Operand);

                // We should be able to ignore Int32ToObject
                if (node.Method == Runtime.ScriptingRuntimeHelpers.Int32ToObjectMethod) {
                    // nothing to do
                } else if (IsLiftedUnaryCall(node, node.Method)) {
                    if (node.IsLiftedToNull) {
                        // the conversion of a null operand is null
                        EmitLiftedCall(node.Method, 1, null, null);
                    } else {
                        // a null operand has no value to convert to a result which is not a T?
                        Instructions.EmitRequireNullableValue();
                        EmitCall(node.Method);
                    }
                } else {
                    EmitCall(node.Method);
                }
            } else if (node.Type == typeof(void)) {
                CompileAsVoid(node.Operand);
            } else {
                Compile(node.Operand);
                CompileConvertToType(node.Operand.Type, node.Type, node.NodeType == ExpressionType.ConvertChecked);
            }
        }

        private void CompileConvertToType(Type typeFrom, Type typeTo, bool isChecked) {
            Debug.Assert(typeFrom != typeof(void) && typeTo != typeof(void));

            if (TypeUtils.AreEquivalent(typeTo, typeFrom)) {
                return;
            }

            // boxed values of T and T? are the same, apart from the null reference
            Type from = TypeUtils.GetNonNullableType(typeFrom);
            Type to = TypeUtils.GetNonNullableType(typeTo);
            bool nullableFrom = from != typeFrom;
            bool nullableTo = to != typeTo;

            if (IsNumericOrBool(from) && (IsNumericOrBool(to) || to == typeof(decimal))) {
                if (!nullableFrom) {
                    CompileNumericConvert(from, to, isChecked);
                } else if (!nullableTo) {
                    Instructions.EmitRequireNullableValue();
                    CompileNumericConvert(from, to, isChecked);
                } else if (from != to) {
                    BranchLabel notNull = Instructions.MakeLabel();
                    BranchLabel end = Instructions.MakeLabel();
                    Instructions.EmitCoalescingBranch(notNull);
                    Instructions.EmitBranch(end, true, true);
                    Instructions.MarkLabel(notNull);
                    CompileNumericConvert(from, to, isChecked);
                    Instructions.MarkLabel(end);
                }
                return;
            }

            if (nullableFrom && TypeUtils.AreEquivalent(from, typeTo)) {
                Instructions.EmitRequireNullableValue();
                return;
            }

            // conversions to a base class or an implemented interface, including boxing, always succeed
            if (typeTo.IsAssignableFrom(typeFrom)) {
                return;
            }

            // downcasts, unboxing and conversions of value types to interfaces they don't implement can fail
            if (!typeFrom.IsValueType || typeTo.IsInterface) {
                Instructions.EmitCast(typeTo);
            }
        }

        private static bool IsNumericOrBool(Type type) => TypeUtils.IsNumeric(type.GetTypeCode()) || type == typeof(bool);

        // Converts between primitive numeric types, bool and enums, and from them to decimal.
        private void CompileNumericConvert(Type from, Type to, bool isChecked) {
            if (from == to) {
                return;
            }

            // converting to an enum with the same underlying type only changes the type of the box
            if (!to.IsEnum || from.GetTypeCode() != to.GetTypeCode()) {
                if (isChecked) {
                    Instructions.EmitNumericConvertChecked(from.GetTypeCode(), to.GetTypeCode());
                } else {
                    Instructions.EmitNumericConvertUnchecked(from.GetTypeCode(), to.GetTypeCode());
                }
            }

            if (to.IsEnum) {
                Instructions.EmitToEnum(to);
            }
        }

        private void CompileNotExpression(UnaryExpression node) {
            Compile(node.Operand);
            Instructions.EmitNot(node.Operand.Type);
        }

        private void CompileUnaryBoolCheck(UnaryExpression node) {
            Compile(node.Operand);
            if (node.IsLifted) {
                BranchLabel notNull = Instructions.MakeLabel();
                BranchLabel computed = Instructions.MakeLabel();

                Instructions.EmitCoalescingBranch(notNull);
                Instructions.EmitBranch(computed);

                Instructions.MarkLabel(notNull);
                Instructions.EmitLoad(node.NodeType == ExpressionType.IsTrue);
                Instructions.EmitEqual(typeof(bool));

                Instructions.MarkLabel(computed);
            } else {
                Instructions.EmitLoad(node.NodeType == ExpressionType.IsTrue);
                Instructions.EmitEqual(typeof(bool));
            }
        }

        private void CompileUnaryExpression(Expression expr) {
            var node = (UnaryExpression)expr;
            
            if (node.Method is not null) {
                Compile(node.Operand);
                if (IsLiftedUnaryCall(node, node.Method)) {
                    // the result of a lifted operator on null is null
                    EmitLiftedCall(node.Method, 1, null, null);
                } else {
                    EmitCall(node.Method);
                }
            } else {
                switch (node.NodeType) {
                    case ExpressionType.Not:
                    case ExpressionType.OnesComplement:
                        CompileNotExpression(node);
                        return;
                    case ExpressionType.NegateChecked:
                        Compile(node.Operand);
                        Instructions.EmitNegateChecked(node.Type);
                        return;
                    case ExpressionType.Negate:
                        Compile(node.Operand);
                        Instructions.EmitNegate(node.Type);
                        return;
                    case ExpressionType.Increment:
                        Compile(node.Operand);
                        Instructions.EmitIncrement(node.Type);
                        return;
                    case ExpressionType.Decrement:
                        Compile(node.Operand);
                        Instructions.EmitDecrement(node.Type);
                        return;
                    case ExpressionType.UnaryPlus:
                        Compile(node.Operand);
                        return;
                    case ExpressionType.IsTrue:
                    case ExpressionType.IsFalse:
                        CompileUnaryBoolCheck(node);
                        return;
                    case ExpressionType.TypeAs:
                        CompileTypeAsExpression(node);
                        return;
                    case ExpressionType.ArrayLength:
                        Compile(node.Operand);
                        Instructions.EmitArrayLength();
                        return;
                    default:
                        throw new NotImplementedException(node.NodeType.ToString());
                }
            }
        }

        private void CompileAndAlsoBinaryExpression(Expression expr) {
            CompileLogicalBinaryExpression(expr, true);
        }

        private void CompileOrElseBinaryExpression(Expression expr) {
            CompileLogicalBinaryExpression(expr, false);
        }

        private void CompileLogicalBinaryExpression(Expression expr, bool andAlso) {
            var node = (BinaryExpression)expr;
            if (node.Method is not null) {
                throw new NotImplementedException();
            }

            Debug.Assert(node.Left.Type == node.Right.Type);

            if (node.Left.Type == typeof(bool)) {
                var elseLabel = Instructions.MakeLabel();
                var endLabel = Instructions.MakeLabel();
                Compile(node.Left);
                if (andAlso) {
                    Instructions.EmitBranchFalse(elseLabel);
                } else {
                    Instructions.EmitBranchTrue(elseLabel);
                }
                Compile(node.Right);
                Instructions.EmitBranch(endLabel, false, true);
                Instructions.MarkLabel(elseLabel);
                Instructions.EmitLoad(!andAlso);
                Instructions.MarkLabel(endLabel);
                return;
            }

            Debug.Assert(node.Left.Type == typeof(bool?));
            throw new NotImplementedException();
        }

        private void CompileConditionalExpression(Expression expr, bool asVoid) {
            var node = (ConditionalExpression)expr;
            Compile(node.Test);

            if (node.IfTrue == AstUtils.Empty()) {
                var endOfFalse = Instructions.MakeLabel();
                Instructions.EmitBranchTrue(endOfFalse);
                Compile(node.IfFalse, asVoid);
                Instructions.MarkLabel(endOfFalse);
            } else {
                var endOfTrue = Instructions.MakeLabel();
                Instructions.EmitBranchFalse(endOfTrue);
                Compile(node.IfTrue, asVoid);

                if (node.IfFalse != AstUtils.Empty()) {
                    var endOfFalse = Instructions.MakeLabel();
                    Instructions.EmitBranch(endOfFalse, false, !asVoid);
                    Instructions.MarkLabel(endOfTrue);
                    Compile(node.IfFalse, asVoid);
                    Instructions.MarkLabel(endOfFalse);
                } else {
                    Instructions.MarkLabel(endOfTrue);
                }
            }
        }

        #region Loops

        private void CompileLoopExpression(Expression expr) {
            var node = (LoopExpression)expr;
            var enterLoop = new EnterLoopInstruction(node, _locals, _compilationThreshold, Instructions.Count);

            PushLabelBlock(LabelScopeKind.Statement);
            LabelInfo breakLabel = DefineLabel(node.BreakLabel);
            LabelInfo continueLabel = DefineLabel(node.ContinueLabel);

            Instructions.MarkLabel(continueLabel.GetLabel(this));

            // emit loop body:
            Instructions.Emit(enterLoop);
            _loops.Push(enterLoop);
            CompileAsVoid(node.Body);
            _loops.Pop();

            // emit loop branch:
            Instructions.EmitBranch(continueLabel.GetLabel(this), expr.Type != typeof(void), false);

            Instructions.MarkLabel(breakLabel.GetLabel(this));

            PopLabelBlock(LabelScopeKind.Statement);

            enterLoop.FinishLoop(Instructions.Count);
        }

        #endregion

        private void CompileSwitchExpression(Expression expr) {
            var node = (SwitchExpression)expr;

            // only int constants can be dispatched through a table
            if (node.SwitchValue.Type != typeof(int) || node.Comparison is not null ||
                !node.Cases.All(static c => c.TestValues.All(static t => t is ConstantExpression))) {
                CompileSequentialSwitchExpression(node);
                return;
            }

            LabelInfo end = DefineLabel(null);
            bool hasValue = node.Type != typeof(void);

            Compile(node.SwitchValue);
            var caseDict = new Dictionary<int, int>();
            int switchIndex = Instructions.Count;
            Instructions.EmitSwitch(caseDict);

            if (node.DefaultBody is not null) {
                Compile(node.DefaultBody, !hasValue);
            } else {
                Debug.Assert(!hasValue);
            }
            Instructions.EmitBranch(end.GetLabel(this), false, hasValue);

            for (int i = 0; i < node.Cases.Count; i++) {
                var switchCase = node.Cases[i];

                int caseOffset = Instructions.Count - switchIndex;
                foreach (ConstantExpression testValue in switchCase.TestValues) {
                    int value = (int)testValue.Value!; // the test values have the type of the switch value, int

                    // the first of the cases with the same test value wins
                    caseDict.TryAdd(value, caseOffset);
                }

                Compile(switchCase.Body, !hasValue);

                if (i < node.Cases.Count - 1) {
                    Instructions.EmitBranch(end.GetLabel(this), false, hasValue);
                }
            }

            Instructions.MarkLabel(end.GetLabel(this));
        }

        // Compares the switch value with the test values one after another until one of them matches.
        private void CompileSequentialSwitchExpression(SwitchExpression node) {
            LabelInfo end = DefineLabel(null);
            bool hasValue = node.Type != typeof(void);

            var value = Expression.Parameter(node.SwitchValue.Type, "switchValue");
            Compile(node.SwitchValue);
            LocalDefinition local = _locals.DefineLocal(value, Instructions.Count);
            Instructions.EmitStoreLocal(local.Index);

            var caseLabels = new BranchLabel[node.Cases.Count];
            for (int i = 0; i < node.Cases.Count; i++) {
                caseLabels[i] = Instructions.MakeLabel();
                foreach (Expression testValue in node.Cases[i].TestValues) {
                    // this is how the compiler tests the values too, including with a comparison method lifted over nullable values
                    Compile(Expression.Equal(value, testValue, false, node.Comparison));
                    Instructions.EmitBranchTrue(caseLabels[i]);
                }
            }

            if (node.DefaultBody is not null) {
                Compile(node.DefaultBody, !hasValue);
            } else {
                Debug.Assert(!hasValue);
            }
            Instructions.EmitBranch(end.GetLabel(this), false, hasValue);

            for (int i = 0; i < node.Cases.Count; i++) {
                Instructions.MarkLabel(caseLabels[i]);
                Compile(node.Cases[i].Body, !hasValue);

                if (i < node.Cases.Count - 1) {
                    Instructions.EmitBranch(end.GetLabel(this), false, hasValue);
                }
            }

            Instructions.MarkLabel(end.GetLabel(this));
            _locals.UndefineLocal(local, Instructions.Count);
        }

        private void CompileLabelExpression(Expression expr) {
            var node = (LabelExpression)expr;

            // If we're an immediate child of a block, our label will already
            // be defined. If not, we need to define our own block so this
            // label isn't exposed except to its own child expression.
            LabelInfo? label = null;

            if (_labelBlock.Kind == LabelScopeKind.Block) {
                _labelBlock.TryGetLabelInfo(node.Target, out label);

                // We're in a block but didn't find our label, try switch
                if (label is null && _labelBlock.Parent is { Kind: LabelScopeKind.Switch } parent) {
                    parent.TryGetLabelInfo(node.Target, out label);
                }

                // if we're in a switch or block, we should've found the label
                Debug.Assert(label is not null);
            }

            label ??= DefineLabel(node.Target);

            if (node.DefaultValue is not null) {
                if (node.Target.Type == typeof(void)) {
                    CompileAsVoid(node.DefaultValue);
                } else {
                    Compile(node.DefaultValue);
                }
            }

            Instructions.MarkLabel(label.GetLabel(this));
        }

        private void CompileGotoExpression(Expression expr) {
            var node = (GotoExpression)expr;
            var labelInfo = ReferenceLabel(node.Target);

            if (node.Value is not null) {
                Compile(node.Value);
            }

            Instructions.EmitGoto(GetJumpLabel(node.Target, labelInfo), node.Type != typeof(void), node.Value is not null && node.Value.Type != typeof(void));
        }

        public BranchLabel GetBranchLabel(LabelTarget target) {
            return GetJumpLabel(target, ReferenceLabel(target));
        }

        private BranchLabel GetJumpLabel(LabelTarget target, LabelInfo labelInfo) {
            BranchLabel label = labelInfo.GetLabel(this);
            foreach (var loop in _loops) {
                loop.AddLabel(target, label);
            }
            return label;
        }

        public void PushLabelBlock(LabelScopeKind type) {
            _labelBlock = new LabelScopeInfo(_labelBlock, type);
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Usage", "CA1801:ReviewUnusedParameters", MessageId = "kind")]
        public void PopLabelBlock(LabelScopeKind kind) {
            Assert.NotNull(_labelBlock);
            Debug.Assert(_labelBlock.Kind == kind);
            _labelBlock = _labelBlock.Parent ?? throw new InvalidOperationException("The label block of the lambda cannot be popped.");
        }

        private LabelInfo EnsureLabel(LabelTarget node) {
            if (!_treeLabels.TryGetValue(node, out LabelInfo? result)) {
                _treeLabels[node] = result = new LabelInfo(node);
            }
            return result;
        }

        private LabelInfo ReferenceLabel(LabelTarget node) {
            LabelInfo result = EnsureLabel(node);
            result.Reference(_labelBlock);
            return result;
        }

        internal LabelInfo DefineLabel(LabelTarget? node) {
            if (node is null) {
                return new LabelInfo(null);
            }
            LabelInfo result = EnsureLabel(node);
            result.Define(_labelBlock);
            return result;
        }

        private bool TryPushLabelBlock(Expression node) {
            // Anything that is "statement-like" -- e.g. has no associated
            // stack state can be jumped into, with the exception of try-blocks
            // We indicate this by a "Block"
            // 
            // Otherwise, we push an "Expression" to indicate that it can't be
            // jumped into
            switch (node.NodeType) {
                default:
                    if (_labelBlock.Kind != LabelScopeKind.Expression) {
                        PushLabelBlock(LabelScopeKind.Expression);
                        return true;
                    }
                    return false;
                case ExpressionType.Label:
                    // LabelExpression is a bit special, if it's directly in a
                    // block it becomes associate with the block's scope. Same
                    // thing if it's in a switch case body.
                    if (_labelBlock.Kind == LabelScopeKind.Block) {
                        var label = ((LabelExpression)node).Target;
                        if (_labelBlock.ContainsTarget(label)) {
                            return false;
                        }
                        if (_labelBlock.Parent is { Kind: LabelScopeKind.Switch } parent &&
                            parent.ContainsTarget(label)) {
                            return false;
                        }
                    }
                    PushLabelBlock(LabelScopeKind.Statement);
                    return true;
                case ExpressionType.Block:
                    PushLabelBlock(LabelScopeKind.Block);
                    // Labels defined immediately in the block are valid for
                    // the whole block.
                    if (_labelBlock.Parent is not { Kind: LabelScopeKind.Switch }) {
                        DefineBlockLabels(node);
                    }
                    return true;
                case ExpressionType.Switch:
                    PushLabelBlock(LabelScopeKind.Switch);
                    // Define labels inside of the switch cases so theyare in
                    // scope for the whole switch. This allows "goto case" and
                    // "goto default" to be considered as local jumps.
                    var @switch = (SwitchExpression)node;
                    foreach (SwitchCase c in @switch.Cases) {
                        DefineBlockLabels(c.Body);
                    }
                    DefineBlockLabels(@switch.DefaultBody);
                    return true;

                // Remove this when Convert(Void) goes away.
                case ExpressionType.Convert:
                    if (node.Type != typeof(void)) {
                        // treat it as an expression
                        goto default;
                    }
                    PushLabelBlock(LabelScopeKind.Statement);
                    return true;

                case ExpressionType.Conditional:
                case ExpressionType.Loop:
                case ExpressionType.Goto:
                    PushLabelBlock(LabelScopeKind.Statement);
                    return true;
            }
        }

        private void DefineBlockLabels(Expression? node) {
            if (node is not BlockExpression block) {
                return;
            }

            for (int i = 0, n = block.Expressions.Count; i < n; i++) {
                Expression e = block.Expressions[i];

                if (e is LabelExpression label) {
                    DefineLabel(label.Target);
                }
            }
        }

        private void CompileThrowUnaryExpression(Expression expr, bool asVoid) {
            var node = (UnaryExpression)expr;

            if (node.Operand is null) {
                CompileParameterExpression(_exceptionForRethrowStack.Peek());
                if (asVoid) {
                    Instructions.EmitRethrowVoid();
                } else {
                    Instructions.EmitRethrow();
                }
            } else {
                Compile(node.Operand);
                if (asVoid) {
                    Instructions.EmitThrowVoid();
                } else {
                    Instructions.EmitThrow();
                }
            }

        }

        // TODO: remove (replace by true fault support)
        private static bool EndsWithRethrow(Expression expr) {
            if (expr.NodeType == ExpressionType.Throw) {
                var node = (UnaryExpression)expr;
                return node.Operand is null;
            }

            if (expr is BlockExpression block) {
                return EndsWithRethrow(block.Expressions[block.Expressions.Count - 1]);
            }
            return false;
        }


        // TODO: remove (replace by true fault support)
        private void CompileAsVoidRemoveRethrow(Expression expr) {
            int stackDepth = Instructions.CurrentStackDepth;

            if (expr.NodeType == ExpressionType.Throw) {
                Debug.Assert(((UnaryExpression)expr).Operand is null);
                return;
            }

            var node = (BlockExpression)expr;
            var end = CompileBlockStart(node);

            CompileAsVoidRemoveRethrow(node.Expressions[node.Expressions.Count - 1]);

            Debug.Assert(stackDepth == Instructions.CurrentStackDepth);

            CompileBlockEnd(end);
        }

        // A fault block is a handler which catches everything, runs the block and rethrows.
        private static TryExpression ReduceFault(TryExpression node, Expression fault) {
            Expression body = node.Type == typeof(void) && node.Body.Type != typeof(void)
                ? Expression.Block(typeof(void), node.Body)
                : node.Body;

            return Expression.MakeTry(node.Type, body, null, null, new[] {
                Expression.Catch(typeof(Exception), Expression.Block(node.Type, fault, Expression.Rethrow(node.Type)))
            });
        }

        private void CompileTryExpression(Expression expr) {
            var node = (TryExpression)expr;

            if (node.Fault is { } fault) {
                Compile(ReduceFault(node, fault));
                return;
            }

            BranchLabel end = Instructions.MakeLabel();
            BranchLabel gotoEnd = Instructions.MakeLabel();

            int tryStart = Instructions.Count;

            BranchLabel? startOfFinally = null;
            if (node.Finally is not null) {
                startOfFinally = Instructions.MakeLabel();
                Instructions.EmitEnterTryFinally(startOfFinally);
            }

            PushLabelBlock(LabelScopeKind.Try);
            // the values of the bodies of a void expression are discarded
            bool hasValue = node.Type != typeof(void);
            Compile(node.Body, !hasValue);

            int tryEnd = Instructions.Count;

            // handlers jump here:
            Instructions.MarkLabel(gotoEnd);
            Instructions.EmitGoto(end, hasValue, hasValue);
            
            // keep the result on the stack:     
            if (node.Handlers.Count > 0) {
                // TODO: emulates faults (replace by true fault support)
                if (node.Finally is null && node.Handlers.Count == 1) {
                    var handler = node.Handlers[0];
                    if (handler.Filter is null && handler.Test == typeof(Exception) && handler.Variable is null) {
                        if (EndsWithRethrow(handler.Body)) {
                            if (hasValue) {
                                Instructions.EmitEnterExceptionHandlerNonVoid();
                            } else {
                                Instructions.EmitEnterExceptionHandlerVoid();
                            }

                            // at this point the stack balance is prepared for the hidden exception variable:
                            int handlerLabel = Instructions.MarkRuntimeLabel();
                            int handlerStart = Instructions.Count;

                            // the body can rethrow before its end:
                            var faultException = Expression.Parameter(typeof(Exception));
                            var faultLocal = _locals.DefineLocal(faultException, handlerStart);
                            CompileSetVariable(faultException, false);
                            _exceptionForRethrowStack.Push(faultException);

                            CompileAsVoidRemoveRethrow(handler.Body);

                            _exceptionForRethrowStack.Pop();
                            _locals.UndefineLocal(faultLocal, Instructions.Count);
                            Instructions.EmitLeaveFault(hasValue);
                            Instructions.MarkLabel(end);

                            _handlers.Add(new ExceptionHandler(tryStart, tryEnd, handlerLabel, handlerStart, null));
                            PopLabelBlock(LabelScopeKind.Try);
                            return;
                        }
                    }
                }

                foreach (var handler in node.Handlers) {
                    PushLabelBlock(LabelScopeKind.Catch);

                    if (handler.Filter is not null) {
                        //PushLabelBlock(LabelScopeKind.Filter);
                        throw new NotImplementedException();
                        //PopLabelBlock(LabelScopeKind.Filter);
                    }

                    var parameter = handler.Variable ?? Expression.Parameter(handler.Test);

                    var local = _locals.DefineLocal(parameter, Instructions.Count);

                    // rethrow throws the caught exception even if the handler assigns another one to its variable
                    var caught = Expression.Parameter(handler.Test);
                    var caughtLocal = _locals.DefineLocal(caught, Instructions.Count);
                    _exceptionForRethrowStack.Push(caught);

                    // add a stack balancing nop instruction (exception handling pushes the current exception):
                    if (hasValue) {
                        Instructions.EmitEnterExceptionHandlerNonVoid();
                    } else {
                        Instructions.EmitEnterExceptionHandlerVoid();
                    }

                    // at this point the stack balance is prepared for the hidden exception variable:
                    int handlerLabel = Instructions.MarkRuntimeLabel();
                    int handlerStart = Instructions.Count;

                    // creates the box of a variable captured by a nested lambda, a new one on each execution
                    Instructions.EmitInitializeLocal(local.Index, parameter.Type);
                    CompileSetVariable(parameter, true);
                    CompileGetVariable(parameter);
                    CompileSetVariable(caught, true);
                    Compile(handler.Body, !hasValue);

                    _exceptionForRethrowStack.Pop();

                    // keep the value of the body on the stack:
                    Instructions.EmitLeaveExceptionHandler(hasValue, gotoEnd);

                    _handlers.Add(new ExceptionHandler(tryStart, tryEnd, handlerLabel, handlerStart, handler.Test));

                    PopLabelBlock(LabelScopeKind.Catch);
                
                    _locals.UndefineLocal(caughtLocal, Instructions.Count);
                    _locals.UndefineLocal(local, Instructions.Count);
                }
            }
            
            if (node.Finally is not null) {
                PushLabelBlock(LabelScopeKind.Finally);

                Instructions.MarkLabel(startOfFinally!); // made above for the finally block
                Instructions.EmitEnterFinally();
                CompileAsVoid(node.Finally);
                Instructions.EmitLeaveFinally();

                PopLabelBlock(LabelScopeKind.Finally);
            }

            Instructions.MarkLabel(end);

            PopLabelBlock(LabelScopeKind.Try);
        }

        private void CompileDynamicExpression(Expression expr) {
            var node = (DynamicExpression)expr;

            foreach (var arg in node.Arguments) {
                Compile(arg);
            }

            Instructions.EmitDynamic(node.DelegateType, node.Binder);
        }

        private void CompileMethodCallExpression(Expression expr) {
            var node = (MethodCallExpression)expr;

            var parameters = node.Method.GetParameters();

            // TODO:
            // Support pass by reference.
            // Note that LoopCompiler needs to be updated too.

            // force compilation for now for ref types
            // also could be a mutable value type, Delegate.CreateDelegate and MethodInfo.Invoke both can't handle this, we
            // need to generate code.
            if (!parameters.All(static p => !p.ParameterType.IsByRef) ||
                (!node.Method.IsStatic && node.Method.DeclaringType!.IsValueType && !node.Method.DeclaringType.IsPrimitive)) { // instance methods have a declaring type
                _forceCompile = true;
            }

            // A null T? is a null reference, which has no methods to call, yet the methods which Nullable<T> inherits
            // from object can be called on it (ToString, GetHashCode and Equals take it as an empty value).
            if (node.Object is not null && TypeUtils.IsNullableType(node.Object.Type)) {
                _forceCompile = true;
            }


            if (!node.Method.IsStatic) {
                Compile(node.Object!); // instance method calls have an instance
            }

            foreach (var arg in node.Arguments) {
                Compile(arg);
            }

            EmitCall(node.Method, parameters);
        }

        private static bool IsLiftedUnaryCall(UnaryExpression node, MethodInfo method) {
            // UnaryExpression.IsLifted doesn't strip the by-ref of the parameter,
            // so an operator taking an `in T?` parameter is reported as lifted
            Type parameterType = method.GetParameters()[0].ParameterType;
            if (parameterType.IsByRef) {
                parameterType = parameterType.GetElementType()!; // by-ref types have an element type
            }
            return node.IsLifted && !TypeUtils.AreEquivalent(parameterType, node.Operand.Type);
        }

        private void EmitLiftedBinaryCall(BinaryExpression node, MethodInfo method) {
            object? oneNull = null, bothNull = null;
            if (!node.IsLiftedToNull) {
                switch (node.NodeType) {
                    case ExpressionType.Equal:
                        oneNull = false;
                        bothNull = true;
                        break;
                    case ExpressionType.NotEqual:
                        oneNull = true;
                        bothNull = false;
                        break;
                    case ExpressionType.LessThan:
                    case ExpressionType.LessThanOrEqual:
                    case ExpressionType.GreaterThan:
                    case ExpressionType.GreaterThanOrEqual:
                        oneNull = false;
                        bothNull = false;
                        break;
                }
            }

            EmitLiftedCall(method, 2, oneNull, bothNull);
        }

        private void EmitLiftedCall(MethodInfo method, int operandCount, object? oneNull, object? allNull) {
            Instructions.Emit(new LiftedCallInstruction(CallInstruction.Create(method, method.GetParameters()), operandCount, oneNull, allNull));
        }

        public void EmitCall(MethodInfo method) {
            EmitCall(method, method.GetParameters());
        }

        public void EmitCall(MethodInfo method, ParameterInfo[] parameters) {
            Instruction instruction;

            try {
                instruction = CallInstruction.Create(method, parameters);
            } catch (SecurityException) {
                _forceCompile = true;
                
                Instructions.Emit(new PopNInstruction((method.IsStatic ? 0 : 1) + parameters.Length));
                if (method.ReturnType != typeof(void)) {
                    Instructions.EmitLoad(null);
                }

                return;
            }

            // MethodInfoCallInstruction checks the instance on its own
            if (!method.IsStatic && !method.IsVirtual && !method.DeclaringType!.IsValueType // instance methods have a declaring type
                && instruction is not MethodInfoCallInstruction) {
                instruction = new NonVirtualCallInstruction((CallInstruction)instruction);
            }

            Instructions.Emit(instruction);
        }

        private void CompileNewExpression(Expression expr) {
            var node = (NewExpression)expr;

            if (node.Constructor is not null) {
                var parameters = node.Constructor.GetParameters();
                if (!parameters.All(static p => !p.ParameterType.IsByRef)
#if FEATURE_LCG
                     || node.Constructor.DeclaringType == typeof(DynamicMethod)
#endif
                ) {
                    _forceCompile = true;
                }
            }

            if (node.Constructor is not null) {
                foreach (var arg in node.Arguments) {
                    Compile(arg);
                }
                Instructions.EmitNew(node.Constructor);
            } else {
                Debug.Assert(expr.Type.IsValueType);
                Instructions.EmitDefaultValue(node.Type);
            }
        }

        private void CompileMemberExpression(Expression expr) {
            var node = (MemberExpression)expr;

            var member = node.Member;
            if (member is FieldInfo fi) {
                if (fi.IsLiteral) {
                    Instructions.EmitLoad(fi.GetRawConstantValue(), fi.FieldType);
                } else if (fi.IsStatic) {
                    if (fi.IsInitOnly) {
                        Instructions.EmitLoad(fi.GetValue(null), fi.FieldType);
                    } else {
                        Instructions.EmitLoadField(fi);
                    }
                } else {
                    Compile(node.Expression!); // instance fields have an instance
                    // TODO: the instance can be a Nullable<T>, whose fields are private. Compiled code reads them through
                    // the address of the struct, so a null T? gives their default values, and the interpreter cannot access
                    // them at all. The same applies to storing into a field (see StoreFieldInstruction).
                    Instructions.EmitLoadField(fi);
                }
                return;
            }

            if (member is PropertyInfo pi) {
                var method = pi.GetGetMethod(true) ?? throw new InvalidOperationException($"Property {pi.Name} has no get accessor.");
                if (node.Expression is not null) {
                    Compile(node.Expression);

                    // a null T? is a null reference, which can't be used to invoke members of Nullable<T>
                    if (TypeUtils.IsNullableType(node.Expression.Type)) {
                        if (pi.Name == "HasValue") {
                            // a non-null T? is a boxed T
                            Instructions.EmitTypeIs(TypeUtils.GetNonNullableType(node.Expression.Type));
                        } else {
                            Debug.Assert(pi.Name == "Value");
                            Instructions.EmitRequireNullableValue();
                        }
                        return;
                    }
                }
                EmitCall(method);
                return;
            }

            throw new System.NotImplementedException();
        }

        private void CompileNewArrayExpression(Expression expr) {
            var node = (NewArrayExpression)expr;

            foreach (var arg in node.Expressions) {
                Compile(arg);
            }

            Type elementType = node.Type.GetElementType()!; // node.Type is an array type
            int rank = node.Expressions.Count;

            if (node.NodeType == ExpressionType.NewArrayInit) {
                Instructions.EmitNewArrayInit(elementType, rank);
            } else if (node.NodeType == ExpressionType.NewArrayBounds) {
                if (rank == 1) {
                    Instructions.EmitNewArray(elementType);
                } else {
                    Instructions.EmitNewArrayBounds(elementType, rank);
                }
            } else {
                throw new System.NotImplementedException();
            }
        }

        private void CompileExtensionExpression(Expression expr) {
            if (expr is IInstructionProvider instructionProvider) {
                instructionProvider.AddInstructions(this);
                return;
            }

            if (expr.CanReduce) {
                Compile(expr.Reduce());
            } else {
                throw new System.NotImplementedException();
            }
        }

        private void CompileDebugInfoExpression(Expression expr) {
            var node = (DebugInfoExpression)expr;
            int start = Instructions.Count;
            var info = new DebugInfo()
            {
                Index = start,
                FileName = node.Document.FileName,
                StartLine = node.StartLine,
                EndLine = node.EndLine,
                IsClear = node.IsClear
            };
            _debugInfos.Add(info);
        }

        private void CompileRuntimeVariablesExpression(Expression expr) {
            // Generates IRuntimeVariables for all requested variables
            var node = (RuntimeVariablesExpression)expr;
            foreach (var variable in node.Variables) {
                EnsureAvailableForClosure(variable);
                CompileGetBoxedVariable(variable);
            }

            Instructions.EmitNewRuntimeVariables(node.Variables.Count);
        }

        private void CompileLambdaExpression(Expression expr) {
            var node = (LambdaExpression)expr;
            var compiler = new LightCompiler(this);
            var creator = compiler.CompileTop(node);

            if (compiler._forceCompile && compiler._locals.ClosureVariables is not null) {
                // The nested lambda can't be interpreted and uses variables of this lambda or of an enclosing one,
                // so it can only be compiled together with the lambda which declares them (the closure variables
                // are also closure variables of this lambda, so the enclosing lambdas are told in turn).
                // The instructions are discarded, only the stack depth has to remain consistent.
                _forceCompile = true;
                Instructions.EmitLoad(null);
                return;
            }

            if (compiler._locals.ClosureVariables is not null) {
                foreach (ParameterExpression variable in compiler._locals.ClosureVariables.Keys) {
                    CompileGetBoxedVariable(variable);
                }
            }
            Instructions.EmitCreateDelegate(creator);
        }

        private void CompileCoalesceBinaryExpression(Expression expr) {
            var node = (BinaryExpression)expr;

            if (node.Conversion is not null) {
                throw new NotImplementedException();
            }

            var leftNotNull = Instructions.MakeLabel();
            var end = Instructions.MakeLabel();
            Compile(node.Left);
            Instructions.EmitCoalescingBranch(leftNotNull);
            Instructions.EmitPop();
            Compile(node.Right);
            // the value of the right operand may need a conversion too, e.g. long? ?? int or long? ?? int?
            if (node.Right.Type.IsValueType && !TypeUtils.AreEquivalent(node.Right.Type, node.Type)) {
                if (TypeUtils.IsNullableType(node.Right.Type)) {
                    // a null right operand stays null
                    var rightNotNull = Instructions.MakeLabel();
                    Instructions.EmitCoalescingBranch(rightNotNull);
                    Instructions.EmitBranch(end, true, true);
                    Instructions.MarkLabel(rightNotNull);
                }
                CompileConvertToType(TypeUtils.GetNonNullableType(node.Right.Type), TypeUtils.GetNonNullableType(node.Type), true);
            }
            Instructions.EmitBranch(end, true, true);
            Instructions.MarkLabel(leftNotNull);
            // the value of a nullable operand may need a conversion, e.g. int? ?? long
            if (TypeUtils.IsNullableType(node.Left.Type)) {
                CompileConvertToType(TypeUtils.GetNonNullableType(node.Left.Type), TypeUtils.GetNonNullableType(node.Type), false);
            }
            Instructions.MarkLabel(end);
        }

        private void CompileInvocationExpression(Expression expr) {
            var node = (InvocationExpression)expr;

            // TODO: LambdaOperand optimization (see compiler)
            if (typeof(LambdaExpression).IsAssignableFrom(node.Expression.Type)) {
                throw new System.NotImplementedException();
            }

            // TODO: do not create a new Call Expression
            CompileMethodCallExpression(Expression.Call(node.Expression, node.Expression.Type.GetMethod("Invoke")!, node.Arguments)); // invoked expressions are delegates
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Usage", "CA1801:ReviewUnusedParameters", MessageId = "expr")]
        private void CompileListInitExpression(Expression expr) {
            throw new System.NotImplementedException();
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Usage", "CA1801:ReviewUnusedParameters", MessageId = "expr")]
        private void CompileMemberInitExpression(Expression expr) {
            throw new System.NotImplementedException();
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Usage", "CA1801:ReviewUnusedParameters", MessageId = "expr")]
        private void CompileQuoteUnaryExpression(Expression expr) {
            throw new System.NotImplementedException();
        }

        private void CompileUnboxUnaryExpression(Expression expr) {
            var node = (UnaryExpression)expr;
            Compile(node.Operand);
            Instructions.EmitCast(node.Type);
        }

        private void CompileTypeEqualExpression(Expression expr) {
            Debug.Assert(expr.NodeType == ExpressionType.TypeEqual);
            var node = (TypeBinaryExpression)expr;

            Compile(node.Expression);
            // a boxed nullable value has the underlying type
            Instructions.EmitLoad(TypeUtils.GetNonNullableType(node.TypeOperand));
            Instructions.EmitTypeEquals();
        }

        private void CompileTypeAsExpression(UnaryExpression node) {
            Compile(node.Operand);
            Instructions.EmitTypeAs(node.Type);
        }

        private void CompileTypeIsExpression(Expression expr) {
            Debug.Assert(expr.NodeType == ExpressionType.TypeIs);
            var node = (TypeBinaryExpression)expr;

            Compile(node.Expression);

            // use TypeEqual for sealed types:
            if (node.TypeOperand.IsSealed) {
                Instructions.EmitLoad(TypeUtils.GetNonNullableType(node.TypeOperand));
                Instructions.EmitTypeEquals();
            } else {
                Instructions.EmitTypeIs(node.TypeOperand);
            }
        }

        // compound assignments and increment/decrement assignments
        private void CompileReducibleExpression(Expression expr) {
            Expression target = expr is BinaryExpression binary ? binary.Left : ((UnaryExpression)expr).Operand;
            Expression? instance = target switch {
                MemberExpression member => member.Expression,
                IndexExpression index => index.Object,
                _ => null
            };

            // The reduction copies the instance into a temporary variable. The interpreter does not copy
            // value types there, so it would modify the original, unlike the compiled code.
            if (instance is not null && instance.Type.IsValueType) {
                throw new NotImplementedException("Compound assignment to a member of a value type");
            }

            Compile(expr.Reduce());
        }

        internal void Compile(Expression expr, bool asVoid) {
            if (asVoid) {
                CompileAsVoid(expr);
            } else {
                Compile(expr);
            }
        }

        internal void CompileAsVoid(Expression expr) {
            bool pushLabelBlock = TryPushLabelBlock(expr);
            int startingStackDepth = Instructions.CurrentStackDepth;
            switch (expr.NodeType) {
                case ExpressionType.Assign:
                    CompileAssignBinaryExpression(expr, true);
                    break;

                case ExpressionType.Block:
                    CompileBlockExpression(expr, true);
                    break;

                case ExpressionType.Throw:
                    CompileThrowUnaryExpression(expr, true);
                    break;

                case ExpressionType.Constant:
                case ExpressionType.Default:
                case ExpressionType.Parameter:
                    // no-op
                    break;

                default:
                    CompileNoLabelPush(expr);
                    if (expr.Type != typeof(void)) {
                        Instructions.EmitPop();
                    }
                    break;
            }
            Debug.Assert(Instructions.CurrentStackDepth == startingStackDepth);
            if (pushLabelBlock) {
                PopLabelBlock(_labelBlock.Kind);
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Maintainability", "CA1502:AvoidExcessiveComplexity")]
        private void CompileNoLabelPush(Expression expr) {
            int startingStackDepth = Instructions.CurrentStackDepth;
            switch (expr.NodeType) {
                case ExpressionType.Add: CompileBinaryExpression(expr); break;
                case ExpressionType.AddChecked: CompileBinaryExpression(expr); break;
                case ExpressionType.And: CompileBinaryExpression(expr); break;
                case ExpressionType.AndAlso: CompileAndAlsoBinaryExpression(expr); break;
                case ExpressionType.ArrayLength: CompileUnaryExpression(expr); break;
                case ExpressionType.ArrayIndex: CompileBinaryExpression(expr); break;
                case ExpressionType.Call: CompileMethodCallExpression(expr); break;
                case ExpressionType.Coalesce: CompileCoalesceBinaryExpression(expr); break;
                case ExpressionType.Conditional: CompileConditionalExpression(expr, expr.Type == typeof(void)); break;
                case ExpressionType.Constant: CompileConstantExpression(expr); break;
                case ExpressionType.Convert: CompileConvertUnaryExpression(expr); break;
                case ExpressionType.ConvertChecked: CompileConvertUnaryExpression(expr); break;
                case ExpressionType.Divide: CompileBinaryExpression(expr); break;
                case ExpressionType.Equal: CompileBinaryExpression(expr); break;
                case ExpressionType.ExclusiveOr: CompileBinaryExpression(expr); break;
                case ExpressionType.GreaterThan: CompileBinaryExpression(expr); break;
                case ExpressionType.GreaterThanOrEqual: CompileBinaryExpression(expr); break;
                case ExpressionType.Invoke: CompileInvocationExpression(expr); break;
                case ExpressionType.Lambda: CompileLambdaExpression(expr); break;
                case ExpressionType.LeftShift: CompileBinaryExpression(expr); break;
                case ExpressionType.LessThan: CompileBinaryExpression(expr); break;
                case ExpressionType.LessThanOrEqual: CompileBinaryExpression(expr); break;
                case ExpressionType.ListInit: CompileListInitExpression(expr); break;
                case ExpressionType.MemberAccess: CompileMemberExpression(expr); break;
                case ExpressionType.MemberInit: CompileMemberInitExpression(expr); break;
                case ExpressionType.Modulo: CompileBinaryExpression(expr); break;
                case ExpressionType.Multiply: CompileBinaryExpression(expr); break;
                case ExpressionType.MultiplyChecked: CompileBinaryExpression(expr); break;
                case ExpressionType.Negate: CompileUnaryExpression(expr); break;
                case ExpressionType.UnaryPlus: CompileUnaryExpression(expr); break;
                case ExpressionType.NegateChecked: CompileUnaryExpression(expr); break;
                case ExpressionType.New: CompileNewExpression(expr); break;
                case ExpressionType.NewArrayInit: CompileNewArrayExpression(expr); break;
                case ExpressionType.NewArrayBounds: CompileNewArrayExpression(expr); break;
                case ExpressionType.Not: CompileUnaryExpression(expr); break;
                case ExpressionType.NotEqual: CompileBinaryExpression(expr); break;
                case ExpressionType.Or: CompileBinaryExpression(expr); break;
                case ExpressionType.OrElse: CompileOrElseBinaryExpression(expr); break;
                case ExpressionType.Parameter: CompileParameterExpression(expr); break;
                case ExpressionType.Power: CompileBinaryExpression(expr); break;
                case ExpressionType.Quote: CompileQuoteUnaryExpression(expr); break;
                case ExpressionType.RightShift: CompileBinaryExpression(expr); break;
                case ExpressionType.Subtract: CompileBinaryExpression(expr); break;
                case ExpressionType.SubtractChecked: CompileBinaryExpression(expr); break;
                case ExpressionType.TypeAs: CompileUnaryExpression(expr); break;
                case ExpressionType.TypeIs: CompileTypeIsExpression(expr); break;
                case ExpressionType.Assign: CompileAssignBinaryExpression(expr, expr.Type == typeof(void)); break;
                case ExpressionType.Block: CompileBlockExpression(expr, expr.Type == typeof(void)); break;
                case ExpressionType.DebugInfo: CompileDebugInfoExpression(expr); break;
                case ExpressionType.Decrement: CompileUnaryExpression(expr); break;
                case ExpressionType.Dynamic: CompileDynamicExpression(expr); break;
                case ExpressionType.Default: CompileDefaultExpression(expr); break;
                case ExpressionType.Extension: CompileExtensionExpression(expr); break;
                case ExpressionType.Goto: CompileGotoExpression(expr); break;
                case ExpressionType.Increment: CompileUnaryExpression(expr); break;
                case ExpressionType.Index: CompileIndexExpression(expr); break;
                case ExpressionType.Label: CompileLabelExpression(expr); break;
                case ExpressionType.RuntimeVariables: CompileRuntimeVariablesExpression(expr); break;
                case ExpressionType.Loop: CompileLoopExpression(expr); break;
                case ExpressionType.Switch: CompileSwitchExpression(expr); break;
                case ExpressionType.Throw: CompileThrowUnaryExpression(expr, expr.Type == typeof(void)); break;
                case ExpressionType.Try: CompileTryExpression(expr); break;
                case ExpressionType.Unbox: CompileUnboxUnaryExpression(expr); break;
                case ExpressionType.TypeEqual: CompileTypeEqualExpression(expr); break;
                case ExpressionType.OnesComplement: CompileUnaryExpression(expr); break;
                case ExpressionType.IsTrue: CompileUnaryExpression(expr); break;
                case ExpressionType.IsFalse: CompileUnaryExpression(expr); break;
                case ExpressionType.AddAssign:
                case ExpressionType.AndAssign:
                case ExpressionType.DivideAssign:
                case ExpressionType.ExclusiveOrAssign:
                case ExpressionType.LeftShiftAssign:
                case ExpressionType.ModuloAssign:
                case ExpressionType.MultiplyAssign:
                case ExpressionType.OrAssign:
                case ExpressionType.PowerAssign:
                case ExpressionType.RightShiftAssign:
                case ExpressionType.SubtractAssign:
                case ExpressionType.AddAssignChecked:
                case ExpressionType.MultiplyAssignChecked:
                case ExpressionType.SubtractAssignChecked:
                case ExpressionType.PreIncrementAssign:
                case ExpressionType.PreDecrementAssign:
                case ExpressionType.PostIncrementAssign:
                case ExpressionType.PostDecrementAssign:
                    CompileReducibleExpression(expr); break;
                default: throw Assert.Unreachable;
            }

            Debug.Assert(Instructions.CurrentStackDepth == startingStackDepth + (expr.Type == typeof(void) ? 0 : 1));
        }

        public void Compile(Expression expr) {
            bool pushLabelBlock = TryPushLabelBlock(expr);
            CompileNoLabelPush(expr);
            if (pushLabelBlock) {
                PopLabelBlock(_labelBlock.Kind);
            }
        }
    }
}
