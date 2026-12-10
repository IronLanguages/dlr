using System;
using System.Linq.Expressions;
using Xunit;

namespace Microsoft.Dynamic.Interpreter.Test
{
    public class HarnessTests
    {
        // If the interceptors weren't generated, every test would silently use the BCL
        [Fact]
        public void CompileGoesToTheDlrInterpreter()
        {
            Func<int> func = Expression.Lambda<Func<int>>(Expression.Constant(42)).Compile(true);
            Assert.True(DlrCompile.IsInterpreted(func));
            Assert.Equal(42, func());

            Delegate custom = Expression.Lambda<Converter<int, int>>(Expression.Constant(42), Expression.Parameter(typeof(int))).Compile(true);
            Assert.True(DlrCompile.IsInterpreted(custom));
        }
    }
}
