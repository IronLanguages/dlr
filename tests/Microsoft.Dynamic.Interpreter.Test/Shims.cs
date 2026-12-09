using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Scripting.Generation;
using Xunit;

namespace Microsoft.Dynamic.Interpreter.Test
{
    // Target of the Compile(bool) interceptors emitted by Generator/: the interpreted half of each
    // test goes to the DLR's LightCompiler instead of the BCL interpreter.
    internal static class DlrCompile
    {
        // A negative threshold means the default (32), not "never compile"
        public static int Threshold = int.TryParse(Environment.GetEnvironmentVariable("DLR_THRESHOLD"), out var t) ? t : int.MaxValue;

        // Tests (xunit unique IDs) that reached the DLR interpreter; ExpectedFailuresFramework doesn't count failures of
        // the others, which only test the BCL.
        internal static readonly ConcurrentDictionary<string, bool> ReachedTests = new();

        public static T Compile<T>(Expression<T> lambda, bool useInterpreter)
            => useInterpreter ? LightCompile(() => lambda.LightCompile(Threshold)) : lambda.Compile();

        public static Delegate Compile(LambdaExpression lambda, bool useInterpreter)
            => useInterpreter ? LightCompile(() => lambda.LightCompile(Threshold)) : lambda.Compile();

        private static T LightCompile<T>(Func<T> lightCompile)
        {
            T result;
            try
            {
                result = lightCompile();
            }
            catch
            {
                MarkReached();
                throw;
            }
            // LightCompile returns a BCL-compiled delegate for trees it can't interpret (e.g. ref arguments)
            if (IsInterpreted((Delegate)(object)result)) MarkReached();
            return result;
        }

        // A LightLambda's own Run delegate, or for other delegate types a compiled stub calling it
        internal static bool IsInterpreted(Delegate d)
            => d.Target is Microsoft.Scripting.Interpreter.LightLambda
            // System.Runtime.CompilerServices.Closure, which isn't in the .NET reference assemblies
            || d.Target?.GetType().GetField("Constants")?.GetValue(d.Target) is object[] constants && constants.Any(c => c is Microsoft.Scripting.Interpreter.LightLambda);

        private static void MarkReached()
        {
            if (TestContext.Current.Test is { } test) ReachedTests.TryAdd(test.UniqueID, true);
        }
    }
}

namespace System.Linq.Expressions.Interpreter
{
    // Stands in for the BCL interpreter's internal LightLambda, which InterpreterTests.cs reflects over to dump its
    // instructions. A DLR delegate isn't one, so the VerifyInstructions tests fail (see ExpectedFailures.txt).
    internal sealed class LightLambda
    {
        public string DebugView => null;
    }
}

namespace System.Linq.Expressions.Tests
{
    internal static class UpstreamShims
    {
        // Public in System.Linq.Expressions but not in its reference assembly. CanCompileToIL false makes
        // CompilationTypes yield only useInterpreter: true (the compiled row doesn't reach the DLR). CanInterpret is
        // only used by ExpressionAssert.Verify, to dump the BCL interpreter's instructions
        // (InterpreterTests.VerifyInstructions), which can't read a DLR delegate.
        extension(LambdaExpression)
        {
            public static bool CanCompileToIL => false;
            public static bool CanInterpret => false;
        }

        // Public on MethodCallExpression, InvocationExpression, ElementInit etc. but not in the reference assembly,
        // which only exposes them through the explicit IArgumentProvider implementation.
        extension(IArgumentProvider provider)
        {
            public int ArgumentCount => provider.ArgumentCount;
            public Expression GetArgument(int index) => provider.GetArgument(index);
        }

#if NETFRAMEWORK
        // Not in Meziantou.Polyfill
        extension(Array)
        {
            public static int MaxLength => 0x7FFFFFC7;
        }

        extension(System.Runtime.CompilerServices.RuntimeFeature)
        {
            public static bool IsDynamicCodeSupported => true;
        }
#endif

        // Upstream defines this in CompilerTests.cs (not ported): it dumps the BCL compiler's IL, which says
        // nothing about the DLR.
        internal static void VerifyIL(this LambdaExpression expression, string expected, bool appendInnerLambdas = false) { }
    }
}

namespace System
{
    internal static class PlatformDetection
    {
        public static bool IsReflectionEmitSupported => true;
        public static bool IsNotLinqExpressionsBuiltWithIsInterpretingOnly => true;
        public static bool IsNativeAot => false;
        public static bool IsNotNativeAot => true;
        // Mono.Runtime: classic Mono (net472 off Windows); Mono.RuntimeStructures: .NET's Mono runtime (upstream's check)
        public static bool IsMonoRuntime { get; } = Type.GetType("Mono.Runtime") is not null || Type.GetType("Mono.RuntimeStructures") is not null;
        public static bool IsNotMonoRuntime => !IsMonoRuntime;
        public static bool IsNonZeroLowerBoundArraySupported => true;
        public static bool IsLinqExpressionsBuiltWithIsInterpretingOnly => false;
        public static bool IsRareEnumsSupported => true;
    }

    internal static class AssertExtensions
    {
        public static T Throws<T>(string paramName, Action action) where T : ArgumentException
        {
            T ex = Assert.Throws<T>(action);
            Assert.Equal(paramName, ex.ParamName);
            return ex;
        }

        public static T Throws<T>(string paramName, Func<object> func) where T : ArgumentException
        {
            T ex = Assert.Throws<T>(func);
            Assert.Equal(paramName, ex.ParamName);
            return ex;
        }

        public static void ThrowsOnAot<T>(Action action) where T : Exception => action();
    }
}

namespace Xunit
{
    public enum TestRuntimes { CoreCLR = 1, Mono = 2, Any = ~0 }

    [Flags]
    public enum TestPlatforms
    {
        Windows = 1, Linux = 2, OSX = 4, FreeBSD = 8, NetBSD = 16, illumos = 32, Solaris = 64,
        iOS = 128, tvOS = 256, Android = 512, Browser = 1024, MacCatalyst = 2048, LinuxBionic = 4096, Wasi = 8192, Haiku = 16384,
        Any = ~0,
    }

    internal static class Conditions
    {
        // The conditions are static bool properties, e.g. typeof(PlatformDetection), nameof(PlatformDetection.IsNativeAot).
        public static bool AllTrue(Type calleeType, string[] conditionMemberNames)
            => conditionMemberNames.All(name => (bool)calleeType.GetProperty(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).GetValue(null));

        public static TestPlatforms CurrentPlatform
            => OperatingSystem.IsWindows() ? TestPlatforms.Windows : OperatingSystem.IsLinux() ? TestPlatforms.Linux : OperatingSystem.IsMacOS() ? TestPlatforms.OSX : 0;

        // .NET Framework counts as CoreCLR, as it always did here
        public static TestRuntimes CurrentRuntime
            => System.PlatformDetection.IsMonoRuntime ? TestRuntimes.Mono : TestRuntimes.CoreCLR;
    }

    // xUnit3003 wants optional caller-info parameters, which can't follow upstream's params condition names
#pragma warning disable xUnit3003
    public class ConditionalFactAttribute : FactAttribute
    {
        public ConditionalFactAttribute(Type calleeType, params string[] conditionMemberNames)
        {
            if (!Conditions.AllTrue(calleeType, conditionMemberNames)) Skip = $"Condition not met: {string.Join(", ", conditionMemberNames)}";
        }
    }

    public class ConditionalTheoryAttribute : TheoryAttribute
    {
        public ConditionalTheoryAttribute(Type calleeType, params string[] conditionMemberNames)
        {
            if (!Conditions.AllTrue(calleeType, conditionMemberNames)) Skip = $"Condition not met: {string.Join(", ", conditionMemberNames)}";
        }
    }
#pragma warning restore xUnit3003

    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true)]
    public class ActiveIssueAttribute : Xunit.v3.BeforeAfterTestAttribute
    {
        private readonly string _issue;
        private readonly bool _active;

        public ActiveIssueAttribute(string issue) : this(issue, TestRuntimes.Any) { }
        public ActiveIssueAttribute(string issue, TestRuntimes runtimes) { _issue = issue; _active = (runtimes & Conditions.CurrentRuntime) != 0; }
        public ActiveIssueAttribute(string issue, TestPlatforms platforms, TestRuntimes runtimes = TestRuntimes.Any)
        {
            _issue = issue;
            _active = (platforms & Conditions.CurrentPlatform) != 0 && (runtimes & Conditions.CurrentRuntime) != 0;
        }
        public ActiveIssueAttribute(string issue, Type calleeType, params string[] conditionMemberNames) { _issue = issue; _active = Conditions.AllTrue(calleeType, conditionMemberNames); }

        public override void Before(System.Reflection.MethodInfo methodUnderTest, Xunit.v3.IXunitTest test)
        {
            if (_active)
                Assert.Skip($"Active issue: {_issue}");
        }
    }
}
