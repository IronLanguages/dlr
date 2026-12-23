// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

using Microsoft.Scripting.Ast;
using Microsoft.Scripting.Utils;

namespace Microsoft.Scripting.Interpreter {
    using AstUtils = Microsoft.Scripting.Ast.Utils;
    using LoopFunc = Func<object?[], StrongBox<object?>[]?, InterpretedFrame, int>;

    internal sealed class LoopCompiler : ExpressionVisitor {
        private readonly struct LoopVariable {
            public readonly ExpressionAccess Access;

            // a variable that holds on the strong box for closure variables:
            public readonly ParameterExpression? BoxStorage;

            public LoopVariable(ExpressionAccess access, ParameterExpression? box) {
                Access = access;
                BoxStorage = box;
            }

            public override string ToString() {
                return Access + " " + BoxStorage;
            }
        }

        private readonly ParameterExpression _frameDataVar;
        private readonly ParameterExpression _frameClosureVar;
        private readonly ParameterExpression _frameVar;
        private readonly LabelTarget _returnLabel;
        // locals and closure variables defined outside the loop
        private readonly Dictionary<ParameterExpression, LocalVariable> _outerVariables;
        private readonly Dictionary<ParameterExpression, LocalVariable>? _closureVariables;
        private readonly LoopExpression _loop;
        private ReadOnlyCollectionBuilder<ParameterExpression>? _temps;
        // tracks variables that flow in and flow out for initialization and 
        private readonly Dictionary<ParameterExpression, LoopVariable> _loopVariables;
        // variables which are defined and used within the loop
        private HashSet<ParameterExpression>? _loopLocals;

        // the labels which the jumps in the loop go to, null if there are no jumps
        private readonly HybridReferenceDictionary<LabelTarget, BranchLabel>? _labelMapping;
        private readonly int _loopStartInstructionIndex;
        private readonly int _loopEndInstructionIndex;

        // the debug infos of the interpreter, and the instruction indexes of the sequence points in the loop, by file and lines
        private readonly DebugInfo[] _debugInfos;
        private Dictionary<Tuple<string?, int, int>, int>? _sequencePoints;
        // the depth of the nested lambdas being visited, whose sequence points the loop doesn't record
        private int _lambdaDepth;

        internal LoopCompiler(LoopExpression loop, HybridReferenceDictionary<LabelTarget, BranchLabel>? labelMapping, Dictionary<ParameterExpression, LocalVariable> locals,
            Dictionary<ParameterExpression, LocalVariable>? closureVariables, DebugInfo[] debugInfos, int loopStartInstructionIndex, int loopEndInstructionIndex) {
            _loop = loop;
            _debugInfos = debugInfos;
            _outerVariables = locals;
            _closureVariables = closureVariables;
            _frameDataVar = Expression.Parameter(typeof(object[]));
            _frameClosureVar = Expression.Parameter(typeof(StrongBox<object>[]));
            _frameVar = Expression.Parameter(typeof(InterpretedFrame));
            _loopVariables = new Dictionary<ParameterExpression, LoopVariable>();
            _returnLabel = Expression.Label(typeof(int));
            _labelMapping = labelMapping;
            _loopStartInstructionIndex = loopStartInstructionIndex;
            _loopEndInstructionIndex = loopEndInstructionIndex;
        }

        internal LoopFunc CreateDelegate() {
            var loop = (LoopExpression)Visit(_loop);
            var body = new ReadOnlyCollectionBuilder<Expression>();
            var finallyClause = new ReadOnlyCollectionBuilder<Expression>();

            // until the loop passes its first sequence point, the debug info is that of the loop, also when the loop has no sequence points
            // and the field still holds one that an earlier loop of the frame passed
            body.Add(RecordSequencePoint(_loopStartInstructionIndex));

            foreach (var variable in _loopVariables) {
                if (!_outerVariables.TryGetValue(variable.Key, out LocalVariable? local)) {
                    local = _closureVariables![variable.Key]; // VisitVariable tracks only the variables found in one of the dictionaries
                }
                Expression elemRef = local.LoadFromArray(_frameDataVar, _frameClosureVar);

                if (local.InClosureOrBoxed) {
                    var box = variable.Value.BoxStorage;
                    Assert.NotNull(box);
                    body.Add(Expression.Assign(box, elemRef));
                    AddTemp(box);
                } else {
                    // Always initialize the variable even if it is only written to.
                    // If a write-only variable is actually not assigned during execution of the loop we will still write some value back.
                    // This value must be the original value, which we assign at entry.
                    body.Add(Expression.Assign(variable.Key, AstUtils.Convert(elemRef, variable.Key.Type)));

                    if ((variable.Value.Access & ExpressionAccess.Write) != 0) {
                        finallyClause.Add(Expression.Assign(elemRef, AstUtils.Box(variable.Key)));
                    }

                    AddTemp(variable.Key);
                }
            }

            if (finallyClause.Count > 0) {
                body.Add(Expression.TryFinally(loop, Expression.Block(finallyClause)));
            } else {
                body.Add(loop);
            }

            body.Add(Expression.Label(_returnLabel, Expression.Constant(_loopEndInstructionIndex - _loopStartInstructionIndex)));

            var lambda = Expression.Lambda<LoopFunc>(
                _temps is not null ? Expression.Block(_temps.ToReadOnlyCollection(), body) : Expression.Block(body),
                new[] { _frameDataVar, _frameClosureVar, _frameVar }
            );
            return lambda.Compile();
        }

        protected override Expression VisitExtension(Expression node) {
            // Reduce extensions before we visit them so that we operate on a plain DLR tree,
            // where we know relationships among the nodes (which nodes represent write context etc.).
            if (node.CanReduce) {
                return Visit(node.Reduce());
            }

            return base.VisitExtension(node);
        }

        #region Sequence points

        protected override Expression VisitDebugInfo(DebugInfoExpression node) {
            // The compiled loop doesn't update InterpretedFrame.InstructionIndex, so it records the sequence points it passes instead.
            // A cleared sequence point (ClearDebugInfo) isn't recorded: the statement before it stays the current one. Nor is a sequence
            // point of a nested lambda, which may run when the loop doesn't, or doesn't run anymore.
            // A sequence point is recorded by its instruction index. A statement without instructions shares it with what follows the
            // statement, so the debug info is that of the next statement, or a clearance, rather than that of the statement.
            if (_lambdaDepth == 0 && !node.IsClear) {
                if (TryGetSequencePoint(node, out int index)) {
                    return RecordSequencePoint(index);
                }

                // Without the index, the loop keeps the sequence point before this one while it runs this one. Most likely, an extension node
                // that the interpreter compiles itself (IInstructionProvider) doesn't record the sequence point that its reduction has.
                Debug.Fail($"the sequence point at {node.Document.FileName}({node.StartLine}-{node.EndLine}) in a compiled loop should be among those that the interpreter recorded in the loop");
            }
            return node;
        }

        private Expression RecordSequencePoint(int instructionIndex) {
            return Expression.Block(
                typeof(void),
                Expression.Assign(Expression.Field(_frameVar, InterpretedFrame.LoopSequencePointIndexField), AstUtils.Constant(instructionIndex))
            );
        }

        private bool TryGetSequencePoint(DebugInfoExpression node, out int instructionIndex) {
            // The loop compiler reduces the extension nodes of the loop again, which can make new DebugInfoExpressions, so the sequence point
            // is found by its file and lines among those that the interpreter recorded in the loop. Of several on the same lines, the first
            // one in the loop is taken.
            if (_sequencePoints is null) {
                _sequencePoints = new Dictionary<Tuple<string?, int, int>, int>();
                for (int i = _debugInfos.Length - 1; i >= 0; i--) { // backwards, so that the first one wins
                    DebugInfo info = _debugInfos[i];
                    if (info.Index >= _loopStartInstructionIndex && info.Index < _loopEndInstructionIndex && !info.IsClear) {
                        _sequencePoints[Tuple.Create(info.FileName, info.StartLine, info.EndLine)] = info.Index;
                    }
                }
            }

            return _sequencePoints.TryGetValue(Tuple.Create<string?, int, int>(node.Document.FileName, node.StartLine, node.EndLine), out instructionIndex);
        }

        #endregion

        #region Gotos

        protected override Expression VisitGoto(GotoExpression node) {
            var target = node.Target;
            var value = Visit(node.Value);
            
            // TODO: Is it possible for an inner reducible node of the loop to rely on nodes produced by reducing outer reducible nodes? 

            // Unknown label => must be within the loop:
            if (_labelMapping is null || !_labelMapping.TryGetValue(target, out BranchLabel? label)) {
                return node.Update(target, value);
            }

            // Known label within the loop:
            if (label.TargetIndex >= _loopStartInstructionIndex && label.TargetIndex < _loopEndInstructionIndex) {
                return node.Update(target, value);
            }

            return Expression.Return(_returnLabel, 
                (value is not null) ?
                    Expression.Call(_frameVar, InterpretedFrame.GotoMethod, Expression.Constant(label.LabelIndex), AstUtils.Box(value)) :
                    Expression.Call(_frameVar, InterpretedFrame.VoidGotoMethod, Expression.Constant(label.LabelIndex)),
                node.Type
           );
        }

        #endregion

        #region Local Variables

        // Gather all outer variables accessed in the loop.
        // Determines which ones are read from and written to. 
        // We will consider a variable as "read" if it is read anywhere in the loop even though 
        // the first operation might actually always be "write". We could do better if we had CFG.

        protected override Expression VisitBlock(BlockExpression node) {
            var variables = node.Variables;
            var prevLocals = EnterVariableScope(variables);
            
            var res = base.VisitBlock(node);

            ExitVariableScope(prevLocals);
            return res;
        }

        private HashSet<ParameterExpression>? EnterVariableScope(ICollection<ParameterExpression> variables) {
            if (_loopLocals is null) {
                _loopLocals = new HashSet<ParameterExpression>(variables);
                return null;
            }
           
            var prevLocals = new HashSet<ParameterExpression>(_loopLocals);
            _loopLocals.UnionWith(variables);
            return prevLocals;
        }

        protected override CatchBlock VisitCatchBlock(CatchBlock node) {
            if (node.Variable is not null) {
                var prevLocals = EnterVariableScope(new[] { node.Variable });
                var res = base.VisitCatchBlock(node);
                ExitVariableScope(prevLocals);
                return res;
            }

            return base.VisitCatchBlock(node);
        }

        protected override Expression VisitLambda<T>(Expression<T> node) {
            var prevLocals = EnterVariableScope(node.Parameters);
            _lambdaDepth++;
            try {
                return base.VisitLambda<T>(node);
            } finally {
                _lambdaDepth--;
                ExitVariableScope(prevLocals);
            }
        }

        private void ExitVariableScope(HashSet<ParameterExpression>? prevLocals) {
            _loopLocals = prevLocals;
        }

        protected override Expression VisitBinary(BinaryExpression node) {
            // reduce compound assignments:
            if (node.CanReduce) {
                return Visit(node.Reduce());
            }
            Debug.Assert(!node.NodeType.IsReadWriteAssignment());

            if (node.Left is ParameterExpression param && node.NodeType == ExpressionType.Assign) {
                var left = VisitVariable(param, ExpressionAccess.Write);
                var right = Visit(node.Right);

                // left parameter is a boxed variable:
                if (left.Type != param.Type) {
                    Debug.Assert(left.Type == typeof(object));

                    if (right is ConstantExpression constant) {
                        // { left.Value = (object)right, right }, with the value boxed once, here, rather than at each assignment
                        return Expression.Block(
                            node.Update(left, Expression.Constant(constant.Value, typeof(object))),
                            right
                        );
                    }

                    Expression rightVar;
                    if (right.NodeType != ExpressionType.Parameter) {
                        // { left.Value = (object)(rightVar = right), rightVar }
                        rightVar = AddTemp(Expression.Parameter(right.Type));
                        right = Expression.Assign(rightVar, right);
                    } else {
                        // { left.Value = (object)right, right }
                        rightVar = right;
                    }

                    return Expression.Block(
                        node.Update(left, Expression.Convert(right, left.Type)),
                        rightVar
                    );
                }

                return node.Update(left, right);
            }

            return base.VisitBinary(node);
        }

        protected override Expression VisitUnary(UnaryExpression node) {
            // reduce inplace increment/decrement:
            if (node.CanReduce) {
                return Visit(node.Reduce());
            }
            Debug.Assert(!node.NodeType.IsReadWriteAssignment());
            return base.VisitUnary(node);
        }

        // TODO: if we supported ref/out parameter we would need to override 
        // MethodCallExpression, VisitDynamic and VisitNew

        protected override Expression VisitParameter(ParameterExpression node) {
            return VisitVariable(node, ExpressionAccess.Read);
        }

        private Expression VisitVariable(ParameterExpression node, ExpressionAccess access) {
            ParameterExpression? box;

            // _loopLocals is null before the first block, e.g. in a loop body which isn't a block
            if (_loopLocals is not null && _loopLocals.Contains(node)) {
                // local to the loop - not propagated in or out
                return node;
            }

            if (_loopVariables.TryGetValue(node, out LoopVariable existing)) {

                // existing outer variable that we are already tracking
                box = existing.BoxStorage;
                _loopVariables[node] = new LoopVariable(existing.Access | access, box);
            } else if (_outerVariables.TryGetValue(node, out LocalVariable? loc) || 
                (_closureVariables is not null && _closureVariables.TryGetValue(node, out loc))) {

                // not tracking this variable yet, but defined in outer scope and seen for the 1st time
                box = loc.InClosureOrBoxed ? Expression.Parameter(typeof(StrongBox<object>), node.Name) : null;
                _loopVariables[node] = new LoopVariable(access, box);
            } else {

                // node is a variable defined in a nested lambda -> skip
                return node;
            }

            if (box is null)
                return node;

            if ((access & ExpressionAccess.Write) != 0) {
                // compound assignments were reduced:
                Debug.Assert((access & ExpressionAccess.Read) == 0);

                // box.Value = (object)rhs
                return LightCompiler.Unbox(box);
            } 

            // (T)box.Value
            return Expression.Convert(LightCompiler.Unbox(box), node.Type);
        }

        private ParameterExpression AddTemp(ParameterExpression variable) {
            _temps ??= new ReadOnlyCollectionBuilder<ParameterExpression>();

            _temps.Add(variable);
            return variable;
        }

        #endregion
    }
}
