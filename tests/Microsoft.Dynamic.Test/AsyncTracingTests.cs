// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;

using Microsoft.Scripting;
using Microsoft.Scripting.Ast;
using Microsoft.Scripting.Debugging;
using Microsoft.Scripting.Debugging.CompilerServices;
using Microsoft.Scripting.Generation;

using NUnit.Framework;

using AstUtils = Microsoft.Scripting.Ast.Utils;

namespace Microsoft.Dynamic.Test {
    /// <summary>
    ///   Tests the tracing of async bodies compiled with a debug hook (<see cref="AsyncExpression.WithDebugInfo(DebugContext, DebugLambdaInfo)"/>):
    ///   the trace events, and changing the location of the body's frame through <see cref="TracePipeline.TrySetNextStatement"/>.
    /// </summary>
    /// <remarks>
    ///   The bodies are made of numbered lines: line 1 is the entry point, the location of the first <c>call</c> event, and each other
    ///   line is a sequence point followed by a statement, most of them logging the line's number.
    /// </remarks>
    [TestFixture(false)]
    [TestFixture(true)]
    public class AsyncTracingTests(bool interpret) {
        private const string FileName = "test";
        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);
        private static readonly SymbolDocumentInfo s_document = Expression.SymbolDocument(FileName);
        private static readonly DebugLambdaInfo s_lambdaInfo = new(null, null, false, null, null, null);

        /// <summary>
        ///   Records the trace events of a body as strings, and changes its location once if asked to.
        /// </summary>
        private sealed class Tracer : ITraceCallback {
            private readonly TracePipeline _pipeline;
            private readonly List<string> _events = [];
            private (TraceEventKind Kind, int From, int To)? _jump;

            public Tracer() {
                _pipeline = TracePipeline.CreateInstance(DebugContext);
                _pipeline.TraceCallback = this;
            }

            public DebugContext DebugContext { get; } = DebugContext.CreateInstance();

            public List<string> Events { get { lock (_events) return [.. _events]; } }

            /// <summary>
            ///   Sets the next statement to line <paramref name="to"/> in the first event of the given kind at line <paramref name="from"/>,
            ///   and records the outcome as <c>jump</c> or <c>refused</c>.
            /// </summary>
            public void JumpOnce(TraceEventKind kind, int from, int to) => _jump = (kind, from, to);

            public void OnTraceEvent(TraceEventKind kind, string? name, string? sourceFileName, SourceSpan sourceSpan,
                                     Func<IDictionary<object, object?>>? scopeCallback, object? payload, object? customPayload) {
                int line = sourceSpan.Start.Line;
                Add(kind switch {
                    TraceEventKind.FrameEnter => $"call {line}",
                    TraceEventKind.TracePoint => $"line {line}",
                    TraceEventKind.Exception => $"exception {line}",
                    TraceEventKind.ExceptionUnwind => $"unwind {line}",
                    TraceEventKind.FrameExit => $"return {(payload is Task ? "task" : payload ?? "null")}",
                    _ => kind.ToString(),
                });

                if (_jump is var (jumpKind, from, to) && kind == jumpKind && line == from) {
                    _jump = null;
                    try {
                        var span = new SourceSpan(new SourceLocation(0, to, 1), new SourceLocation(0, to, int.MaxValue));
                        Add(_pipeline.TrySetNextStatement(FileName, span) ? $"jump {to}" : $"no line {to}");
                    } catch (InvalidOperationException) {
                        Add("refused");
                    }
                }
            }

            private void Add(string entry) {
                lock (_events) _events.Add(entry);
            }
        }

        private static Expression Entry() => Expression.DebugInfo(s_document, 1, 1, 1, 2);

        private static Expression At(int line, Expression statement)
            => Expression.Block(typeof(void), Expression.DebugInfo(s_document, line, 1, line, 2), statement);

        private static Expression Log(List<int> log, int line)
            => At(line, Expression.Call(Expression.Constant(log), nameof(List<int>.Add), null, Expression.Constant(line)));

        private static Expression Await(Task task) => AstUtils.Await(Expression.Constant(task, typeof(Task)));

        private static Expression Value(object value) => Expression.Constant(value, typeof(object));

        // Completed by the test once the body is suspended at its await; the body then continues on another thread.
        private static TaskCompletionSource<object?> Awaited() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private T Compile<T>(Expression<T> lambda) => interpret ? lambda.LightCompile() : lambda.Compile();

        private Task<object> Run(Tracer tracer, params Expression[] body) {
            AsyncExpression node = AstUtils.Async("test", Expression.Block(typeof(object), body)).WithDebugInfo(tracer.DebugContext, s_lambdaInfo);
            return Compile(Expression.Lambda<Func<Task<object>>>(node))();
        }

        private static object WaitFor(Task<object> task) {
            Assert.That(((IAsyncResult)task).AsyncWaitHandle.WaitOne(s_timeout), "the body didn't finish");
            return task.Result;
        }

        [Test]
        public void EventsOfSuspendingBody() {
            // The frame is left when the body suspends, and entered again at the line it resumes at, on another thread.
            var tracer = new Tracer();
            var log = new List<int>();
            TaskCompletionSource<object?> awaited = Awaited();
            Task<object> task = Run(tracer, Entry(), Log(log, 2), At(3, Await(awaited.Task)), Log(log, 4), Value("result"));
            awaited.SetResult(null);

            Assert.That(WaitFor(task), Is.EqualTo("result"));
            Assert.That(log, Is.EqualTo([2, 4]));
            Assert.That(tracer.Events, Is.EqualTo(["call 1", "line 2", "line 3", "return task", "call 3", "line 4", "return result"]));
        }

        [Test]
        public void JumpBackward() {
            // The line jumped to runs with no event of its own.
            var tracer = new Tracer();
            var log = new List<int>();
            tracer.JumpOnce(TraceEventKind.TracePoint, 4, 2);

            Assert.That(WaitFor(Run(tracer, Entry(), Log(log, 2), Log(log, 3), Log(log, 4), Log(log, 5), Value("result"))), Is.EqualTo("result"));
            Assert.That(log, Is.EqualTo([2, 3, 2, 3, 4, 5]));
            Assert.That(tracer.Events, Is.EqualTo(
                ["call 1", "line 2", "line 3", "line 4", "jump 2", "line 3", "line 4", "line 5", "return result"]));
        }

        [Test]
        public void JumpForwardOverSuspension() {
            // The await jumped over does not run, so the body does not suspend.
            var tracer = new Tracer();
            var log = new List<int>();
            tracer.JumpOnce(TraceEventKind.TracePoint, 2, 4);

            Task<object> task = Run(tracer, Entry(), Log(log, 2), At(3, Await(Awaited().Task)), Log(log, 4), Value("result"));
            Assert.That(WaitFor(task), Is.EqualTo("result"));
            Assert.That(log, Is.EqualTo([4]));
            Assert.That(tracer.Events, Is.EqualTo(["call 1", "line 2", "jump 4", "return result"]));
        }

        [TestCase(2, 4, new[] { 4, 6, 7 }, TestName = "{m}(into try)")]
        [TestCase(4, 3, new[] { 2, 3, 3, 4, 6, 7 }, TestName = "{m}(within try)")]
        [TestCase(3, 7, new[] { 2, 7 }, TestName = "{m}(out of try)")]
        public void JumpWithTryFinally(int from, int to, int[] expected) {
            // A jump out of the try body does not run the finally block.
            var tracer = new Tracer();
            var log = new List<int>();
            tracer.JumpOnce(TraceEventKind.TracePoint, from, to);

            Task<object> task = Run(tracer,
                Entry(),
                Log(log, 2),
                Expression.TryFinally(
                    Expression.Block(Log(log, 3), Log(log, 4)),
                    Log(log, 6)),
                Log(log, 7),
                Value("result"));
            Assert.That(WaitFor(task), Is.EqualTo("result"));
            Assert.That(log, Is.EqualTo(expected));
            Assert.That(tracer.Events, Does.Contain($"jump {to}"));
        }

        [Test]
        public void JumpWithinCatch() {
            // The handler goes on with the exception it caught.
            var tracer = new Tracer();
            var log = new List<int>();
            tracer.JumpOnce(TraceEventKind.TracePoint, 6, 5);
            ParameterExpression exception = Expression.Variable(typeof(InvalidOperationException), "e");
            var caught = new List<Exception>();

            Task<object> task = Run(tracer,
                Entry(),
                Expression.TryCatch(
                    Expression.Block(Log(log, 2), At(3, Expression.Throw(Expression.New(typeof(InvalidOperationException))))),
                    Expression.Catch(exception, Expression.Block(
                        Log(log, 5),
                        Log(log, 6),
                        Expression.Call(Expression.Constant(caught), nameof(List<Exception>.Add), null, exception)))),
                Value("result"));
            Assert.That(WaitFor(task), Is.EqualTo("result"));
            Assert.That(log, Is.EqualTo([2, 5, 5, 6]));
            Assert.That(caught, Has.Count.EqualTo(1).And.All.InstanceOf<InvalidOperationException>());
            Assert.That(tracer.Events, Is.EqualTo(
                ["call 1", "line 2", "line 3", "exception 3", "line 5", "line 6", "jump 5", "line 6", "return result"]));
        }

        [TestCase(TraceEventKind.FrameEnter, 1, TestName = "{m}(call of new frame)")]
        [TestCase(TraceEventKind.Exception, 3, TestName = "{m}(exception)")]
        [TestCase(TraceEventKind.FrameEnter, 6, TestName = "{m}(call of resumption)")]
        public void JumpOutsideDebugPointIsRefused(TraceEventKind kind, int from) {
            // The body has not started, is running, or is about to receive the result of an await; it goes on as if no jump was asked.
            var tracer = new Tracer();
            var log = new List<int>();
            tracer.JumpOnce(kind, from, 7);
            TaskCompletionSource<object?> awaited = Awaited();

            Task<object> task = Run(tracer,
                Entry(),
                Log(log, 2),
                Expression.TryCatch(
                    At(3, Expression.Throw(Expression.New(typeof(InvalidOperationException)))),
                    Expression.Catch(typeof(InvalidOperationException), Log(log, 5))),
                At(6, Await(awaited.Task)),
                Log(log, 7),
                Value("result"));
            awaited.SetResult(null);
            Assert.That(WaitFor(task), Is.EqualTo("result"));
            Assert.That(log, Is.EqualTo([2, 5, 7]));
            Assert.That(tracer.Events, Does.Contain("refused").And.No.Contain("jump 7"));
        }

#if NET
        [Test]
        public void JumpBackwardOverYield() {
            // The async generator yields again what it yielded before the jump.
            var tracer = new Tracer();
            var log = new List<int>();
            tracer.JumpOnce(TraceEventKind.TracePoint, 4, 2);
            LabelTarget label = Expression.Label(typeof(object), "yield");

            AsyncEnumerableExpression node = AstUtils.AsyncEnumerable("test",
                Expression.Block(
                    Entry(),
                    Log(log, 2),
                    At(3, AstUtils.YieldReturn(label, Value("a"))),
                    Log(log, 4),
                    At(5, AstUtils.YieldReturn(label, Value("b")))),
                label).WithDebugInfo(tracer.DebugContext, s_lambdaInfo);
            IAsyncEnumerator<object> enumerator = Compile(Expression.Lambda<Func<IAsyncEnumerable<object>>>(node))().GetAsyncEnumerator();

            var values = new List<object>();
            while (true) {
                Task<bool> next = enumerator.MoveNextAsync().AsTask();
                Assert.That(((IAsyncResult)next).AsyncWaitHandle.WaitOne(s_timeout), "the body didn't yield");
                if (!next.Result) break;
                values.Add(enumerator.Current);
            }

            Assert.That(values, Is.EqualTo(["a", "a", "b"]));
            Assert.That(log, Is.EqualTo([2, 2, 4]));
            Assert.That(tracer.Events, Is.EqualTo([
                "call 1", "line 2", "line 3", "return a",
                "call 3", "line 4", "jump 2", "line 3", "return a",
                "call 3", "line 4", "line 5", "return b",
                "call 5", "return null",
            ]));
        }
#endif
    }
}
