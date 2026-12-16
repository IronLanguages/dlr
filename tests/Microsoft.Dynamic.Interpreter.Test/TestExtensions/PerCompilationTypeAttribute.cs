// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Ported from xunit v2 to xunit v3 DataAttribute. Only adds the useInterpreter: true row: the compiled row doesn't
// reach the DLR.

using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

namespace System.Linq.Expressions.Tests
{
    /// <summary>
    /// Operates as per <see cref="MemberDataAttribute"/>, but adds a final boolean value (true) to the list of arguments.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = true)]
    internal class PerCompilationTypeAttribute : DataAttribute
    {
        private const BindingFlags Flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;

        private readonly string _memberName;
        private readonly object[] _parameters;

        public PerCompilationTypeAttribute(string memberName, params object[] parameters)
        {
            _memberName = memberName;
            _parameters = parameters;
        }

        private IEnumerable<object[]> GetMemberData(Type type)
        {
            object data =
                type.GetProperty(_memberName, Flags)?.GetValue(null) ??
                type.GetField(_memberName, Flags)?.GetValue(null) ??
                type.GetMethod(_memberName, Flags, null, Array.ConvertAll(_parameters, p => p?.GetType() ?? typeof(object)), null)?.Invoke(null, _parameters) ??
                throw new ArgumentException($"Could not find static data member {_memberName} on {type}");
            // Like MemberData, accept any IEnumerable of object[] rows (e.g. IEnumerable<object>).
            return ((System.Collections.IEnumerable)data).Cast<object[]>();
        }

        public override ValueTask<IReadOnlyCollection<ITheoryDataRow>> GetData(MethodInfo testMethod, DisposalTracker disposalTracker)
        {
            var result = new List<ITheoryDataRow>();
            foreach (object[] received in GetMemberData(testMethod.ReflectedType))
            {
                object[] withType = new object[received.Length + 1];
                received.CopyTo(withType, 0);
                withType[received.Length] = true;
                result.Add(new TheoryDataRow(withType));
            }
            return new ValueTask<IReadOnlyCollection<ITheoryDataRow>>(result);
        }

        public override bool SupportsDiscoveryEnumeration() => true;
    }
}
