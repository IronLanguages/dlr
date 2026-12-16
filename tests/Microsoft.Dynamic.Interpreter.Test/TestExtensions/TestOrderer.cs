// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Ported from xunit v2 to xunit v3 ITestCaseOrderer.

using System.Collections.Generic;
using System.Reflection;
using Xunit.Sdk;
using Xunit.v3;

namespace System.Linq.Expressions.Tests
{
    /// <summary>Forces tests to be carried out according to the order of their <see cref="TestOrderAttribute.Order"/>, with
    /// those tests with no attribute happening in the same batch as those with an Order of zero.</summary>
    internal class TestOrderer : ITestCaseOrderer
    {
        public IReadOnlyCollection<TTestCase> OrderTestCases<TTestCase>(IReadOnlyCollection<TTestCase> testCases) where TTestCase : notnull, ITestCase
            => testCases.OrderBy(testCase => GetOrder(testCase)).ToList();

        private static int GetOrder(ITestCase testCase)
            => testCase is IXunitTestCase xunitTestCase ? xunitTestCase.TestMethod.Method.GetCustomAttribute<TestOrderAttribute>()?.Order ?? 0 : 0;
    }

    // Upstream uses xunit v2's [TestCaseOrderer(typeName, assemblyName)]; v3 only takes a Type. Declared in the
    // tests' namespace, this binds ahead of Xunit.TestCaseOrdererAttribute. The type is looked up in this assembly.
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, AllowMultiple = false)]
    internal sealed class TestCaseOrdererAttribute : Attribute, ITestCaseOrdererAttribute
    {
        public TestCaseOrdererAttribute(string ordererTypeName, string ordererAssemblyName)
            => OrdererType = typeof(TestCaseOrdererAttribute).Assembly.GetType(ordererTypeName, throwOnError: true);

        public Type OrdererType { get; }
    }
}
