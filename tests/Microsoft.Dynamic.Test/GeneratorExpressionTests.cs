// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

using Microsoft.Scripting.Ast;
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

        // The lambda compiled, then interpreted.
        private static IEnumerable<T> Compile<T>(Expression<T> lambda) {
            yield return lambda.Compile();
            yield return lambda.LightCompile();
        }

        [TestCase(true)]
        [TestCase(false)]
        public void VisitChildrenPreservesRewriteAssignments(bool rewriteAssignments) {
            // holder.Value = { yield null; holder = second; value }
            // The target is evaluated before the yield with rewriteAssignments (so the first box gets the value),
            // after it without (so the second box gets it).
            var first = new StrongBox<object>();
            var second = new StrongBox<object>();
            var holder = Expression.Variable(typeof(StrongBox<object>), "holder");
            var label = Expression.Label(typeof(object), "yield");
            var value = Expression.Constant("original", typeof(object));
            var body = Expression.Block(
                typeof(void),
                [holder],
                Expression.Assign(holder, Expression.Constant(first)),
                Expression.Assign(
                    Expression.Field(holder, nameof(StrongBox<object>.Value)),
                    Expression.Block(
                        AstUtils.YieldReturn(label, Expression.Constant(null)),
                        Expression.Assign(holder, Expression.Constant(second)),
                        value)));
            var generator = AstUtils.Generator("generator", label, body, typeof(IEnumerable<object>), rewriteAssignments);

            var visited = (GeneratorExpression)new Replacer(value, Expression.Constant("visited", typeof(object))).Visit(generator);

            Assert.That(visited, Is.Not.SameAs(generator));
            Assert.That(visited.RewriteAssignments, Is.EqualTo(rewriteAssignments));
            foreach (var enumerable in Compile(Expression.Lambda<Func<IEnumerable<object>>>(visited))) {
                first.Value = second.Value = null;
                Assert.That(enumerable(), Is.EqualTo(new object[] { null }));
                Assert.That((rewriteAssignments ? first : second).Value, Is.EqualTo("visited"));
                Assert.That((rewriteAssignments ? second : first).Value, Is.Null);
            }
        }
    }
}
