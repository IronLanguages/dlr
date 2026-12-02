// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System.Linq.Expressions;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Scripting.Utils;

namespace Microsoft.Scripting.Ast {
    using AstExpressions = ReadOnlyCollectionBuilder<Expression>;

    public class ExpressionCollectionBuilder<TExpression> : IEnumerable<TExpression>, ICollection<TExpression> where TExpression : notnull {
        // Like IEnumerator<T>.Current, ExpressionN is only valid when Count > N, and then it is never null (Add skips nulls).
#if DEBUG
        public TExpression Expression0 {
            get { return _count > 0 ? field : throw new InvalidOperationException("'Expression0' is not defined."); }
            private set;
        } = default!;

        public TExpression Expression1 {
            get { return _count > 1 ? field : throw new InvalidOperationException("'Expression1' is not defined."); }
            private set;
        } = default!;

        public TExpression Expression2 {
            get { return _count > 2 ? field : throw new InvalidOperationException("'Expression2' is not defined."); }
            private set;
        } = default!;

        public TExpression Expression3 {
            get { return _count > 3 ? field : throw new InvalidOperationException("'Expression3' is not defined."); }
            private set;
        } = default!;
#else
        public TExpression Expression0 { get; private set; } = default!;
        public TExpression Expression1 { get; private set; } = default!;
        public TExpression Expression2 { get; private set; } = default!;
        public TExpression Expression3 { get; private set; } = default!;
#endif

        private int _count;
        private ReadOnlyCollectionBuilder<TExpression>? _expressions;

        public int Count {
            get { return _count; }
        }

        /// <summary>
        /// If the number of items added to the builder is greater than 4 returns a read-only collection builder containing all the items.
        /// Returns <c>null</c> otherwise.
        /// </summary>
        public ReadOnlyCollectionBuilder<TExpression>? Expressions {
            get { return _expressions; }
        }

        public void Add(IEnumerable<TExpression?>? expressions) {
            if (expressions is not null) {
                foreach (var expression in expressions) {
                    Add(expression);
                }
            }
        }

        public void Add(TExpression? item) {
            if (item is null) {
                return;
            }

            switch (_count) {
                case 0: Expression0 = item; break;
                case 1: Expression1 = item; break;
                case 2: Expression2 = item; break;
                case 3: Expression3 = item; break;
                case 4:
                    _expressions = new ReadOnlyCollectionBuilder<TExpression> {
                        Expression0,
                        Expression1,
                        Expression2,
                        Expression3,
                        item
                    };
                    break;

                default:
                    Assert.NotNull(_expressions);
                    _expressions.Add(item);
                    break;
            }

            _count++;
        }

        private IEnumerator<TExpression> GetItemEnumerator() {
            if (_count > 0) {
                yield return Expression0;
            }
            if (_count > 1) {
                yield return Expression1;
            }
            if (_count > 2) {
                yield return Expression2;
            }
            if (_count > 3) {
                yield return Expression3;
            }
        }

        public IEnumerator<TExpression> GetEnumerator() {
            if (_expressions is not null) {
                return _expressions.GetEnumerator();
            }

            return GetItemEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() {
            return CollectionUtils.ToCovariant<TExpression, object>((IEnumerable<TExpression>)this).GetEnumerator();
        }

        #region ICollection<TExpression> Members

        public void Clear() {
            Expression0 = Expression1 = Expression2 = Expression3 = default(TExpression)!; // invalid until set again by Add
            _expressions = null;
            _count = 0;
        }

        public bool Contains(TExpression item) {
            return this.Any((e) => e.Equals(item));
        }

        public void CopyTo(TExpression[] array, int arrayIndex) {
            foreach (var expression in this) {
                array[arrayIndex++] = expression;
            }
        }

        public bool IsReadOnly {
            get { return false; }
        }

        public bool Remove(TExpression item) {
            throw new NotImplementedException();
        }

        #endregion
    }

    public class ExpressionCollectionBuilder : ExpressionCollectionBuilder<Expression> {
        public Expression ToMethodCall(Expression? instance, MethodInfo method) {
            switch (Count) {
                case 0: 
                    return Expression.Call(instance, method);

                case 1:
                    // we have no specialized subclass for instance method call expression with 1 arg:
                    return instance is not null ? 
                        Expression.Call(instance, method, new AstExpressions { Expression0 }) : 
                        Expression.Call(method, Expression0);

                case 2: 
                    return Expression.Call(instance, method, Expression0, Expression1);

                case 3: 
                    return Expression.Call(instance, method, Expression0, Expression1, Expression2);

                case 4:
                    // we have no specialized subclass for instance method call expression with 4 args:
                    return instance is not null ?
                        Expression.Call(instance, method, new AstExpressions { Expression0, Expression1, Expression2, Expression3 }) :
                        Expression.Call(method, Expression0, Expression1, Expression2, Expression3);

                default: 
                    return Expression.Call(instance, method, Expressions!); // Count > 4
            }
        }
    }
}