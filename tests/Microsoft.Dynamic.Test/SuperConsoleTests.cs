// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;

using Microsoft.Scripting.Hosting.Shell;

using NUnit.Framework;

using Assert = NUnit.Framework.Assert;

namespace Microsoft.Dynamic.Test {
    [TestFixture]
    public class SuperConsoleTests {
        [Test]
        public void ReadLineFromRedirectedInputTest() {
            // Console.SetIn does not affect Console.IsInputRedirected, so the test relies on the test runner redirecting the input.
            Assume.That(Console.IsInputRedirected, Is.True, "The standard input of the test process is not redirected.");

            TextReader originalIn = Console.In;
            try {
                Console.SetIn(new StringReader("first" + Environment.NewLine + "second" + Environment.NewLine));
                var console = new SuperConsole(new CommandLine(), colorful: false);

                Assert.That(console.ReadLine(0), Is.EqualTo("first"));
                Assert.That(console.ReadLine(4), Is.EqualTo("    second"));
                Assert.That(console.ReadLine(0), Is.Null);
            } finally {
                Console.SetIn(originalIn);
            }
        }
    }
}
