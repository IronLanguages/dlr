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
    internal class InlinePerCompilationTypeAttribute : DataAttribute
    {
        private readonly object[] _data;

        public InlinePerCompilationTypeAttribute(params object[] data)
        {
            _data = data;
        }

        public override ValueTask<IReadOnlyCollection<ITheoryDataRow>> GetData(MethodInfo testMethod, DisposalTracker disposalTracker)
        {
            object[] withType = new object[_data.Length + 1];
            _data.CopyTo(withType, 0);
            withType[withType.Length - 1] = true;
            return new ValueTask<IReadOnlyCollection<ITheoryDataRow>>(new ITheoryDataRow[] { new TheoryDataRow(withType) });
        }

        public override bool SupportsDiscoveryEnumeration() => true;
    }
}
