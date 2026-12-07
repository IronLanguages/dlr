// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

using Microsoft.Scripting.Ast;
using Microsoft.Scripting.Debugging.CompilerServices;
using Microsoft.Scripting.Generation;

using NUnit.Framework;

using AstUtils = Microsoft.Scripting.Ast.Utils;

namespace Microsoft.Dynamic.Test {
    [TestFixture]
    public class GeneratorExpressionTests {
        /// <summary>
        ///   Replaces one node of a tree with another.
        /// </summary>
        private sealed class Replacer(Expression from, Expression to) : ExpressionVisitor {
            public override Expression Visit(Expression node) => node == from ? to : base.Visit(node);
        }

        /// <summary>
        ///   A generator body assigning to a target that changes across a yield in the assigned value:
        ///   <c>holder.Value = { yield "yield"; holder = Second; Value }</c>.
        /// </summary>
        /// <remarks>
        ///   With rewriteAssignments, the target is evaluated before the yield, so <see cref="First"/> gets the value;
        ///   without, after it, so <see cref="Second"/> does.
        /// </remarks>
        private sealed class AssignmentAcrossYield {
            public StrongBox<object> First { get; } = new();
            public StrongBox<object> Second { get; } = new();
            public LabelTarget Label { get; } = Expression.Label(typeof(object), "yield");
            public ConstantExpression Value { get; } = Expression.Constant("original", typeof(object));
            public Expression Body { get; }

            public AssignmentAcrossYield() {
                var holder = Expression.Variable(typeof(StrongBox<object>), "holder");
                Body = Expression.Block(
                    typeof(void),
                    [holder],
                    Expression.Assign(holder, Expression.Constant(First)),
                    Expression.Assign(
                        Expression.Field(holder, nameof(StrongBox<object>.Value)),
                        Expression.Block(
                            AstUtils.YieldReturn(Label, Expression.Constant("yield")),
                            Expression.Assign(holder, Expression.Constant(Second)),
                            Value)));
            }

            public void AssertAssigned(IEnumerator<object> generator, bool rewriteAssignments, object expected) {
                First.Value = Second.Value = null;
                Assert.That(generator.MoveNext());
                Assert.That(generator.Current, Is.EqualTo("yield"));
                Assert.That(generator.MoveNext(), Is.False);
                Assert.That((rewriteAssignments ? First : Second).Value, Is.EqualTo(expected));
                Assert.That((rewriteAssignments ? Second : First).Value, Is.Null);
            }
        }

        // The lambda compiled, then interpreted.
        private static IEnumerable<T> Compile<T>(Expression<T> lambda) {
            yield return lambda.Compile();
            yield return lambda.LightCompile();
        }

        [TestCase(true)]
        [TestCase(false)]
        public void VisitChildrenPreservesRewriteAssignments(bool rewriteAssignments) {
            var test = new AssignmentAcrossYield();
            var generator = AstUtils.Generator("generator", test.Label, test.Body, typeof(IEnumerator<object>), rewriteAssignments);

            var visited = (GeneratorExpression)new Replacer(test.Value, Expression.Constant("visited", typeof(object))).Visit(generator);

            Assert.That(visited, Is.Not.SameAs(generator));
            Assert.That(visited.RewriteAssignments, Is.EqualTo(rewriteAssignments));
            foreach (var enumerator in Compile(Expression.Lambda<Func<IEnumerator<object>>>(visited))) {
                test.AssertAssigned(enumerator(), rewriteAssignments, "visited");
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void DebugTransformPreservesRewriteAssignments(bool rewriteAssignments) {
            var test = new AssignmentAcrossYield();
            // The transformed generator is debuggable only if it has a debug point. The frame doesn't record the location of the first one
            // (where it starts the generator), and loses its location at a yield that directly follows it, so there are two.
            var document = Expression.SymbolDocument("test");
            var body = Expression.Block(Expression.DebugInfo(document, 1, 1, 1, 10), Expression.DebugInfo(document, 2, 1, 2, 10), test.Body);
            var lambda = (Expression<Func<IEnumerator<object>>>)AstUtils.GeneratorLambda(
                typeof(Func<IEnumerator<object>>), test.Label, body, "generator", rewriteAssignments, []);

            var transformed = (Expression<Func<IEnumerator<object>>>)DebugContext.CreateInstance().TransformLambda(lambda);

            foreach (var enumerator in Compile(transformed)) {
                test.AssertAssigned(enumerator(), rewriteAssignments, "original");
            }
        }
    }
}
