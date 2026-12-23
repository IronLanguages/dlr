using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Dynamic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Microsoft.Dynamic.Test {
    [TestFixture]
    public class InterpreterTest {
        private static void AssertSameOutcome<T>(Expression<Func<T, T>> lambda, T argument) {
            static object Run(Func<T, T> func, T argument) {
                try {
                    return func(argument);
                } catch (ArithmeticException e) {
                    return e.GetType();
                }
            }

            foreach (int threshold in new[] { 0, int.MaxValue }) {
                var interpreted = Scripting.Generation.CompilerHelpers.LightCompile(lambda, threshold);
                Assert.That(Run(interpreted, argument), Is.EqualTo(Run(lambda.Compile(), argument)), $"{lambda.Body} with {argument}");
            }
        }

        [TestCase(0)]
        [TestCase(7)]
        [TestCase(int.MaxValue)]
        public void CompoundAssignmentTest(int value) {
            var x = Expression.Parameter(typeof(int), "x");
            var three = Expression.Constant(3);

            foreach (Expression assignment in new Expression[] {
                Expression.AddAssign(x, three), Expression.AddAssignChecked(x, three),
                Expression.SubtractAssign(x, three), Expression.SubtractAssignChecked(x, three),
                Expression.MultiplyAssign(x, three), Expression.MultiplyAssignChecked(x, three),
                Expression.DivideAssign(x, three), Expression.ModuloAssign(x, three),
                Expression.AndAssign(x, three), Expression.OrAssign(x, three), Expression.ExclusiveOrAssign(x, three),
                Expression.LeftShiftAssign(x, three), Expression.RightShiftAssign(x, three),
                Expression.PreIncrementAssign(x), Expression.PreDecrementAssign(x),
                Expression.PostIncrementAssign(x), Expression.PostDecrementAssign(x),
            }) {
                // both the value of the assignment and the value of the variable afterwards
                AssertSameOutcome(Expression.Lambda<Func<int, int>>(assignment, x), value);
                AssertSameOutcome(Expression.Lambda<Func<int, int>>(Expression.Block(assignment, x), x), value);
            }
        }

        [Test]
        public void RethrowTest() {
            var ex = Expression.Variable(typeof(Exception), "ex");
            var replacement = Expression.Constant(new Exception("replacement"));
            Expression Throw(string message) => Expression.Throw(Expression.Constant(new Exception(message)), typeof(string));
            // a handler without a variable which ends with a rethrow is compiled like a fault block
            Expression RethrowEarly() => Expression.TryCatch(Throw("inner"), Expression.Catch(typeof(Exception), Expression.Block(
                Expression.IfThen(Expression.Constant(true), Expression.Rethrow()),
                Expression.Rethrow(typeof(string))
            )));

            foreach (Expression body in new Expression[] {
                // the handler assigns another exception to its variable
                Expression.TryCatch(Throw("caught"), Expression.Catch(ex, Expression.Block(
                    Expression.Assign(ex, replacement),
                    Expression.Rethrow(typeof(string))
                ))),
                RethrowEarly(),
                // within another handler
                Expression.TryCatch(Throw("outer"), Expression.Catch(ex, RethrowEarly())),
            }) {
                // the message of the rethrown exception
                var lambda = Expression.Lambda(Expression.TryCatch(body, Expression.Catch(ex, Expression.Property(ex, nameof(Exception.Message)))));
                AssertInterpretedMatchesCompiled(lambda, [[]]);
            }
        }

        public class Counter {
            public int Field;
            public int Property { get; set; }
            public static int StaticProperty { get; set; }
        }

        [Test]
        public void CompoundAssignmentTargetTest() {
            var x = Expression.Parameter(typeof(int), "x");
            var counter = Expression.Variable(typeof(Counter), "counter");
            var array = Expression.Variable(typeof(int[]), "array");
            var increment = Expression.Variable(typeof(Action), "increment");

            foreach (Expression target in new Expression[] {
                Expression.Field(counter, nameof(Counter.Field)),
                Expression.Property(counter, nameof(Counter.Property)),
                Expression.ArrayAccess(array, Expression.Constant(0)),
            }) {
                AssertSameOutcome(Expression.Lambda<Func<int, int>>(
                    Expression.Block(new[] { counter, array },
                        Expression.Assign(counter, Expression.New(typeof(Counter))),
                        Expression.Assign(array, Expression.NewArrayBounds(typeof(int), Expression.Constant(1))),
                        Expression.AddAssign(target, x),
                        Expression.PostIncrementAssign(target),
                        Expression.Add(Expression.Multiply(Expression.PreIncrementAssign(target), Expression.Constant(100)), target)
                    ), x), 5);
            }

            // a variable captured by a nested lambda
            AssertSameOutcome(Expression.Lambda<Func<int, int>>(
                Expression.Block(new[] { increment },
                    Expression.Assign(increment, Expression.Lambda<Action>(Expression.PreIncrementAssign(x))),
                    Expression.Invoke(increment),
                    Expression.Invoke(increment),
                    x
                ), x), 5);
        }

        [Test]
        public void CapturedShadowedVariableTest() {
            // a variable captured by a nested lambda after an inner block has declared it again
            var x = Expression.Variable(typeof(int), "x");
            var y = Expression.Variable(typeof(int), "y");
            var getX = Expression.Lambda<Func<int>>(x);
            Expression Shadow() => Expression.Block(new[] { x }, Expression.Assign(x, Expression.Constant(2)));

            foreach (Expression[] body in new[] {
                new Expression[] { Shadow(), Expression.Assign(x, Expression.Constant(5)), Expression.Invoke(getX) },
                // accesses right after the inner blocks
                new Expression[] { Shadow(), Expression.Assign(y, x), Shadow(), Expression.Add(Expression.Invoke(getX), y) },
                new Expression[] { Shadow(), Expression.Assign(y, x), Expression.Add(Expression.Invoke(getX), y) },
                new Expression[] { Shadow(), Shadow(), Expression.PreIncrementAssign(x), Expression.Invoke(getX) },
            }) {
                var block = Expression.Block(new[] { x, y }, new Expression[] { Expression.Assign(x, Expression.Constant(1)) }.Concat(body));
                AssertInterpretedMatchesCompiled(Expression.Lambda(block), [[]]);
            }
        }

        [Test]
        public void StaticPropertyAssignmentTest() {
            var x = Expression.Parameter(typeof(int), "x");
            var property = Expression.Property(null, typeof(Counter), nameof(Counter.StaticProperty));
            // the property keeps its value between the runs
            var reset = Expression.Assign(property, Expression.Constant(1));

            foreach (Expression assignment in new Expression[] {
                Expression.Assign(property, x),
                Expression.AddAssign(property, x),
                Expression.PostIncrementAssign(property),
            }) {
                // both the value of the assignment and the value of the property afterwards
                AssertSameOutcome(Expression.Lambda<Func<int, int>>(Expression.Block(reset, assignment), x), 5);
                AssertSameOutcome(Expression.Lambda<Func<int, int>>(Expression.Block(reset, assignment, property), x), 5);
            }
        }

        public struct Point {
            public int Field;
            public int Property { get; set; }
            private int _item;
            public int this[int index] { get => _item; set => _item = value; }
        }

        public class PointHolder {
            public Point Field;
            public static Point StaticField;
        }

        [Test]
        public void CompoundAssignmentOnValueTypeMemberTest() {
            // not supported yet: failing lets the caller fall back to compiling the lambda
            var local = Expression.Variable(typeof(Point), "point");
            var holder = Expression.Variable(typeof(PointHolder), "holder");
            var array = Expression.Variable(typeof(Point[]), "array");
            var box = Expression.Variable(typeof(object), "box");

            foreach (Expression instance in new Expression[] {
                local,
                Expression.Field(holder, nameof(PointHolder.Field)),
                Expression.Field(null, typeof(PointHolder), nameof(PointHolder.StaticField)),
                Expression.ArrayAccess(array, Expression.Constant(0)),
                Expression.Unbox(box, typeof(Point)),
            }) {
                foreach (Expression target in new Expression[] {
                    Expression.Field(instance, nameof(Point.Field)),
                    Expression.Property(instance, nameof(Point.Property)),
                    Expression.Property(instance, "Item", Expression.Constant(0)),
                }) {
                    foreach (Expression assignment in new Expression[] {
                        Expression.AddAssign(target, Expression.Constant(5)),
                        Expression.PreIncrementAssign(target),
                        Expression.PostDecrementAssign(target),
                    }) {
                        var lambda = Expression.Lambda<Action>(Expression.Block(new[] { local, holder, array, box }, assignment));

                        Assert.Throws<NotImplementedException>(() => Scripting.Generation.CompilerHelpers.LightCompile(lambda), assignment.ToString());
                    }
                }
            }
        }

        // a value type variable itself, as opposed to its members, can be assigned to
        [Test]
        public void CompoundAssignmentOfValueTypeTest() {
            var x = Expression.Parameter(typeof(decimal), "x");
            var y = Expression.Variable(typeof(decimal), "y");
            var lambda = Expression.Lambda<Func<decimal, string>>(
                Expression.Block(new[] { y },
                    Expression.Assign(y, x),
                    Expression.AddAssign(y, Expression.Constant(5m)),
                    Expression.PreIncrementAssign(y),
                    Expression.Call(
                        typeof(string).GetMethod(nameof(string.Concat), new[] { typeof(object), typeof(object) }),
                        Expression.Convert(x, typeof(object)), Expression.Convert(y, typeof(object)))
                ), x);

            Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(lambda)(1m), Is.EqualTo(lambda.Compile()(1m)));
        }

        public enum LongEnum : long { None }

        [TestCase(typeof(DayOfWeek))]
        [TestCase(typeof(LongEnum))]
        public void DefaultEnumTest(Type type) {
            var local = Expression.Variable(type, "local");

            foreach (Expression body in new Expression[] {
                Expression.Default(type),
                // uninitialized variables
                Expression.Block(new[] { local }, local),
                Expression.Block(new[] { local }, Expression.Invoke(Expression.Lambda(local))),
            }) {
                // boxed to observe the type of the value
                AssertInterpretedMatchesCompiled(Expression.Lambda(Expression.Convert(body, typeof(object))), [[]]);
            }
        }

        public class TestGc {
            static int cnt = 0;

            public static void CheckCount() {
                GC.Collect();
                GC.Collect(); // make Mono happy
                GC.WaitForPendingFinalizers();
                Assert.Zero(cnt);
            }

            public TestGc() {
                cnt += 1;
            }

            ~TestGc() {
                cnt -= 1;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TryFaultTest(bool fail) {
            var log = Expression.Parameter(typeof(List<string>), "log");
            Expression Log(string message) =>
                Expression.Call(log, typeof(List<string>).GetMethod(nameof(List<string>.Add)), Expression.Constant(message));

            var body = Expression.Block(
                Log("body"),
                Expression.Condition(Expression.Constant(fail),
                    Expression.Throw(Expression.New(typeof(InvalidOperationException)), typeof(int)),
                    Expression.Constant(1)));

            foreach (var (fault, successResult) in new (Expression, int)[] {
                (Expression.TryFault(body, Log("fault")), 1),
                (Expression.Block(typeof(int), Expression.MakeTry(typeof(void), body, null, Log("fault"), null), Expression.Constant(2)), 2),
            }) {
                var lambda = Expression.Lambda<Func<List<string>, int>>(
                    Expression.TryCatch(fault, Expression.Catch(typeof(InvalidOperationException), Expression.Block(Log("catch"), Expression.Constant(-1)))),
                    log);
                var actual = new List<string>();

                Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(lambda)(actual), Is.EqualTo(fail ? -1 : successResult));
                Assert.That(actual, Is.EqualTo(fail ? new[] { "body", "fault", "catch" } : new[] { "body" }));

#if NET
                // .NET Framework cannot compile fault blocks
                var expected = new List<string>();
                int result = lambda.Compile()(expected);

                Assert.That(result, Is.EqualTo(fail ? -1 : successResult));
                Assert.That(actual, Is.EqualTo(expected));
#endif
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void VoidTryWithValuesTest(bool fail) {
            var x = Expression.Parameter(typeof(bool), "fail");
            var body = Expression.Condition(x,
                Expression.Throw(Expression.New(typeof(InvalidOperationException)), typeof(int)),
                Expression.Constant(1));
            var catchAll = Expression.Catch(typeof(Exception), Expression.Constant(2));

            foreach (TryExpression node in new[] {
                Expression.MakeTry(typeof(void), body, null, null, new[] { catchAll }),
                Expression.MakeTry(typeof(void), body, Expression.Constant(3), null, new[] { catchAll }),
                // the body has no value but the handler has one
                Expression.MakeTry(typeof(void), Expression.Block(typeof(void), body), null, null, new[] { catchAll }),
            }) {
                // the values left behind by the try expression must not get in the way of the other operands
                var lambda = Expression.Lambda<Func<bool, int>>(
                    Expression.Add(Expression.Constant(10), Expression.Block(node, Expression.Constant(5))), x);

                Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(lambda)(fail), Is.EqualTo(lambda.Compile()(fail)));
            }
        }

        [Test]
        public void PopTest() {
            // Equal gets converted to an EqualReference instruction which does two pops and a push.
            // If pop doesn't clear the stack one of the two TestGc objects should remain alive.
            var lambda = Expression.Lambda(Expression.Block(
                Expression.Equal(Expression.New(typeof(TestGc).GetConstructor(Array.Empty<Type>())), Expression.New(typeof(TestGc).GetConstructor(Array.Empty<Type>()))),
                Expression.Call(typeof(TestGc).GetMethod(nameof(TestGc.CheckCount)))
            ));

            Scripting.Generation.CompilerHelpers.LightCompile(lambda).DynamicInvoke();
        }

        private static void AssertSameAsCompiled(LambdaExpression lambda, params object[] args) {
            object expected = lambda.Compile().DynamicInvoke(args);

            Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(lambda).DynamicInvoke(args), Is.EqualTo(expected), $"{lambda} with ({string.Join(", ", args)})");
        }

        [Test]
        public void LiftedUserDefinedOperatorTest() {
            var x = Expression.Parameter(typeof(decimal?), "x");
            var y = Expression.Parameter(typeof(decimal?), "y");
            object[] values = { null, 1m, 2m };

            foreach (object a in values) {
                foreach (Func<Expression, Expression> unary in new Func<Expression, Expression>[] {
                    Expression.Negate, Expression.UnaryPlus, Expression.Increment, Expression.Decrement
                }) {
                    AssertSameAsCompiled(Expression.Lambda(unary(x), x), a);
                }

                foreach (object b in values) {
                    foreach (ExpressionType type in new[] {
                        ExpressionType.Add, ExpressionType.Subtract, ExpressionType.Multiply, ExpressionType.Divide, ExpressionType.Modulo,
                        ExpressionType.Equal, ExpressionType.NotEqual, ExpressionType.LessThan, ExpressionType.LessThanOrEqual,
                        ExpressionType.GreaterThan, ExpressionType.GreaterThanOrEqual
                    }) {
                        AssertSameAsCompiled(Expression.Lambda(Expression.MakeBinary(type, x, y), x, y), a, b);
                    }

                    foreach (ExpressionType type in new[] { ExpressionType.Equal, ExpressionType.NotEqual, ExpressionType.LessThan }) {
                        AssertSameAsCompiled(Expression.Lambda(Expression.MakeBinary(type, x, y, liftToNull: true, method: null), x, y), a, b);
                    }
                }
            }
        }

        private static decimal NegateIn(in decimal? x) => x is null ? 42m : -x.Value;

        private static decimal? NegateInNullable(in decimal? x) => x is null ? 42m : -x.Value;

        [Test]
        public void UnaryOperatorWithNullableInParameterTest() {
            // the parameter is decimal?, so the operator isn't lifted even though IsLifted says so
            // (not compared with Expression.Compile, which throws on these trees on .NET)
            var x = Expression.Parameter(typeof(decimal?), "x");
            foreach (string name in new[] { nameof(NegateIn), nameof(NegateInNullable) }) {
                var node = Expression.Negate(x, typeof(InterpreterTest).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static));
                Assert.That(node.IsLifted, Is.True);

                var interpreted = Scripting.Generation.CompilerHelpers.LightCompile(Expression.Lambda<Func<decimal?, object>>(Expression.Convert(node, typeof(object)), x));
                Assert.That(interpreted(null), Is.EqualTo(42m), name);
                Assert.That(interpreted(1m), Is.EqualTo(-1m), name);
            }
        }

        [TestCase(typeof(int))]
        [TestCase(typeof(string))]
        [TestCase(typeof(DayOfWeek?))]
        public void ArrayLengthTest(Type elementType) {
            var array = Expression.Parameter(elementType.MakeArrayType(), "array");
            AssertInterpretedMatchesCompiled(Expression.Lambda(Expression.ArrayLength(array), array),
                [[null], [Array.CreateInstance(elementType, 0)], [Array.CreateInstance(elementType, 3)]]);
        }

        public struct MutableStruct {
            public int Field;
            public int Property { get; set; }
        }

        [Test]
        public void UnboxedValueTypePropertyAssignmentTest() {
            var obj = Expression.Parameter(typeof(object), "obj");
            var lambda = Expression.Lambda<Action<object>>(
                Expression.Assign(Expression.Property(Expression.Unbox(obj, typeof(MutableStruct)), nameof(MutableStruct.Property)), Expression.Constant(42)), obj);

            object interpretedBox = new MutableStruct();
            object compiledBox = new MutableStruct();
            Scripting.Generation.CompilerHelpers.LightCompile(lambda)(interpretedBox);
            lambda.Compile()(compiledBox);
            Assert.That(((MutableStruct)interpretedBox).Property, Is.EqualTo(((MutableStruct)compiledBox).Property));
        }

        [TestCase(42)]
        [TestCase(42L)]
        [TestCase(DayOfWeek.Monday)]
        [TestCase(null)]
        public void NullableTypeTestTest(object value) {
            var obj = Expression.Parameter(typeof(object), "obj");
            foreach (Type type in new[] { typeof(int?), typeof(long?), typeof(DayOfWeek?) }) {
                foreach (Expression test in new Expression[] { Expression.TypeIs(obj, type), Expression.TypeEqual(obj, type) }) {
                    var lambda = Expression.Lambda<Func<object, bool>>(test, obj);

                    Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(lambda)(value), Is.EqualTo(lambda.Compile()(value)), test.ToString());
                }
            }
        }

        [Test]
        public void ValueTypeFieldAssignmentTest() {
            // assigning a field of a converted (unboxed) value type updates a copy, not the boxed value
            var obj = Expression.Parameter(typeof(object), "obj");
            var lambda = Expression.Lambda<Func<object, int>>(
                Expression.Block(
                    Expression.Assign(Expression.Field(Expression.Convert(obj, typeof(MutableStruct)), nameof(MutableStruct.Field)), Expression.Constant(42)),
                    Expression.Field(Expression.Convert(obj, typeof(MutableStruct)), nameof(MutableStruct.Field))
                ),
                obj
            );

            object interpretedBox = new MutableStruct { Field = 1 };
            object compiledBox = new MutableStruct { Field = 1 };
            Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(lambda)(interpretedBox), Is.EqualTo(lambda.Compile()(compiledBox)));
            Assert.That(((MutableStruct)interpretedBox).Field, Is.EqualTo(((MutableStruct)compiledBox).Field));
        }

        private static void AssertSwitch<T>(Func<Expression, SwitchExpression> makeSwitch, params T[] values) {
            var x = Expression.Parameter(typeof(T), "x");
            var lambda = Expression.Lambda<Func<T, string>>(makeSwitch(x), x);
            var compiled = lambda.Compile();
            var interpreted = Scripting.Generation.CompilerHelpers.LightCompile(lambda);

            foreach (T value in values) {
                Assert.That(interpreted(value), Is.EqualTo(compiled(value)), $"{typeof(T)}: {value}");
            }
        }

        private static SwitchExpression MakeSwitch(Expression value, params object[] testValues) =>
            Expression.Switch(value, Expression.Constant("default"), testValues.Select(
                (test, i) => Expression.SwitchCase(Expression.Constant("case " + i), Expression.Constant(test, value.Type))
            ).ToArray());

        [Test]
        public void SwitchTest() {
            AssertSwitch(x => MakeSwitch(x, 1, 2, 1), 0, 1, 2);
            AssertSwitch(x => MakeSwitch(x, 1L, 2L), 0L, 1L, 2L);
            AssertSwitch(x => MakeSwitch(x, 'a', 'b'), 'a', 'b', 'c');
            AssertSwitch(x => MakeSwitch(x, DayOfWeek.Monday, DayOfWeek.Friday), DayOfWeek.Sunday, DayOfWeek.Friday);
            AssertSwitch(x => MakeSwitch(x, "a", null, "b"), "a", "b", "c", null);
            AssertSwitch(x => MakeSwitch(x, 1, null), new int?[] { 1, 2, null });
        }

        [Test]
        public void SwitchComparisonMethodTest() {
            var method = typeof(InterpreterTest).GetMethod(nameof(EqualsIgnoreCase));

            AssertSwitch(x => Expression.Switch(x, Expression.Constant("default"), method,
                Expression.SwitchCase(Expression.Constant("a"), Expression.Constant("a"), Expression.Constant("b"))
            ), "A", "b", "c");
        }

        public static bool EqualsIgnoreCase(string x, string y) => string.Equals(x, y, StringComparison.OrdinalIgnoreCase);

        [Test]
        public void SwitchEvaluationOrderTest() {
            // test values are evaluated in order, up to the first match
            var x = Expression.Parameter(typeof(int), "x");
            var log = Expression.Parameter(typeof(List<int>), "log");
            Expression Logged(int value) => Expression.Block(
                Expression.Call(log, typeof(List<int>).GetMethod(nameof(List<int>.Add)), Expression.Constant(value)),
                Expression.Constant(value));
            var lambda = Expression.Lambda<Action<int, List<int>>>(
                Expression.Switch(typeof(void), x, null, null,
                    Expression.SwitchCase(Expression.Constant("not a value"), Logged(1), Logged(2)),
                    Expression.SwitchCase(Expression.Empty(), Logged(3))
                ), x, log);

            for (int value = 0; value <= 3; value++) {
                var expected = new List<int>();
                var actual = new List<int>();
                lambda.Compile()(value, expected);
                Scripting.Generation.CompilerHelpers.LightCompile(lambda)(value, actual);
                Assert.That(actual, Is.EqualTo(expected));
            }
        }

        [Test]
        public void SwitchInLoopTest() {
            var i = Expression.Variable(typeof(long), "i");
            var sum = Expression.Variable(typeof(long), "sum");
            var done = Expression.Label("done");
            var lambda = Expression.Lambda<Func<long>>(
                Expression.Block(new[] { i, sum },
                    Expression.Loop(
                        Expression.Block(
                            Expression.Assign(i, Expression.Add(i, Expression.Constant(1L))),
                            Expression.Switch(typeof(void), i,
                                Expression.Assign(sum, Expression.Add(sum, i)),
                                null,
                                Expression.SwitchCase(Expression.Goto(done), Expression.Constant(100L)),
                                Expression.SwitchCase(Expression.Empty(), Expression.Constant(2L))
                            )
                        ), done),
                    sum
                ));

            foreach (int threshold in new[] { 0, int.MaxValue }) {
                Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(lambda, threshold)(), Is.EqualTo(lambda.Compile()()));
            }
        }

        [Test]
        public void LoopBodyWithoutBlockTest() {
            // the loop body reads and writes a variable of the lambda outside of any block
            var i = Expression.Variable(typeof(int), "i");
            var done = Expression.Label("done");
            var lambda = Expression.Lambda<Func<int>>(
                Expression.Block(new[] { i },
                    Expression.Loop(
                        Expression.IfThenElse(Expression.LessThan(i, Expression.Constant(100)),
                            Expression.PreIncrementAssign(i),
                            Expression.Break(done)
                        ), done),
                    i
                ));

            // with a threshold of 1, the loop is compiled synchronously at its second iteration
            foreach (int threshold in new[] { 1, int.MaxValue }) {
                Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(lambda, threshold)(), Is.EqualTo(lambda.Compile()()));
            }
        }

        [ThreadStatic]
        private static List<int?> _recordedLines;

        private static void RecordCurrentLine() {
            _recordedLines.Add(Scripting.Interpreter.InterpretedFrame.CurrentFrame.Value?.GetCurrentDebugInfo()?.StartLine);
        }

        private static Expression CallRecordCurrentLine()
            => Expression.Call(typeof(InterpreterTest).GetMethod(nameof(RecordCurrentLine), BindingFlags.NonPublic | BindingFlags.Static)!);

        private static void AssertRecordedLines(Expression<Action> lambda, IEnumerable<int?> expected) {
            // with a threshold of 1, a loop is compiled synchronously at its second iteration
            foreach (int threshold in new[] { 1, int.MaxValue }) {
                _recordedLines = new List<int?>();
                Scripting.Generation.CompilerHelpers.LightCompile(lambda, threshold)();
                Assert.That(_recordedLines, Is.EqualTo(expected), $"threshold {threshold}");
            }
        }

        private static readonly SymbolDocumentInfo _loopDocument = Expression.SymbolDocument("loop.txt");

        // { sequence point; statement; clearance }, a statement on a line of its own
        private static Expression OnLine(int line, Expression statement) => Expression.Block(
            Expression.DebugInfo(_loopDocument, line, 1, line, 20),
            statement,
            Expression.ClearDebugInfo(_loopDocument)
        );

        // loop { body; if (++i >= iterations) break; }, where the break has no sequence point
        private static Expression MakeLoop(ParameterExpression i, int iterations, params Expression[] body) {
            var done = Expression.Label("done");
            var exit = Expression.IfThen(Expression.GreaterThanOrEqual(Expression.PreIncrementAssign(i), Expression.Constant(iterations)), Expression.Break(done));
            return Expression.Loop(Expression.Block(body.Concat(new[] { exit })), done);
        }

        // { i = 0; loop { body; if (++i >= iterations) break; } }, with each statement on a line of its own, from line 1
        private static Expression<Action> MakeLoopWithSequencePoints(Expression body, int iterations) {
            var i = Expression.Variable(typeof(int), "i");
            var done = Expression.Label("done");

            return Expression.Lambda<Action>(
                Expression.Block(new[] { i },
                    OnLine(1, Expression.Assign(i, Expression.Constant(0))),
                    Expression.Loop(
                        Expression.Block(
                            OnLine(3, body),
                            OnLine(4, Expression.IfThen(Expression.GreaterThanOrEqual(Expression.PreIncrementAssign(i), Expression.Constant(iterations)), Expression.Break(done)))
                        ),
                        done
                    )
                )
            );
        }

        [Test]
        public void CurrentDebugInfoInCompiledLoopTest() {
            AssertRecordedLines(MakeLoopWithSequencePoints(CallRecordCurrentLine(), iterations: 10), Enumerable.Repeat<int?>(3, 10));
        }

        [Test]
        public void CurrentDebugInfoInCompiledLoopWithoutSequencePointsTest() {
            // the loop is the statement on line 2, and its body has no sequence points
            var i = Expression.Variable(typeof(int), "i");
            var lambda = Expression.Lambda<Action>(
                Expression.Block(new[] { i },
                    OnLine(1, Expression.Assign(i, Expression.Constant(0))),
                    OnLine(2, MakeLoop(i, 4, CallRecordCurrentLine()))
                )
            );

            AssertRecordedLines(lambda, Enumerable.Repeat<int?>(2, 4));
        }

        [Test]
        public void CurrentDebugInfoInCompiledLoopAfterAnotherLoopTest() {
            // the second loop has no sequence points, so it must not report the last one that the first loop passed
            var i = Expression.Variable(typeof(int), "i");
            var lambda = Expression.Lambda<Action>(
                Expression.Block(new[] { i },
                    OnLine(1, Expression.Assign(i, Expression.Constant(0))),
                    MakeLoop(i, 4, OnLine(2, CallRecordCurrentLine())),
                    OnLine(3, Expression.Assign(i, Expression.Constant(0))),
                    OnLine(4, MakeLoop(i, 4, CallRecordCurrentLine()))
                )
            );

            AssertRecordedLines(lambda, Enumerable.Repeat<int?>(2, 4).Concat(Enumerable.Repeat<int?>(4, 4)));
        }

        [Test]
        public void CurrentDebugInfoOfConsecutiveStatementsTest() {
            // A statement whose first instruction is running has its sequence point at the index of the clearance of the statement
            // before it. The interpreter runs into this when the call is the first instruction, and a compiled loop always does.
            // The empty statement on line 6 has no instructions, so its sequence point and clearance also have the index of line 7.
            var i = Expression.Variable(typeof(int), "i");
            var lambda = Expression.Lambda<Action>(
                Expression.Block(new[] { i },
                    OnLine(1, Expression.Assign(i, Expression.Constant(0))),
                    MakeLoop(i, 3, Enumerable.Range(2, 10).Select(line => OnLine(line, line == 6 ? Expression.Empty() : CallRecordCurrentLine())).ToArray())
                )
            );

            var lines = Enumerable.Range(2, 10).Where(line => line != 6);
            AssertRecordedLines(lambda, Enumerable.Repeat(lines, 3).SelectMany(l => l).Select(line => (int?)line));
        }

        [Test]
        public void StackTraceOfExceptionFromCompiledLoopTest() {
            // the statement at line 3 throws at the fifth iteration, when the loop is compiled with a threshold of 1
            var throwing = MakeLoopWithSequencePoints(
                Expression.Condition(
                    Expression.Call(typeof(InterpreterTest).GetMethod(nameof(CountDown), BindingFlags.NonPublic | BindingFlags.Static)!),
                    Expression.Throw(Expression.New(typeof(InvalidOperationException))),
                    Expression.Empty()
                ),
                iterations: int.MaxValue
            );

            foreach (int threshold in new[] { 1, int.MaxValue }) {
                _countDown = 5;
                var e = Assert.Throws<InvalidOperationException>(() => Scripting.Generation.CompilerHelpers.LightCompile(throwing, threshold)());
                var trace = Scripting.Interpreter.InterpretedFrame.GetExceptionStackTrace(e!);
                Assert.That(trace, Is.Not.Null.And.Not.Empty, $"threshold {threshold}");
                Assert.That(trace![0].DebugInfo?.StartLine, Is.EqualTo(3), $"threshold {threshold}");
            }
        }

        [ThreadStatic]
        private static int _countDown;

        private static bool CountDown() => --_countDown == 0;

        [Test]
        public void LoopInDuplicatedSubtreeTest() {
            // The light exception rewriter compiles a catch handler twice, so a loop and its labels can occur in two places
            // whose locals have different indices. A compiled loop must jump to the labels of its own copy.
            var flag = Expression.Parameter(typeof(bool), "flag");
            var pad = Expression.Variable(typeof(string), "pad");
            var i = Expression.Variable(typeof(int), "i");
            var sum = Expression.Variable(typeof(int), "sum");
            var done = Expression.Label("done");
            var next = Expression.Label("next");
            var loop = Expression.Loop(
                Expression.Block(
                    Expression.IfThen(Expression.Equal(i, Expression.Constant(100)), Expression.Break(done)),
                    Expression.PreIncrementAssign(i),
                    Expression.IfThen(Expression.Equal(Expression.Modulo(i, Expression.Constant(2)), Expression.Constant(0)), Expression.Continue(next)),
                    Expression.AddAssign(sum, i)
                ), done, next);
            var lambda = Expression.Lambda<Func<bool, int>>(
                Expression.Condition(flag,
                    Expression.Block(new[] { pad, i, sum }, Expression.Assign(pad, Expression.Constant("pad")), loop, sum),
                    Expression.Block(new[] { i, sum }, loop, sum)
                ), flag);

            // with a threshold of 1, the loop is compiled synchronously at its second iteration
            foreach (int threshold in new[] { 1, int.MaxValue }) {
                foreach (bool value in new[] { true, false }) {
                    Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(lambda, threshold)(value), Is.EqualTo(lambda.Compile()(value)), $"threshold {threshold}, flag {value}");
                }
            }
        }

        [Test]
        public void LoopContainingDuplicatedSubtreeTest() {
            // both copies of an inner loop are in the outer loop, so the outer loop sees the two labels of the inner break
            var flag = Expression.Parameter(typeof(bool), "flag");
            var i = Expression.Variable(typeof(int), "i");
            var j = Expression.Variable(typeof(int), "j");
            var sum = Expression.Variable(typeof(int), "sum");
            var innerDone = Expression.Label("innerDone");
            var outerDone = Expression.Label("outerDone");
            var inner = Expression.Loop(
                Expression.Block(
                    Expression.IfThen(Expression.Equal(j, Expression.Constant(3)), Expression.Break(innerDone)),
                    Expression.PreIncrementAssign(j),
                    Expression.PreIncrementAssign(sum)
                ), innerDone);
            var outer = Expression.Loop(
                Expression.Block(
                    Expression.IfThen(Expression.Equal(i, Expression.Constant(50)), Expression.Break(outerDone)),
                    Expression.PreIncrementAssign(i),
                    Expression.Assign(j, Expression.Constant(0)),
                    Expression.IfThenElse(flag, inner, inner)
                ), outerDone);
            var lambda = Expression.Lambda<Func<bool, int>>(Expression.Block(new[] { i, j, sum }, outer, sum), flag);

            foreach (int threshold in new[] { 1, int.MaxValue }) {
                foreach (bool value in new[] { true, false }) {
                    Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(lambda, threshold)(value), Is.EqualTo(lambda.Compile()(value)), $"threshold {threshold}, flag {value}");
                }
            }
        }

        private static void ThrowInvalidOperation() => throw new InvalidOperationException();

        [Test]
        public void LoopInLightExceptionHandlerTest() {
            // The light exception rewriter compiles the handler twice: as the catch block, which handles the exception thrown
            // by a method, and after the try block, which handles a light exception (the rewritten throw expression).
            foreach (Expression thrower in new Expression[] {
                Expression.Call(typeof(InterpreterTest).GetMethod(nameof(ThrowInvalidOperation), BindingFlags.NonPublic | BindingFlags.Static)!),
                Expression.Throw(Expression.New(typeof(InvalidOperationException))),
            }) {
                var i = Expression.Variable(typeof(int), "i");
                var sum = Expression.Variable(typeof(int), "sum");
                var done = Expression.Label("done");
                var next = Expression.Label("next");
                var loop = Expression.Loop(
                    Expression.Block(
                        Expression.IfThen(Expression.Equal(i, Expression.Constant(100)), Expression.Break(done)),
                        Expression.PreIncrementAssign(i),
                        Expression.IfThen(Expression.Equal(Expression.Modulo(i, Expression.Constant(2)), Expression.Constant(0)), Expression.Continue(next)),
                        Expression.AddAssign(sum, i)
                    ), done, next);
                var body = Expression.Block(new[] { sum },
                    Expression.TryCatch(
                        Expression.Block(thrower, Expression.Empty()),
                        Expression.Catch(typeof(InvalidOperationException), Expression.Block(new[] { i }, loop))
                    ),
                    Expression.Convert(sum, typeof(object)));
                var lambda = (LambdaExpression)Scripting.Runtime.LightExceptions.Rewrite(Expression.Lambda<Func<object>>(body));

                foreach (int threshold in new[] { 1, int.MaxValue }) {
                    Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(lambda, threshold).DynamicInvoke(), Is.EqualTo(2500), $"{thrower.NodeType}, threshold {threshold}");
                }
            }
        }

        [Test]
        public void UnboxingKeepsTheBoxTest() {
            // IronPython relies on this, e.g. to advance an enumerator which is a value type
            var obj = Expression.Parameter(typeof(object), "obj");
            foreach (Expression conversion in new Expression[] { Expression.Convert(obj, typeof(MutableStruct)), Expression.Unbox(obj, typeof(MutableStruct)) }) {
                var lambda = Expression.Lambda<Func<object, object>>(Expression.Convert(conversion, typeof(object)), obj);
                object box = new MutableStruct();

                var interpreted = Scripting.Generation.CompilerHelpers.LightCompile(lambda, int.MaxValue);

                Assert.That(interpreted(box), Is.SameAs(box));
            }
        }

        [Test]
        public void ConvertTest() {
            Type[] types = { typeof(int), typeof(long), typeof(byte), typeof(double), typeof(bool), typeof(int?), typeof(long?), typeof(bool?), typeof(DayOfWeek), typeof(DayOfWeek?),
                             typeof(TestEnum), typeof(object), typeof(string), typeof(IComparable), typeof(IDisposable), typeof(ValueType), typeof(Enum) };
            object[] samples = { null, 0, 1, -1, 300, int.MaxValue, 1L, long.MinValue, (byte)200, 2.5, true, false, DayOfWeek.Friday, TestEnum.B, "s", new object() };

            foreach (Type from in types) {
                foreach (Type to in types) {
                    var x = Expression.Parameter(from, "x");
                    object[][] argSets = samples
                        .Where(v => v is null
                            ? !from.IsValueType || Nullable.GetUnderlyingType(from) is not null
                            : (Nullable.GetUnderlyingType(from) ?? from).IsInstanceOfType(v))
                        .Select(v => new[] { v })
                        .ToArray();

                    var conversions = new List<Func<Expression>> { () => Expression.Convert(x, to), () => Expression.ConvertChecked(x, to) };
                    if (from == typeof(object)) {
                        conversions.Add(() => Expression.Unbox(x, to));
                    }

                    foreach (Func<Expression> conversion in conversions) {
                        Expression body;
                        try {
                            body = conversion();
                        } catch (Exception e) when (e is InvalidOperationException or ArgumentException) {
                            continue; // conversion not defined for these types
                        }

                        // box the result to observe its runtime type
                        AssertInterpretedMatchesCompiled(Expression.Lambda(Expression.Convert(body, typeof(object)), x), argSets);
                    }
                }
            }
        }

        [Test]
        public void UnboxedValueTypeFieldAssignmentTest() {
            // assigning a field through Unbox updates the boxed value
            var obj = Expression.Parameter(typeof(object), "obj");
            var lambda = Expression.Lambda<Action<object>>(
                Expression.Assign(Expression.Field(Expression.Unbox(obj, typeof(MutableStruct)), nameof(MutableStruct.Field)), Expression.Constant(42)),
                obj
            );

            object interpretedBox = new MutableStruct { Field = 1 };
            object compiledBox = new MutableStruct { Field = 1 };
            Scripting.Generation.CompilerHelpers.LightCompile(lambda)(interpretedBox);
            lambda.Compile()(compiledBox);
            Assert.That(((MutableStruct)interpretedBox).Field, Is.EqualTo(((MutableStruct)compiledBox).Field));
        }

        [Test]
        public void IndexAssignmentValueTest() {
            // the value of an index assignment is the assigned value
            var array = Expression.Parameter(typeof(int[]), "array");
            var arrayLambda = Expression.Lambda<Func<int[], int>>(
                Expression.Assign(Expression.ArrayAccess(array, Expression.Constant(1)), Expression.Constant(42)),
                array
            );

            var interpretedArray = new int[3];
            var compiledArray = new int[3];
            Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(arrayLambda)(interpretedArray), Is.EqualTo(arrayLambda.Compile()(compiledArray)));
            Assert.That(interpretedArray, Is.EqualTo(compiledArray));

            var list = Expression.Parameter(typeof(List<int>), "list");
            var listLambda = Expression.Lambda<Func<List<int>, int>>(
                Expression.Assign(Expression.Property(list, "Item", Expression.Constant(1)), Expression.Constant(42)),
                list
            );

            var interpretedList = new List<int> { 0, 0, 0 };
            var compiledList = new List<int> { 0, 0, 0 };
            Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(listLambda)(interpretedList), Is.EqualTo(listLambda.Compile()(compiledList)));
            Assert.That(interpretedList, Is.EqualTo(compiledList));
        }

        public interface IReceiver {
            int Implemented();
        }

        public abstract class ReceiverBase {
            public abstract int Overridden();
        }

        public class Receiver : ReceiverBase, IReceiver {
            public int Field;
            public int Property { get; set; }
            public int this[int index] { get => index; set { } }
            public void Nothing() { }
            public int One() => 1;
            public void Ignore(int value) { }
            public int Implemented() => 1;
            public sealed override int Overridden() => 1;
            public virtual int Virtual() => 1;
            public virtual int Generic<T>() => 1;
            public int Last(int a, int b, int c, int d, int e, int f, int g, int h, int i, int j, int k, int l, int m, int n, int o, int p, int q) => q;
        }

        [Test]
        public void NullReceiverTest() {
            var receiver = Expression.Parameter(typeof(Receiver), "receiver");
            var value = Expression.Constant(1);

            foreach (Expression body in new Expression[] {
                Expression.Field(receiver, nameof(Receiver.Field)),
                Expression.Assign(Expression.Field(receiver, nameof(Receiver.Field)), value),
                Expression.Property(receiver, nameof(Receiver.Property)),
                Expression.Assign(Expression.Property(receiver, nameof(Receiver.Property)), value),
                Expression.Property(receiver, "Item", value),
                Expression.Assign(Expression.Property(receiver, "Item", value), value),
                // methods which don't access the instance
                Expression.Call(receiver, nameof(Receiver.Nothing), null),
                Expression.Call(receiver, nameof(Receiver.One), null),
                // virtual methods, including those which can't be overridden further
                Expression.Call(receiver, nameof(Receiver.Virtual), null),
                Expression.Call(receiver, nameof(Receiver.Overridden), null),
                Expression.Call(receiver, nameof(Receiver.Implemented), null),
                Expression.Call(receiver, typeof(ReceiverBase).GetMethod(nameof(ReceiverBase.Overridden))),
                Expression.Call(receiver, typeof(IReceiver).GetMethod(nameof(IReceiver.Implemented))),
                Expression.Call(receiver, nameof(Receiver.Generic), new[] { typeof(int) }),
                // too many arguments for a delegate, so invoked through reflection
                Expression.Call(receiver, typeof(Receiver).GetMethod(nameof(Receiver.Last)), Enumerable.Repeat(value, 17)),
            }) {
                AssertInterpretedMatchesCompiled(Expression.Lambda(body, receiver), [[null], [new Receiver()]]);
            }
        }

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        public void NullArrayAccessorTest(int rank) {
            // arrays of a higher rank are accessed through reflection
            var type = rank == 1 ? typeof(int).MakeArrayType() : typeof(int).MakeArrayType(rank);
            var array = Expression.Parameter(type, "array");
            var indices = Enumerable.Repeat(Expression.Constant(0), rank).ToArray();
            var arguments = indices.Concat(new[] { Expression.Constant(1) }).ToArray();

            if (rank > 1) {
                AssertInterpretedMatchesCompiled(Expression.Lambda(Expression.Call(array, type.GetMethod("Get"), indices), array), [[null]]);
                AssertInterpretedMatchesCompiled(Expression.Lambda(Expression.Call(array, type.GetMethod("Set"), arguments), array), [[null]]);
            }
            AssertInterpretedMatchesCompiled(Expression.Lambda(Expression.ArrayAccess(array, indices), array), [[null]]);
        }

        [Test]
        public void NullReceiverArgumentEvaluationTest() {
            // the arguments are evaluated before the null instance is detected
            var receiver = Expression.Parameter(typeof(Receiver), "receiver");
            var log = Expression.Parameter(typeof(int[]), "log");
            var lambda = Expression.Lambda<Action<Receiver, int[]>>(
                Expression.Call(receiver, nameof(Receiver.Ignore), null, Expression.Assign(Expression.ArrayAccess(log, Expression.Constant(0)), Expression.Constant(1))),
                receiver, log
            );

            var evaluated = new int[1];
            var interpreted = Scripting.Generation.CompilerHelpers.LightCompile(lambda, int.MaxValue);
            Assert.Throws<NullReferenceException>(() => interpreted(null, evaluated));
            Assert.That(evaluated[0], Is.EqualTo(1));
        }

        public struct Named {
            public override string ToString() => "named";
        }

        [TestCase(typeof(int), 42)]
        [TestCase(typeof(DayOfWeek), DayOfWeek.Friday)]
        [TestCase(typeof(Named), null)]
        public void ObjectMethodOnNullableTest(Type type, object value) {
            var x = Expression.Parameter(typeof(Nullable<>).MakeGenericType(type), "x");
            var other = Expression.Parameter(typeof(object), "other");
            value ??= Activator.CreateInstance(type);

            foreach (Type declaringType in new[] { typeof(object), typeof(ValueType) }) {
                foreach (Expression call in new Expression[] {
                    Expression.Call(x, declaringType.GetMethod(nameof(ToString), Type.EmptyTypes)),
                    Expression.Call(x, declaringType.GetMethod(nameof(GetHashCode), Type.EmptyTypes)),
                    Expression.Call(x, declaringType.GetMethod(nameof(Equals), new[] { typeof(object) }), other),
                    Expression.Call(x, typeof(object).GetMethod(nameof(GetType))),
                }) {
                    var lambda = Expression.Lambda(Expression.Convert(call, typeof(object)), x, other);
                    AssertInterpretedMatchesCompiled(lambda, Pairs([null, value], [null, value, "other"]));

                    // within a nested lambda, which captures the variables of the outer lambda
                    var nested = Expression.Lambda(Expression.Invoke(Expression.Lambda<Func<object>>(Expression.Convert(call, typeof(object)))), x, other);
                    AssertInterpretedMatchesCompiled(nested, Pairs([null, value], [null, value, "other"]));
                }
            }
        }

        [Test]
        public void DefaultEnumHasValueTest() {
            var x = Expression.Convert(Expression.Default(typeof(DayOfWeek)), typeof(DayOfWeek?));
            AssertInterpretedMatchesCompiled(Expression.Lambda(Expression.Property(x, "HasValue")), [[]]);
        }

        [TestCase(typeof(int), 42)]
        [TestCase(typeof(bool), false)]
        [TestCase(typeof(DayOfWeek), DayOfWeek.Friday)]
        public void NullableMemberTest(Type type, object value) {
            var x = Expression.Parameter(typeof(Nullable<>).MakeGenericType(type), "x");

            foreach (string member in new[] { "HasValue", "Value" }) {
                var body = Expression.Convert(Expression.Property(x, member), typeof(object));
                AssertInterpretedMatchesCompiled(Expression.Lambda(body, x), [[null], [value]]);
            }
        }

        [TestCase(typeof(sbyte))]
        [TestCase(typeof(byte))]
        [TestCase(typeof(short))]
        [TestCase(typeof(ushort))]
        [TestCase(typeof(int))]
        [TestCase(typeof(uint))]
        [TestCase(typeof(long))]
        [TestCase(typeof(ulong))]
        [TestCase(typeof(byte?))]
        [TestCase(typeof(int?))]
        [TestCase(typeof(long?))]
        [TestCase(typeof(ulong?))]
        public void NewArrayBoundsTest(Type boundType) {
            // the bounds can be of any integer type, nullable or not
            Type underlyingType = Nullable.GetUnderlyingType(boundType) ?? boundType;
            var argSets = new List<object[]>();
            foreach (long value in new[] { 0, 3, -1, int.MaxValue + 1L }) {
                try {
                    argSets.Add([Convert.ChangeType(value, underlyingType)]);
                } catch (OverflowException) { }
            }
            if (underlyingType != boundType) {
                argSets.Add([null]);
            }

            var bound = Expression.Parameter(boundType, "bound");
            foreach (int rank in new[] { 1, 2 }) {
                var newArray = Expression.NewArrayBounds(typeof(int), Enumerable.Repeat<Expression>(bound, rank));
                AssertInterpretedMatchesCompiled(Expression.Lambda(Expression.Property(newArray, nameof(Array.Length)), bound), argSets);
            }
        }

        // From dotnet/runtime's BinaryOperationTests.BinaryCallSiteBinder_DynamicExpression (System.Linq.Expressions tests)
        [Test]
        public void DynamicExpressionTest() {
            var expression = Expression.Dynamic(new AddInt32Binder(), typeof(object), Expression.Constant(40, typeof(object)), Expression.Constant(2, typeof(object)));
            AssertInterpretedMatchesCompiled(Expression.Lambda(expression), [[]]);
        }

        private class AddInt32Binder : BinaryOperationBinder {
            public AddInt32Binder() : base(ExpressionType.Add) { }

            public override DynamicMetaObject FallbackBinaryOperation(DynamicMetaObject target, DynamicMetaObject arg, DynamicMetaObject errorSuggestion) {
                return new DynamicMetaObject(
                    Expression.Convert(Expression.Add(Expression.Convert(target.Expression, typeof(int)), Expression.Convert(arg.Expression, typeof(int))), typeof(object)),
                    BindingRestrictions.GetTypeRestriction(target.Expression, typeof(int)).Merge(BindingRestrictions.GetTypeRestriction(arg.Expression, typeof(int))));
            }
        }

        private static readonly Type[] PrimitiveTypes = {
            typeof(bool), typeof(char), typeof(sbyte), typeof(byte), typeof(short), typeof(ushort),
            typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double),
        };

        private static object[] SampleValues(Type type) {
            if (type == typeof(bool)) return [false, true];
            if (type == typeof(char)) return ['\0', 'a', 'b', char.MaxValue];
            if (type == typeof(float)) return [0f, 1f, 2.5f, -7f, float.MaxValue, float.NaN];
            if (type == typeof(double)) return [0d, 1d, 2.5d, -7d, double.MaxValue, double.NaN];

            var values = new List<object> {
                type.GetField("MinValue").GetValue(null),
                type.GetField("MaxValue").GetValue(null),
            };
            foreach (var value in new[] { 0, 1, 2, 7, -1, -3 }) {
                try {
                    values.Add(Convert.ChangeType(value, type));
                } catch (OverflowException) { }
            }
            return values.ToArray();
        }

        private static object InvokeOrException(Delegate d, object[] args) {
            try {
                return d.DynamicInvoke(args);
            } catch (TargetInvocationException ex) {
                return ex.InnerException.GetType();
            } catch (ArithmeticException ex) {
                // Mono doesn't wrap arithmetic exceptions thrown by dynamic methods
                return ex.GetType();
            }
        }

        private static void AssertInterpretedMatchesCompiled(LambdaExpression lambda, IEnumerable<object[]> argSets) {
            // never switch to the compiled lambda
            var interpreted = Scripting.Generation.CompilerHelpers.LightCompile(lambda, int.MaxValue);
            var compiled = lambda.Compile();

            foreach (var args in argSets) {
                var expected = InvokeOrException(compiled, args);
                var actual = InvokeOrException(interpreted, args);
                Assert.That(Equals(actual, expected), Is.True, $"{lambda.Body}({string.Join(", ", Array.ConvertAll(args, a => a ?? "null"))}): expected {expected ?? "null"} but was {actual ?? "null"}");
            }
        }

        private static IEnumerable<object[]> Pairs(object[] left, object[] right) {
            foreach (var l in left) {
                foreach (var r in right) {
                    yield return [l, r];
                }
            }
        }

        [Test]
        public void BinaryOperatorTest([Values(
            ExpressionType.Add, ExpressionType.AddChecked, ExpressionType.Subtract, ExpressionType.SubtractChecked,
            ExpressionType.Multiply, ExpressionType.MultiplyChecked, ExpressionType.Divide, ExpressionType.Modulo,
            ExpressionType.And, ExpressionType.Or, ExpressionType.ExclusiveOr,
            ExpressionType.Equal, ExpressionType.NotEqual,
            ExpressionType.LessThan, ExpressionType.LessThanOrEqual, ExpressionType.GreaterThan, ExpressionType.GreaterThanOrEqual
        )] ExpressionType nodeType, [Values] bool nullable) {
            int tested = 0;
            foreach (var type in PrimitiveTypes) {
                var paramType = nullable ? typeof(Nullable<>).MakeGenericType(type) : type;
                var x = Expression.Parameter(paramType, "x");
                var y = Expression.Parameter(paramType, "y");
                object[] values = nullable ? [null, .. SampleValues(type)] : SampleValues(type);

                BinaryExpression body;
                try {
                    body = Expression.MakeBinary(nodeType, x, y);
                } catch (InvalidOperationException) {
                    continue; // operator not defined for this type
                }

                AssertInterpretedMatchesCompiled(Expression.Lambda(body, x, y), Pairs(values, values));
                if (nullable && body.Type == typeof(bool)) {
                    // comparisons lifted to null
                    AssertInterpretedMatchesCompiled(Expression.Lambda(Expression.MakeBinary(nodeType, x, y, liftToNull: true, method: null), x, y), Pairs(values, values));
                }
                tested++;
            }
            Assert.That(tested, Is.GreaterThan(0));
        }

        public enum TestEnum : ushort { A, B }

        [Test]
        public void NullableEnumEqualityTest([Values(ExpressionType.Equal, ExpressionType.NotEqual)] ExpressionType nodeType, [Values] bool liftToNull) {
            var x = Expression.Parameter(typeof(TestEnum?), "x");
            var y = Expression.Parameter(typeof(TestEnum?), "y");
            object[] values = [null, TestEnum.A, TestEnum.B];

            AssertInterpretedMatchesCompiled(Expression.Lambda(Expression.MakeBinary(nodeType, x, y, liftToNull, null), x, y), Pairs(values, values));
        }

        [Test]
        public void NullComparisonTest() {
            var x = Expression.Parameter(typeof(int?), "x");
            object[][] argSets = [[null], [1]];

            AssertInterpretedMatchesCompiled(Expression.Lambda(Expression.Equal(x, Expression.Constant(null)), x), argSets);
            AssertInterpretedMatchesCompiled(Expression.Lambda(Expression.NotEqual(Expression.Constant(null), x), x), argSets);
        }

        [Test]
        public void ShiftTest([Values(ExpressionType.LeftShift, ExpressionType.RightShift)] ExpressionType nodeType, [Values] bool nullable) {
            int tested = 0;
            object[] shifts = [0, 1, 7, 31, 32, 63, 65, -1];
            foreach (var type in PrimitiveTypes) {
                var x = Expression.Parameter(nullable ? typeof(Nullable<>).MakeGenericType(type) : type, "x");
                var y = Expression.Parameter(nullable ? typeof(int?) : typeof(int), "y");

                BinaryExpression body;
                try {
                    body = Expression.MakeBinary(nodeType, x, y);
                } catch (InvalidOperationException) {
                    continue; // operator not defined for this type
                }

                var values = SampleValues(type);
                AssertInterpretedMatchesCompiled(Expression.Lambda(body, x, y), nullable ? Pairs([null, .. values], [null, .. shifts]) : Pairs(values, shifts));
                tested++;
            }
            Assert.That(tested, Is.GreaterThan(0));
        }

        [Test]
        public void UnaryOperatorTest([Values(
            ExpressionType.Negate, ExpressionType.NegateChecked, ExpressionType.Not, ExpressionType.OnesComplement,
            ExpressionType.Increment, ExpressionType.Decrement, ExpressionType.UnaryPlus,
            ExpressionType.IsTrue, ExpressionType.IsFalse
        )] ExpressionType nodeType, [Values] bool nullable) {
            int tested = 0;
            foreach (var type in PrimitiveTypes) {
                var x = Expression.Parameter(nullable ? typeof(Nullable<>).MakeGenericType(type) : type, "x");

                UnaryExpression body;
                try {
                    body = Expression.MakeUnary(nodeType, x, null);
                } catch (InvalidOperationException) {
                    continue; // operator not defined for this type
                }

                object[] values = nullable ? [null, .. SampleValues(type)] : SampleValues(type);
                AssertInterpretedMatchesCompiled(Expression.Lambda(body, x), values.Select(v => new[] { v }));
                tested++;
            }
            Assert.That(tested, Is.GreaterThan(0));
        }

        private static void AssertCoalesce<TLeft, TRight, TResult>(TLeft left, TRight right) {
            var x = Expression.Parameter(typeof(TLeft), "x");
            var y = Expression.Parameter(typeof(TRight), "y");
            var lambda = Expression.Lambda<Func<TLeft, TRight, TResult>>(Expression.Coalesce(x, y), x, y);

            Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(lambda)(left, right), Is.EqualTo(lambda.Compile()(left, right)));
        }

        [Test]
        public void NullableCoalesceTest() {
            AssertCoalesce<int?, int, int>(1, 2);
            AssertCoalesce<int?, int, int>(null, 2);
            AssertCoalesce<int?, int?, int?>(1, null);
            AssertCoalesce<int?, int?, int?>(null, null);
            AssertCoalesce<int?, long, long>(1, 2);
            AssertCoalesce<int?, long, long>(null, 2);
            AssertCoalesce<int?, long?, long?>(1, 2);
            AssertCoalesce<int?, long?, long?>(null, 2);
            AssertCoalesce<long?, int, long>(1, 2);
            AssertCoalesce<long?, int, long>(null, 2);
            AssertCoalesce<long?, int?, long?>(1, 2);
            AssertCoalesce<long?, int?, long?>(null, 2);
            AssertCoalesce<long?, int?, long?>(null, null);
            AssertCoalesce<double?, int, double>(null, 2);
            AssertCoalesce<int?, double, double>(1, 2.5);
            AssertCoalesce<int?, object, object>(1, "a");
            AssertCoalesce<int?, object, object>(null, "a");
            AssertCoalesce<bool?, bool, bool>(false, true);
            AssertCoalesce<DayOfWeek?, DayOfWeek, DayOfWeek>(DayOfWeek.Monday, DayOfWeek.Friday);
        }

        private static void AssertCoalesce<TLeft, TRight, TResult>(TLeft left, TRight right, TResult expected) {
            var x = Expression.Parameter(typeof(TLeft), "x");
            var y = Expression.Parameter(typeof(TRight), "y");
            var lambda = Expression.Lambda<Func<TLeft, TRight, TResult>>(Expression.Coalesce(x, y), x, y);

            Assert.That(Scripting.Generation.CompilerHelpers.LightCompile(lambda)(left, right), Is.EqualTo(expected));
#if NET
            // .NET Framework cannot compile conversions to decimal in coalescing
            Assert.That(lambda.Compile()(left, right), Is.EqualTo(expected));
#endif
        }

        [Test]
        public void DecimalCoalesceTest() {
            AssertCoalesce<int?, decimal, decimal>(1, 2m, 1m);
            AssertCoalesce<int?, decimal, decimal>(null, 2m, 2m);
            AssertCoalesce<int?, decimal?, decimal?>(1, 2m, 1m);
            AssertCoalesce<decimal?, int, decimal>(3m, 2, 3m);
            AssertCoalesce<decimal?, int, decimal>(null, 2, 2m);
            AssertCoalesce<decimal?, int?, decimal?>(null, 2, 2m);
            AssertCoalesce<decimal?, int?, decimal?>(null, null, null);
            AssertCoalesce<decimal?, long, decimal>(null, long.MinValue, long.MinValue);
            AssertCoalesce<decimal?, ulong, decimal>(null, ulong.MaxValue, ulong.MaxValue);
            AssertCoalesce<decimal?, char, decimal>(null, 'A', 65m);
            AssertCoalesce<DayOfWeek?, decimal, decimal>(DayOfWeek.Friday, 2m, 5m);
        }

        [Test]
        public void NestedNullableCoalesceTest() {
            // a try block saves the stack depth, so the depth after a coalescing has to be tracked correctly
            var x = Expression.Parameter(typeof(int?), "x");
            var coalesce = Expression.Coalesce(x, Expression.Constant(2L));
            var lambda = Expression.Lambda<Func<int?, long>>(
                Expression.Add(
                    Expression.Add(Expression.Constant(100L), coalesce),
                    Expression.TryCatch(
                        Expression.Throw(Expression.New(typeof(InvalidOperationException)), typeof(long)),
                        Expression.Catch(typeof(InvalidOperationException), coalesce)
                    )
                ),
                x
            );

            var interpreted = Scripting.Generation.CompilerHelpers.LightCompile(lambda);
            Assert.That(interpreted(1), Is.EqualTo(102L));
            Assert.That(interpreted(null), Is.EqualTo(104L));
        }

        public static void AddTen(ref int value) => value += 10;

        [Test]
        public void NestedLambdaWhichHasToBeCompiledTest() {
            // arguments passed by reference and methods of value types can't be interpreted
            var i = Expression.Variable(typeof(int), "i");
            var date = Expression.Variable(typeof(DateTime), "date");
            var addTen = Expression.Call(typeof(InterpreterTest).GetMethod(nameof(AddTen)), i);
            var parse = Expression.Call(typeof(int), nameof(int.TryParse), null, Expression.Constant("7"), i);
            var nextYear = Expression.Call(date, nameof(DateTime.AddYears), null, Expression.Constant(1));
            var local = Expression.Lambda<Func<int>>(Expression.Block(new[] { i }, addTen, i));

            // An enclosing lambda is only compiled when the nested lambda uses its variables
            // (or those of a lambda which encloses it), otherwise the nested lambda is compiled on its own.
            foreach ((Expression body, bool interpreted) in new (Expression, bool)[] {
                (Expression.Invoke(local), true),
                // two levels down
                (Expression.Invoke(Expression.Lambda<Func<int>>(Expression.Invoke(local))), true),
                // variables of the outer lambda
                (Expression.Block(new[] { i }, Expression.Invoke(Expression.Lambda<Action>(addTen)), i), false),
                (Expression.Block(new[] { i }, Expression.Invoke(Expression.Lambda<Func<bool>>(parse)), i), false),
                (Expression.Block(new[] { date }, Expression.Property(Expression.Invoke(Expression.Lambda<Func<DateTime>>(nextYear)), nameof(DateTime.Year))), false),
                // a variable of the outer lambda used through an intermediate lambda: they are all compiled
                (Expression.Block(new[] { i }, Expression.Invoke(Expression.Lambda<Action>(Expression.Invoke(Expression.Lambda<Action>(addTen)))), i), false),
                // a variable of the intermediate lambda: only the intermediate lambda is compiled
                (Expression.Invoke(Expression.Lambda<Func<int>>(Expression.Block(new[] { i }, Expression.Invoke(Expression.Lambda<Action>(addTen)), i))), true),
            }) {
                var lambda = Expression.Lambda(body);
                AssertInterpretedMatchesCompiled(lambda, [[]]);

                var interpretedDelegate = Scripting.Generation.CompilerHelpers.LightCompile(lambda, int.MaxValue);
                Assert.That(interpretedDelegate.Target is Scripting.Interpreter.LightLambda, Is.EqualTo(interpreted), body.ToString());
            }

            // the intermediate lambda of the last case is compiled
            var intermediate = Expression.Lambda<Func<int>>(Expression.Block(new[] { i }, Expression.Invoke(Expression.Lambda<Action>(addTen)), i));
            var outer = Expression.Lambda<Func<Func<int>>>(intermediate);
            var createIntermediate = (Func<Func<int>>)Scripting.Generation.CompilerHelpers.LightCompile(outer, int.MaxValue);
            Assert.That(createIntermediate.Target, Is.InstanceOf<Scripting.Interpreter.LightLambda>());
            Assert.That(createIntermediate().Target, Is.Not.InstanceOf<Scripting.Interpreter.LightLambda>());
        }

        public sealed class Label {
            public Label(double value) { Value = value; }
            public double Value { get; }
            public override bool Equals(object obj) => obj is Label other && other.Value == Value;
            public override int GetHashCode() => Value.GetHashCode();
        }

        public struct Celsius {
            public double Degrees;

            public static implicit operator double(Celsius value) => value.Degrees;
            public static explicit operator Celsius(double value) => new Celsius { Degrees = value };
            // a method which returns null for an operand which has a value
            public static explicit operator Label(Celsius value) => value.Degrees < 0 ? null : new Label(value.Degrees);
        }

        [Test]
        public void LiftedConversionTest([Values(ExpressionType.Convert, ExpressionType.ConvertChecked)] ExpressionType kind) {
            // the conversion of a null operand is null, or has no value to convert if the result isn't a T?
            var celsius = Expression.Parameter(typeof(Celsius?), "celsius");
            var degrees = Expression.Parameter(typeof(double?), "degrees");

            foreach (Type type in new[] { typeof(double), typeof(double?), typeof(Label) }) {
                var conversion = Expression.Convert(Expression.MakeUnary(kind, celsius, type), typeof(object));
                AssertInterpretedMatchesCompiled(Expression.Lambda(conversion, celsius), [[null], [new Celsius { Degrees = 21.5 }], [new Celsius { Degrees = -1 }]]);
            }

            foreach (Type type in new[] { typeof(Celsius), typeof(Celsius?) }) {
                var conversion = Expression.Convert(Expression.MakeUnary(kind, degrees, type), typeof(object));
                AssertInterpretedMatchesCompiled(Expression.Lambda(conversion, degrees), [[null], [21.5]]);
            }

            // the user-defined conversions of decimal
            var number = Expression.Parameter(typeof(int?), "number");
            var money = Expression.Parameter(typeof(decimal?), "money");
            foreach (Type type in new[] { typeof(decimal), typeof(decimal?) }) {
                var conversion = Expression.Convert(Expression.MakeUnary(kind, number, type), typeof(object));
                AssertInterpretedMatchesCompiled(Expression.Lambda(conversion, number), [[null], [7]]);
            }
            foreach (Type type in new[] { typeof(int), typeof(int?) }) {
                var conversion = Expression.Convert(Expression.MakeUnary(kind, money, type), typeof(object));
                AssertInterpretedMatchesCompiled(Expression.Lambda(conversion, money), [[null], [7.25m]]);
            }
        }

        private sealed class IdentityBinder : CallSiteBinder {
            public override Expression Bind(object[] args, System.Collections.ObjectModel.ReadOnlyCollection<ParameterExpression> parameters, LabelTarget returnLabel)
                => Expression.Return(returnLabel, parameters[0]);
        }

        [Test]
        public void CompileClosureWithDynamicExpressionTest() {
            // A lambda nested in an interpreted lambda, closing over one of its variables, is compiled on its own, which rewrites the
            // variable into an access to the interpreter's closure. A DynamicExpression in its body must be visited, not reduced:
            // ReduceExtensions leaves it as it is, since it isn't an extension node, so visiting it as one never ended, leading to the stack overflow.
            var p = Expression.Parameter(typeof(object), "p");
            var x = Expression.Variable(typeof(object), "x");
            var lambda = Expression.Lambda<Func<object, Func<object>>>(
                Expression.Block(
                    [x],
                    Expression.Assign(x, p),
                    Expression.Lambda<Func<object>>(Expression.Dynamic(new IdentityBinder(), typeof(object), x))
                ),
                p
            );

            // with a threshold of 1, the nested lambda is compiled synchronously at its second call
            Func<object> nested = Scripting.Generation.CompilerHelpers.LightCompile(lambda, 1)("value");
            bool compiled = false;
            ((Scripting.Interpreter.LightLambda)nested.Target).Compile += (_, _) => compiled = true;

            for (int i = 0; i < 3; i++) {
                Assert.That(nested(), Is.EqualTo("value"));
            }
            Assert.That(compiled, Is.True);
        }

        #region Exception handling

        // enough to detect a growing stack, few enough not to overflow it
        private const int LoopIterations = 20;

        public static int StackDepth() => new StackTrace().FrameCount;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ThrowFromHelper(string message) => throw new InvalidOperationException(message);

        private static Expression Throw<T>(string message) where T : Exception {
            return Expression.Throw(Expression.New(typeof(T).GetConstructor([typeof(string)]), Expression.Constant(message)));
        }

        private static Expression Append(ParameterExpression log, Expression value) {
            return Expression.Block(typeof(void),
                Expression.Assign(log, Expression.Call(typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string)]), log, value))
            );
        }

        private static Expression Append(ParameterExpression log, string value) => Append(log, Expression.Constant(value));

        private static Expression Message(ParameterExpression exception) => Expression.Property(exception, nameof(Exception.Message));

        // for (int i = 0; i < LoopIterations; i++) { body }
        private static Expression Loop(Func<LabelTarget, Expression> body) {
            var i = Expression.Variable(typeof(int), "i");
            var breakLabel = Expression.Label("break");
            var continueLabel = Expression.Label("continue");
            return Expression.Block([i],
                Expression.Assign(i, Expression.Constant(0)),
                Expression.Loop(
                    Expression.Block(
                        Expression.IfThen(Expression.GreaterThanOrEqual(i, Expression.Constant(LoopIterations)), Expression.Break(breakLabel)),
                        Expression.Assign(i, Expression.Add(i, Expression.Constant(1))),
                        body(continueLabel)
                    ),
                    breakLabel,
                    continueLabel
                )
            );
        }

        private static string Outcome(Func<string> f) {
            try {
                return f();
            } catch (Exception e) {
                return $"{e.GetType().Name}: {e.Message}";
            }
        }

        [Test]
        public void CapturedCatchVariableTest() {
            var ex = Expression.Variable(typeof(Exception), "ex");
            var message = Expression.Property(ex, nameof(Exception.Message));
            var getMessage = Expression.Lambda<Func<string>>(message);
            var replace = Expression.Lambda<Action>(Expression.Assign(ex, Expression.Constant(new Exception("replaced"))));
            var captured = Expression.Variable(typeof(Func<string>), "captured");

            Expression Catch(string thrown, params Expression[] handler) => Expression.TryCatch(
                Expression.Throw(Expression.Constant(new Exception(thrown)), typeof(string)),
                Expression.Catch(ex, Expression.Block(handler))
            );

            foreach (Expression body in new Expression[] {
                // read by the nested lambda
                Catch("thrown", Expression.Invoke(getMessage)),
                // assigned by the nested lambda
                Catch("thrown", Expression.Invoke(replace), message),
                // assigned after the nested lambda is created
                Catch("thrown",
                    Expression.Assign(captured, getMessage),
                    Expression.Assign(ex, Expression.Constant(new Exception("replaced"))),
                    Expression.Invoke(captured)
                ),
                // each execution of the handler has its own variable
                Expression.Block(
                    Expression.Assign(captured, Expression.Lambda<Func<string>>(Catch("first", Expression.Assign(captured, getMessage), message))),
                    Expression.Invoke(captured),
                    Expression.Invoke(captured)
                ),
            }) {
                AssertInterpretedMatchesCompiled(Expression.Lambda(Expression.Block(new[] { captured }, body)), [[]]);
            }
        }

        [Test]
        public void CapturedCatchVariableInLoopTest() {
            // each execution of the handler has its own variable
            var i = Expression.Variable(typeof(int), "i");
            var ex = Expression.Variable(typeof(Exception), "ex");
            var messages = Expression.Variable(typeof(List<Func<string>>), "messages");
            var done = Expression.Label("done");

            var lambda = Expression.Lambda<Func<List<Func<string>>>>(Expression.Block(new[] { i, messages },
                Expression.Assign(messages, Expression.New(typeof(List<Func<string>>))),
                Expression.Loop(Expression.Block(
                    Expression.IfThen(Expression.Equal(i, Expression.Constant(3)), Expression.Break(done)),
                    Expression.TryCatch(
                        Expression.Throw(Expression.New(
                            typeof(Exception).GetConstructor(new[] { typeof(string) }),
                            Expression.Call(i, nameof(int.ToString), null))),
                        Expression.Catch(ex, Expression.Call(messages, nameof(List<Func<string>>.Add), null,
                            Expression.Lambda<Func<string>>(Expression.Property(ex, nameof(Exception.Message)))))
                    ),
                    Expression.PreIncrementAssign(i)
                ), done),
                messages
            ));

            var interpreted = Scripting.Generation.CompilerHelpers.LightCompile(lambda, int.MaxValue);
            Assert.That(interpreted().Select(f => f()), Is.EqualTo(lambda.Compile()().Select(f => f())));
        }

        // The lambda returns the log the body appends to, unless an exception escapes.
        private static void AssertOutcome(string expected, Func<ParameterExpression, Expression> body) {
            var log = Expression.Variable(typeof(string), "log");
            var lambda = Expression.Lambda<Func<string>>(
                Expression.Block(typeof(string), [log], Expression.Assign(log, Expression.Constant("")), body(log), log)
            );

            Assert.That(Outcome(Scripting.Generation.CompilerHelpers.LightCompile(lambda, int.MaxValue)), Is.EqualTo(expected), "interpreted");
            Assert.That(Outcome(lambda.Compile()), Is.EqualTo(expected), "compiled");
        }

        private static Expression RecordStackDepth(List<int> depths) {
            return Expression.Call(
                Expression.Constant(depths),
                typeof(List<int>).GetMethod(nameof(List<int>.Add)),
                Expression.Call(typeof(InterpreterTest).GetMethod(nameof(StackDepth)))
            );
        }

        public enum CatchExit { Continue, Break, ContinueThroughFinally, ContinueFromNestedCatch, ContinueAfterFault }

        [Test]
        public void JumpOutOfCatchTest([Values] CatchExit exit) {
            // Leaving a catch handler by a jump must not leave the interpreter running inside an unfinished CLR catch block,
            // which grows the CLR stack on every iteration (https://github.com/IronLanguages/ironpython3/issues/1182).
            var depths = new List<int>();
            var record = RecordStackDepth(depths);

            var lambda = Expression.Lambda<Action>(Loop(continueLabel => {
                var exitCatch = Expression.Block(record, Expression.Continue(continueLabel));
                switch (exit) {
                    case CatchExit.Continue:
                        return Expression.TryCatch(
                            Throw<InvalidOperationException>("A"),
                            Expression.Catch(typeof(InvalidOperationException), exitCatch)
                        );
                    case CatchExit.Break:
                        var breakLabel = Expression.Label("innerBreak");
                        return Expression.Loop(
                            Expression.TryCatch(
                                Throw<InvalidOperationException>("A"),
                                Expression.Catch(typeof(InvalidOperationException), Expression.Block(record, Expression.Break(breakLabel)))
                            ),
                            breakLabel
                        );
                    case CatchExit.ContinueThroughFinally:
                        return Expression.TryFinally(
                            Expression.TryCatch(
                                Throw<InvalidOperationException>("A"),
                                Expression.Catch(typeof(InvalidOperationException), exitCatch)
                            ),
                            record
                        );
                    case CatchExit.ContinueFromNestedCatch:
                        return Expression.TryCatch(
                            Throw<InvalidOperationException>("A"),
                            Expression.Catch(typeof(InvalidOperationException), Expression.TryCatch(
                                Throw<ArgumentException>("B"),
                                Expression.Catch(typeof(ArgumentException), exitCatch)
                            ))
                        );
                    case CatchExit.ContinueAfterFault:
                        // catch (Exception) { ...; rethrow; } is interpreted as a fault block
                        return Expression.TryCatch(
                            Expression.TryCatch(
                                Throw<InvalidOperationException>("A"),
                                Expression.Catch(typeof(Exception), Expression.Block(record, Expression.Rethrow()))
                            ),
                            Expression.Catch(typeof(InvalidOperationException), exitCatch)
                        );
                    default:
                        throw new ArgumentOutOfRangeException(nameof(exit));
                }
            }));

            Scripting.Generation.CompilerHelpers.LightCompile(lambda, int.MaxValue)();

            int recordsPerIteration = exit is CatchExit.ContinueThroughFinally or CatchExit.ContinueAfterFault ? 2 : 1;
            Assert.That(depths, Has.Count.EqualTo(recordsPerIteration * LoopIterations));
            Assert.That(depths.Distinct(), Has.Exactly(1).Items, $"CLR stack depth changed: {string.Join(", ", depths)}");
        }

        public enum FinallyExit { Continue, Throw }

        [Test]
        public void ExceptionCancelledByFinallyTest([Values] FinallyExit exit) {
            // A finally block running while an exception without a handler in the frame propagates can cancel the exception,
            // by a jump out of the block or by throwing an exception handled in the frame. The method then goes on and must not
            // be left running inside an unfinished CLR catch block.
            var depths = new List<int>();
            var record = RecordStackDepth(depths);

            var lambda = Expression.Lambda<Action>(Loop(continueLabel => exit switch {
                // the interpreter allows jumps out of finally blocks (see FinallyFlowControlExpression)
                FinallyExit.Continue => Expression.TryFinally(
                    Throw<InvalidOperationException>("A"),
                    Expression.Block(record, Expression.Continue(continueLabel))
                ),
                FinallyExit.Throw => Expression.TryCatch(
                    Expression.TryFinally(Throw<InvalidOperationException>("A"), Expression.Block(record, Throw<ArgumentException>("B"))),
                    Expression.Catch(typeof(ArgumentException), Expression.Empty())
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(exit)),
            }));

            Scripting.Generation.CompilerHelpers.LightCompile(lambda, int.MaxValue)();

            Assert.That(depths, Has.Count.EqualTo(LoopIterations));
            Assert.That(depths.Distinct(), Has.Exactly(1).Items, $"CLR stack depth changed: {string.Join(", ", depths)}");
        }

        [Test]
        public void PropagateThroughFinallyTest() {
            // the exception leaves an interpreted lambda that has finally blocks but no handler
            var outer = Expression.Variable(typeof(InvalidOperationException), "outer");
            AssertOutcome("f1f2A", log => Expression.TryCatch(
                Expression.Invoke(Expression.Lambda<Action>(
                    Expression.TryFinally(
                        Expression.TryFinally(Throw<InvalidOperationException>("A"), Append(log, "f1")),
                        Append(log, "f2")
                    )
                )),
                Expression.Catch(outer, Append(log, Message(outer)))
            ));
        }

        [Test]
        public void ThrowFromFinallyTest() {
            // an exception thrown by a finally block replaces the propagating exception
            AssertOutcome("ArgumentException: B", log => Expression.TryFinally(
                Throw<InvalidOperationException>("A"),
                Throw<ArgumentException>("B")
            ));
        }

        [Test]
        public void JumpOutOfFinallyTest() {
            // A jump out of a finally block cancels the propagating exception.
            // FinallyFlowControl rewrites the jump for the compiler, which doesn't allow jumps out of finally blocks.
            Expression CancelledThrow(ParameterExpression log) {
                var after = Expression.Label("after");
                return Scripting.Ast.Utils.FinallyFlowControl(Expression.Block(
                    Expression.TryFinally(Throw<InvalidOperationException>("A"), Expression.Block(Append(log, "f"), Expression.Goto(after))),
                    Expression.Label(after),
                    Append(log, "a")
                ));
            }

            AssertOutcome("fa", CancelledThrow);

            // the cancelled exception doesn't resurface when a later exception propagates
            AssertOutcome("NotSupportedException: C", log => Expression.Block(
                CancelledThrow(log),
                Throw<NotSupportedException>("C")
            ));
        }

        [Test]
        public void RethrowFromCatchTest() {
            var e = Expression.Variable(typeof(InvalidOperationException), "e");
            AssertOutcome("InvalidOperationException: A", log => Expression.TryCatch(
                Throw<InvalidOperationException>("A"),
                Expression.Catch(e, Expression.Rethrow())
            ));
        }

        [Test]
        public void RethrowAfterNestedCatchTest() {
            // the exception of the enclosing handler is rethrown, not the last exception caught
            var e = Expression.Variable(typeof(InvalidOperationException), "e");
            AssertOutcome("InvalidOperationException: A", log => Expression.TryCatch(
                Throw<InvalidOperationException>("A"),
                Expression.Catch(e, Expression.Block(
                    Expression.TryCatch(
                        Throw<ArgumentException>("B"),
                        Expression.Catch(typeof(ArgumentException), Append(log, "b"))
                    ),
                    Expression.Rethrow()
                ))
            ));
        }

        [Test]
        public void RethrowThroughFinallyTest() {
            // the exception is rethrown out of an interpreted lambda with a finally block on the way
            var e = Expression.Variable(typeof(InvalidOperationException), "e");
            var outer = Expression.Variable(typeof(InvalidOperationException), "outer");
            AssertOutcome("cfA", log => Expression.TryCatch(
                Expression.Invoke(Expression.Lambda<Action>(
                    Expression.TryFinally(
                        Expression.TryCatch(
                            Throw<InvalidOperationException>("A"),
                            Expression.Catch(e, Expression.Block(Append(log, "c"), Expression.Rethrow()))
                        ),
                        Append(log, "f")
                    )
                )),
                Expression.Catch(outer, Append(log, Message(outer)))
            ));
        }

        [Test]
        public void RethrowToOuterHandlerThroughFinallyTest() {
            // the exception is rethrown to an enclosing handler in the same lambda with a finally block on the way
            var e = Expression.Variable(typeof(InvalidOperationException), "e");
            var outer = Expression.Variable(typeof(InvalidOperationException), "outer");
            AssertOutcome("cfA", log => Expression.TryCatch(
                Expression.TryFinally(
                    Expression.TryCatch(
                        Throw<InvalidOperationException>("A"),
                        Expression.Catch(e, Expression.Block(Append(log, "c"), Expression.Rethrow()))
                    ),
                    Append(log, "f")
                ),
                Expression.Catch(outer, Append(log, Message(outer)))
            ));
        }

        [Test]
        public void ExceptionFromFinallyReplacesRethrowTest() {
            // an exception thrown by a finally block cancels the rethrow in progress
            Expression ReplacedRethrow(ParameterExpression log) {
                var e = Expression.Variable(typeof(InvalidOperationException), "e");
                var b = Expression.Variable(typeof(ArgumentException), "b");
                return Expression.TryCatch(
                    Expression.TryFinally(
                        Expression.TryCatch(Throw<InvalidOperationException>("A"), Expression.Catch(e, Expression.Rethrow())),
                        Throw<ArgumentException>("B")
                    ),
                    Expression.Catch(b, Append(log, Message(b)))
                );
            }

            AssertOutcome("B", ReplacedRethrow);

            // the cancelled rethrow doesn't resurface when a later exception propagates
            AssertOutcome("NotSupportedException: C", log => Expression.Block(
                ReplacedRethrow(log),
                Expression.TryFinally(Throw<NotSupportedException>("C"), Append(log, "f"))
            ));
        }

        [Test]
        public void ThrowFromCatchTest() {
            AssertOutcome("ArgumentException: B", log => Expression.TryCatch(
                Throw<InvalidOperationException>("A"),
                Expression.Catch(typeof(InvalidOperationException), Throw<ArgumentException>("B"))
            ));
        }

        [Test]
        public void FaultTest() {
            // catch (Exception) { ...; rethrow; } is interpreted as a fault block
            Expression Fault(ParameterExpression log) => Expression.TryCatch(
                Throw<InvalidOperationException>("A"),
                Expression.Catch(typeof(Exception), Expression.Block(Append(log, "f"), Expression.Rethrow()))
            );

            AssertOutcome("InvalidOperationException: A", Fault);

            var outer = Expression.Variable(typeof(InvalidOperationException), "outer");
            AssertOutcome("fA", log => Expression.TryCatch(Fault(log), Expression.Catch(outer, Append(log, Message(outer)))));
        }

        [Test]
        public void CatchWithValueTest() {
            AssertOutcome("caught", log => Expression.Assign(log, Expression.TryCatch(
                Expression.Block(Throw<InvalidOperationException>("A"), Expression.Constant("try")),
                Expression.Catch(typeof(InvalidOperationException), Expression.Constant("caught"))
            )));

            // the handler leaves the loop with a value
            var breakLabel = Expression.Label(typeof(string), "break");
            AssertOutcome("broken", log => Expression.Assign(log, Expression.Loop(
                Expression.TryCatch(
                    Expression.Block(Throw<InvalidOperationException>("A"), Expression.Constant("try")),
                    Expression.Catch(typeof(InvalidOperationException), Expression.Break(breakLabel, Expression.Constant("broken"), typeof(string)))
                ),
                breakLabel
            )));
        }

        [Test]
        public void RethrowPreservesStackTraceTest() {
            Expression CatchAndRethrow(Expression body) {
                var e = Expression.Variable(typeof(InvalidOperationException), "e");
                return Expression.TryCatch(body, Expression.Catch(e, Expression.Rethrow()));
            }

            // rethrown by interpreted lambdas with a catch handler, with a finally block, and with neither
            var lambda = Expression.Lambda<Action>(CatchAndRethrow(Expression.Invoke(Expression.Lambda<Action>(
                Expression.TryFinally(
                    Expression.Invoke(Expression.Lambda<Action>(
                        Expression.Call(typeof(InterpreterTest).GetMethod(nameof(ThrowFromHelper)), Expression.Constant("A"))
                    )),
                    Expression.Empty()
                )
            ))));
            var interpreted = Scripting.Generation.CompilerHelpers.LightCompile(lambda, int.MaxValue);

            var exception = Assert.Throws<InvalidOperationException>(() => interpreted());
            Assert.That(exception.StackTrace, Does.Contain(nameof(ThrowFromHelper)));
        }

#if NETFRAMEWORK
        // signals that the thread can be aborted and waits for it
        private static Expression SignalAndSleep(ManualResetEventSlim started) {
            return Expression.Block(
                Expression.Call(Expression.Constant(started), typeof(ManualResetEventSlim).GetMethod(nameof(ManualResetEventSlim.Set))),
                Expression.Call(typeof(Thread).GetMethod(nameof(Thread.Sleep), [typeof(int)]), Expression.Constant(Timeout.Infinite))
            );
        }

        private static Expression CatchThreadAbort(Expression body) {
            return Expression.TryCatch(
                Expression.Block(body, Expression.Constant("not aborted")),
                Expression.Catch(typeof(ThreadAbortException), Expression.Block(
                    Expression.Call(typeof(Thread).GetMethod(nameof(Thread.ResetAbort))),
                    Expression.Constant("caught")
                ))
            );
        }

        private static string RunAndAbort(Expression<Func<string>> lambda, ManualResetEventSlim started) {
            var interpreted = Scripting.Generation.CompilerHelpers.LightCompile(lambda, int.MaxValue);

            string result = null;
            var thread = new Thread(() => result = interpreted());
            thread.Start();
            started.Wait();
            thread.Abort();
            thread.Join();
            return result;
        }

        [Test]
        public void ThreadAbortTest() {
            // The CLR rethrows ThreadAbortException at the end of a catch block unless the abort is reset,
            // so the interpreted handler has to run inside the CLR catch block.
            using var started = new ManualResetEventSlim();
            var lambda = Expression.Lambda<Func<string>>(CatchThreadAbort(SignalAndSleep(started)));

            Assert.That(RunAndAbort(lambda, started), Is.EqualTo("caught"));
        }

        [Test]
        public void ThreadAbortFinallyTest() {
            // Finally blocks run while ThreadAbortException propagates have to run inside the CLR catch block too,
            // or the CLR rethrows the exception before they run.
            using var started = new ManualResetEventSlim();
            var log = new List<string>();
            var lambda = Expression.Lambda<Func<string>>(CatchThreadAbort(
                // a lambda without a handler for the exception
                Expression.Invoke(Expression.Lambda<Action>(Expression.TryFinally(
                    SignalAndSleep(started),
                    Expression.Call(Expression.Constant(log), typeof(List<string>).GetMethod(nameof(List<string>.Add)), Expression.Constant("finally"))
                )))
            ));

            Assert.That(RunAndAbort(lambda, started), Is.EqualTo("caught"));
            Assert.That(log, Is.EqualTo(new[] { "finally" }));
        }

        // Runs in a new application domain, where the instruction factories have not been initialized yet.
        public sealed class InstructionFactoryInitialization : MarshalByRefObject {
            public int RunNewObjectArray() {
                // initializes InstructionFactory<object> first, as InstructionList.EmitGetArrayItem can
                if (Scripting.Interpreter.InstructionFactory<object>.Factory is null) {
                    return -1;
                }

                var lambda = Expression.Lambda<Func<object[]>>(Expression.NewArrayInit(typeof(object), Expression.Constant("a"), Expression.Constant("b")));
                return Scripting.Generation.CompilerHelpers.LightCompile(lambda)().Length;
            }
        }

        [Test]
        public void InstructionFactoryInitializationTest() {
            // Mono initializes InstructionFactory while it initializes InstructionFactory<object>,
            // which must not leave the factory for object missing.
            var domain = AppDomain.CreateDomain(nameof(InstructionFactoryInitializationTest), null, AppDomain.CurrentDomain.SetupInformation);
            try {
                var test = (InstructionFactoryInitialization)domain.CreateInstanceAndUnwrap(
                    typeof(InstructionFactoryInitialization).Assembly.FullName, typeof(InstructionFactoryInitialization).FullName);
                Assert.That(test.RunNewObjectArray(), Is.EqualTo(2));
            } finally {
                AppDomain.Unload(domain);
            }
        }
#endif

        #endregion
    }
}
