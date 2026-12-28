// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System.Linq;

using Microsoft.Scripting.Utils;

using NUnit.Framework;

using Assert = NUnit.Framework.Assert;

#pragma warning disable CS0618 // WeakDictionary is obsolete

namespace Microsoft.Dynamic.Test {
    [TestFixture]
    public class WeakDictionaryTest {
        private sealed class AllEqual {
            public override bool Equals(object? obj) => obj is AllEqual;
            public override int GetHashCode() => 0;
        }

        [Test]
        public void KeysAreComparedByIdentityTest() {
            // enough keys for some of them to share an identity hash code
            var keys = Enumerable.Range(0, 100000).Select(_ => new AllEqual()).ToArray();
            var dictionary = new WeakDictionary<object, int>();

            for (int i = 0; i < keys.Length; i++) {
                dictionary[keys[i]] = i;
            }

            var mismatches = Enumerable.Range(0, keys.Length).Count(i => !dictionary.TryGetValue(keys[i], out int value) || value != i);
            Assert.That(mismatches, Is.Zero);
        }
    }
}
