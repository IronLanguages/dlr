using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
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
[assembly: Microsoft.Dynamic.Interpreter.Test.SkipTests]

namespace Microsoft.Dynamic.Interpreter.Test
{
    // Tests listed in ExpectedFailures.txt still run: a failure is reported as skipped,
    // a pass is reported as a failure so the entry gets removed.
    // On .NET Framework and Mono, a failure in an upstream test that never reached the DLR interpreter is a BCL difference: it's reported as skipped too.
    public sealed class ExpectedFailuresFramework : XunitTestFramework
    {
        internal const string Prefix = "System.Linq.Expressions.Tests.";

        // Invariant culture, so the numbers in display names match ExpectedFailures.txt
        public ExpectedFailuresFramework()
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        }

        private static readonly string CurrentRuntime =
            System.PlatformDetection.IsMonoRuntime ? "mono"
            : System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription.StartsWith(".NET Framework", StringComparison.Ordinal) ? "netfx"
            : "coreclr";

        private const string Configuration =
#if DEBUG
            "debug";
#else
            "release";
#endif

        protected override ITestFrameworkExecutor CreateExecutor(Assembly assembly)
            => new Executor(base.CreateExecutor(assembly), Expected.Instance);

        internal enum Entry { MayFail, MustFail, Skip }

        // Exact display names, plus patterns where '*' matches any text (for theories with many failing rows).
        // A '?' prefix marks a name shared by passing and failing theory rows: its passes aren't flagged.
        // A '-' prefix marks a test that mustn't run at all (e.g. it can exhaust memory): it's skipped.
        // A tag limits an entry to (or with '!', excludes) a runtime or configuration: "[netfx] ", "[mono] ", "[coreclr] ", "[debug] ", "[release] ".
        internal sealed class Expected
        {
            private static readonly HashSet<string> KnownTags = new() { "netfx", "mono", "coreclr", "debug", "release" };

            public static Expected Instance { get; } = Load(typeof(Expected).Assembly);

            private readonly Dictionary<string, Entry> _names = new();
            private readonly List<(Regex Pattern, Entry Entry)> _patterns = new();

            private static Expected Load(Assembly assembly)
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
                        tag = tag.TrimStart('!');
                        if (!KnownTags.Contains(tag)) throw new InvalidOperationException($"Unknown tag '{tag}' in ExpectedFailures.txt");
                        if ((tag == CurrentRuntime || tag == Configuration) == negate) continue;
                    }
                    var entry = line[0] switch { '?' => Entry.MayFail, '-' => Entry.Skip, _ => Entry.MustFail };
                    if (entry != Entry.MustFail) line = line.Substring(1);
                    if (line.Contains('*'))
                        expected._patterns.Add((new Regex("^" + Regex.Escape(line).Replace(@"\*", ".*") + "$", RegexOptions.CultureInvariant), entry));
                    else
                        expected._names[line] = entry;
                }
                return expected;
            }

            // The strongest matching entry (Skip over MustFail over MayFail), or null if the test isn't listed
            public Entry? Lookup(string name)
            {
                Entry? result = _names.TryGetValue(name, out var entry) ? entry : null;
                foreach (var (pattern, patternEntry) in _patterns)
                {
                    if (pattern.IsMatch(name) && (result is null || patternEntry > result)) result = patternEntry;
                }
                return result;
            }
        }

        private sealed class Executor(ITestFrameworkExecutor inner, Expected expected) : ITestFrameworkExecutor
        {
            public ValueTask RunTestCases(IReadOnlyCollection<ITestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions, CancellationToken? cancellationToken)
                => inner.RunTestCases(testCases, new Sink(executionMessageSink, expected), executionOptions, cancellationToken);
        }

        private sealed class Sink(IMessageSink inner, Expected expected) : IMessageSink
        {
            // Upstream tests' unique IDs -> display names without the prefix
            private readonly ConcurrentDictionary<string, string> _upstreamTests = new();

            public bool OnMessage(IMessageSinkMessage message)
            {
                switch (message)
                {
                    case ITestStarting starting when starting.TestDisplayName.StartsWith(Prefix, StringComparison.Ordinal):
                        _upstreamTests[starting.TestUniqueID] = starting.TestDisplayName.Substring(Prefix.Length);
                        break;

                    case ITestFailed failed when _upstreamTests.TryGetValue(failed.TestUniqueID, out var failedName) && expected.Lookup(failedName) is not null:
                        message = Skipped(failed, "Expected failure");
                        break;

                    case ITestFailed failed when CurrentRuntime != "coreclr" && _upstreamTests.ContainsKey(failed.TestUniqueID) && !DlrCompile.ReachedTests.ContainsKey(failed.TestUniqueID):
                        message = Skipped(failed, "Doesn't reach the DLR interpreter");
                        break;

                    case ITestPassed passed when _upstreamTests.TryGetValue(passed.TestUniqueID, out var passedName) && expected.Lookup(passedName) == Entry.MustFail:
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

    // Skips useInterpreter: false cases, which only test the BCL compiler, and the '-' entries of ExpectedFailures.txt.
    // Skipped here rather than filtered out, since theories whose data xunit can't enumerate ahead of time only produce
    // their cases at run time.
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class SkipTestsAttribute : BeforeAfterTestAttribute
    {
        public override void Before(MethodInfo methodUnderTest, IXunitTest test)
        {
            if (test.TestDisplayName.StartsWith(ExpectedFailuresFramework.Prefix, StringComparison.Ordinal)
                && ExpectedFailuresFramework.Expected.Instance.Lookup(test.TestDisplayName.Substring(ExpectedFailuresFramework.Prefix.Length)) == ExpectedFailuresFramework.Entry.Skip)
                Assert.Skip("Doesn't run here (a '-' entry in ExpectedFailures.txt)");

            var parameters = methodUnderTest.GetParameters();
            for (int i = 0; i < parameters.Length && i < test.TestMethodArguments.Length; i++)
            {
                if (parameters[i].Name == "useInterpreter" && test.TestMethodArguments[i] is false)
                    Assert.Skip("useInterpreter: false only tests the BCL compiler");
            }
        }
    }
}
