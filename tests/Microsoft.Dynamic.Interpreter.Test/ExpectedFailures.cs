using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

[assembly: TestFramework(typeof(Microsoft.Dynamic.Interpreter.Test.ExpectedFailuresFramework))]

namespace Microsoft.Dynamic.Interpreter.Test
{
    // Tests listed in ExpectedFailures.txt still run: a failure is reported as skipped,
    // a pass is reported as a failure so the entry gets removed.
    // A failure in a test that never reached the DLR interpreter only tests the BCL: it's reported as skipped too.
    public sealed class ExpectedFailuresFramework : XunitTestFramework
    {
        protected override ITestFrameworkExecutor CreateExecutor(Assembly assembly)
            => new Executor(base.CreateExecutor(assembly), Expected.Load(assembly));

        // Exact display names, plus patterns where '*' matches any text (for theories with many failing rows).
        // A '?' prefix marks a name shared by passing and failing theory rows: its passes aren't flagged.
        // A runtime tag limits an entry to (or with '!', excludes) a runtime: "[netfx] ", "[mono] ", "[coreclr] ".
        private sealed class Expected
        {
            private static readonly string CurrentRuntime =
                System.PlatformDetection.IsMonoRuntime ? "mono"
                : System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription.StartsWith(".NET Framework", StringComparison.Ordinal) ? "netfx"
                : "coreclr";

            private readonly HashSet<string> _names = new();
            private readonly HashSet<string> _mixed = new();
            private readonly List<Regex> _patterns = new();

            public static Expected Load(Assembly assembly)
            {
                using var stream = assembly.GetManifestResourceStream("ExpectedFailures.txt");
                using var reader = new StreamReader(stream);
                var expected = new Expected();
                while (reader.ReadLine() is string line)
                {
                    line = line.Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    if (line.StartsWith('['))
                    {
                        int end = line.IndexOf("] ", StringComparison.Ordinal);
                        string tag = line.Substring(1, end - 1);
                        line = line.Substring(end + 2);
                        bool negate = tag.StartsWith('!');
                        if ((tag.TrimStart('!') == CurrentRuntime) == negate) continue;
                    }
                    if (line.StartsWith('?'))
                        expected._mixed.Add(line.Substring(1));
                    else if (line.Contains('*'))
                        expected._patterns.Add(new Regex("^" + Regex.Escape(line).Replace(@"\*", ".*") + "$", RegexOptions.CultureInvariant));
                    else
                        expected._names.Add(line);
                }
                return expected;
            }

            public bool MayFail(string name) => MustFail(name) || _mixed.Contains(name);

            public bool MustFail(string name) => _names.Contains(name) || _patterns.Any(p => p.IsMatch(name));
        }

        private sealed class Executor(ITestFrameworkExecutor inner, Expected expected) : ITestFrameworkExecutor
        {
            public ValueTask RunTestCases(IReadOnlyCollection<ITestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions, CancellationToken? cancellationToken)
                => inner.RunTestCases(testCases, new Sink(executionMessageSink, expected), executionOptions, cancellationToken);
        }

        private sealed class Sink(IMessageSink inner, Expected expected) : IMessageSink
        {
            private const string Prefix = "System.Linq.Expressions.Tests.";

            private readonly ConcurrentDictionary<string, string> _expectedTests = new();

            public bool OnMessage(IMessageSinkMessage message)
            {
                switch (message)
                {
                    case ITestStarting starting:
                        var name = starting.TestDisplayName.StartsWith(Prefix, StringComparison.Ordinal) ? starting.TestDisplayName.Substring(Prefix.Length) : starting.TestDisplayName;
                        if (expected.MayFail(name)) _expectedTests[starting.TestUniqueID] = name;
                        break;

                    case ITestFailed failed when _expectedTests.ContainsKey(failed.TestUniqueID):
                        message = Skipped(failed, "Expected failure");
                        break;

                    case ITestFailed failed when !DlrCompile.ReachedTests.ContainsKey(failed.TestUniqueID):
                        message = Skipped(failed, "Doesn't reach the DLR interpreter");
                        break;

                    case ITestPassed passed when _expectedTests.TryGetValue(passed.TestUniqueID, out var passedName) && expected.MustFail(passedName):
                        message = TestFailed.FromException(
                            new XunitException($"Unexpected pass: remove '{passedName}' from ExpectedFailures.txt"),
                            passed.AssemblyUniqueID, passed.TestCollectionUniqueID, passed.TestClassUniqueID, passed.TestMethodUniqueID,
                            passed.TestCaseUniqueID, passed.TestUniqueID, passed.ExecutionTime, passed.Output, passed.Warnings, passed.FinishTime);
                        break;
                }

                return inner.OnMessage(message);
            }

            private static TestSkipped Skipped(ITestFailed failed, string reason) => new()
            {
                AssemblyUniqueID = failed.AssemblyUniqueID,
                TestCollectionUniqueID = failed.TestCollectionUniqueID,
                TestClassUniqueID = failed.TestClassUniqueID,
                TestMethodUniqueID = failed.TestMethodUniqueID,
                TestCaseUniqueID = failed.TestCaseUniqueID,
                TestUniqueID = failed.TestUniqueID,
                ExecutionTime = failed.ExecutionTime,
                FinishTime = failed.FinishTime,
                Output = failed.Output,
                Warnings = failed.Warnings,
                Reason = $"{reason}: {failed.ExceptionTypes.FirstOrDefault()}: {failed.Messages.FirstOrDefault()}",
            };
        }
    }
}
