// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Dynamic;
using System.Linq.Expressions;
using System.Reflection;

using Microsoft.Scripting;
using Microsoft.Scripting.Actions;
using AstUtils = Microsoft.Scripting.Ast.Utils;

using NUnit.Framework;

namespace Microsoft.Dynamic.Test;

[TestFixture]
public class DefaultBinderTests {
    [Test]
    public void SetMemberReportsInstancePropertyAssignedThroughType() {
        var result = SetThroughType(new DefaultBinder(), typeof(Sample), nameof(Sample.InstanceProperty));

        Assert.That(result, Is.TypeOf<ErrorMetaObject>());
        Assert.That(() => Evaluate(result), Throws.TypeOf<MissingMemberException>().With.Message.Contains("can only be assigned to through an instance"));
    }

    [TestCase(typeof(Sample))]
    [TestCase(typeof(SampleStruct))]
    public void SetMemberReportsInstanceFieldAssignedThroughType(Type type) {
        var result = SetThroughType(new DefaultBinder(), type, nameof(Sample.InstanceField));

        Assert.That(result, Is.TypeOf<ErrorMetaObject>());
        Assert.That(() => Evaluate(result), Throws.TypeOf<MissingMemberException>().With.Message.Contains("can only be assigned to through an instance"));
    }

    [Test]
    public void SetMemberReportsNonPublicInstanceFieldAssignedThroughType() {
        var result = SetThroughType(new PrivateBinder(), typeof(Sample), nameof(Sample.InternalField));

        Assert.That(result, Is.TypeOf<ErrorMetaObject>());
        Assert.That(() => Evaluate(result), Throws.TypeOf<MissingMemberException>().With.Message.Contains("can only be assigned to through an instance"));
    }

    [Test]
    public void SetMemberReportsStaticPropertyAssignedThroughInstance() {
        var instance = new Sample();

        var result = new DefaultBinder().SetMember(
            nameof(Sample.StaticProperty),
            new DynamicMetaObject(Expression.Constant(instance), BindingRestrictions.Empty, instance),
            new DynamicMetaObject(Expression.Constant(5), BindingRestrictions.Empty, 5)
        );

        Assert.That(result, Is.TypeOf<ErrorMetaObject>());
        Assert.That(() => Evaluate(result), Throws.TypeOf<MissingMemberException>().With.Message.Contains("can only be assigned to through a type"));
    }

    [TestCase(ExpressionType.Equal,    typeof(object), null, typeof(object), "abc", false)]
    [TestCase(ExpressionType.NotEqual, typeof(object), null, typeof(object), "abc", true )]
    [TestCase(ExpressionType.Equal,    typeof(object), null, typeof(object), null,  true )]
    [TestCase(ExpressionType.NotEqual, typeof(object), null, typeof(object), null,  false)]
    [TestCase(ExpressionType.Equal,    typeof(object), null, typeof(object), 5,     false)]
    [TestCase(ExpressionType.NotEqual, typeof(object), null, typeof(object), 5,     true )]
    [TestCase(ExpressionType.Equal,    typeof(object), null, typeof(int?),   5,     false)]
    [TestCase(ExpressionType.NotEqual, typeof(object), null, typeof(int?),   5,     true )]
    [TestCase(ExpressionType.Equal,    typeof(object), null, typeof(int?),   null,  true )]
    [TestCase(ExpressionType.Equal,    typeof(int?),   5,    typeof(object), null,  false)]
    [TestCase(ExpressionType.NotEqual, typeof(int?),   5,    typeof(object), null,  true )]
    [TestCase(ExpressionType.Equal,    typeof(int?),   null, typeof(object), null,  true )]
    [TestCase(ExpressionType.NotEqual, typeof(int?),   null, typeof(object), null,  false)]
    [TestCase(ExpressionType.NotEqual, typeof(object), null, typeof(int?),   null,  false)]
    [TestCase(ExpressionType.Equal,    typeof(int?),   null, typeof(int?),   null,  true )]
    [TestCaseSource(nameof(StructWithNullCases))]
    public void CompareWithNull(ExpressionType op, Type leftType, object? left, Type rightType, object? right, bool expected) {
        Assert.That(Compare(op, leftType, left, rightType, right), Is.EqualTo(expected));
    }

    // structs whose own ==/!= operators do not accept null, so the comparison falls to the null rule
    private static readonly object[] StructWithNullCases = {
        new object?[] { ExpressionType.Equal,    typeof(DateTime), new DateTime(2026, 11, 30), typeof(object),   null,                       false },
        new object?[] { ExpressionType.NotEqual, typeof(DateTime), new DateTime(2026, 11, 30), typeof(object),   null,                       true  },
        new object?[] { ExpressionType.Equal,    typeof(object),   new DateTime(2026, 11, 30), typeof(object),   null,                       false },
        new object?[] { ExpressionType.NotEqual, typeof(object),   new DateTime(2026, 11, 30), typeof(object),   null,                       true  },
        new object?[] { ExpressionType.Equal,    typeof(decimal),  1m,                         typeof(object),   null,                       false },
        new object?[] { ExpressionType.Equal,    typeof(object),   null,                       typeof(DateTime), new DateTime(2026, 11, 30), false },
        new object?[] { ExpressionType.NotEqual, typeof(object),   null,                       typeof(DateTime), new DateTime(2026, 11, 30), true  },
    };

    [Test]
    public void NullComparisonRuleWithNullOnTheRightRestrictsBothOperands() {
        var x = Expression.Parameter(typeof(object), "x");
        var y = Expression.Parameter(typeof(object), "y");
        var date = new DateTime(2026, 11, 30);

        var result = new DefaultBinder().DoOperation(
            ExpressionType.Equal,
            new DynamicMetaObject(x, BindingRestrictions.Empty, date),
            new DynamicMetaObject(y, BindingRestrictions.Empty, null!) // null is a valid value despite the annotation
        );
        var test = Expression.Lambda<Func<object?, object?, bool>>(result.Restrictions.ToExpression(), x, y).Compile();
        var body = Expression.Lambda<Func<object?, object?, object>>(AstUtils.Convert(result.Expression, typeof(object)), x, y).Compile();

        // DateTime's own == was tried and failed for a null right operand, so the rule depends on both facts
        Assert.That(test(date, null), Is.True);
        Assert.That(test(date, date), Is.False);
        Assert.That(test("abc", null), Is.False);
        Assert.That(body(date, null), Is.EqualTo(false));
    }

    [Test]
    public void NullComparisonRuleComparesTheOtherOperand() {
        var x = Expression.Parameter(typeof(object), "x");
        var y = Expression.Parameter(typeof(object), "y");

        var result = new DefaultBinder().DoOperation(
            ExpressionType.Equal,
            new DynamicMetaObject(x, BindingRestrictions.Empty, null!), // null is a valid value despite the annotation
            new DynamicMetaObject(y, BindingRestrictions.Empty, "abc")
        );
        var test = Expression.Lambda<Func<object?, object?, bool>>(result.Restrictions.ToExpression(), x, y).Compile();
        var body = Expression.Lambda<Func<object?, object?, object>>(AstUtils.Convert(result.Expression, typeof(object)), x, y).Compile();

        // the rule applies only while the left operand is null, and then depends on the right operand
        Assert.That(test("abc", "def"), Is.False);
        Assert.That(test(null, "def"), Is.True);
        Assert.That(body(null, "def"), Is.EqualTo(false));
    }

    private static readonly object[] OrderingWithNullCases = {
        new object?[] { typeof(object), null, typeof(object), new object() },
        new object?[] { typeof(object), new object(), typeof(object), null },
        new object?[] { typeof(int?), 5, typeof(object), null },
    };

    [TestCaseSource(nameof(OrderingWithNullCases))]
    public void OrderingComparisonWithNullIsAnError(Type leftType, object? left, Type rightType, object? right) {
        Assert.That(
            () => Compare(ExpressionType.LessThan, leftType, left, rightType, right),
            Throws.TypeOf<TargetInvocationException>().With.InnerException.TypeOf<ArgumentTypeException>()
        );
    }

    private static DynamicMetaObject SetThroughType(DefaultBinder binder, Type type, string name) {
        var tracker = MemberTracker.FromMemberInfo(type);

        return binder.SetMember(
            name,
            new DynamicMetaObject(Expression.Constant(tracker), BindingRestrictions.Empty, tracker),
            new DynamicMetaObject(Expression.Constant(5), BindingRestrictions.Empty, 5)
        );
    }

    private static object Evaluate(DynamicMetaObject result) {
        return Expression.Lambda<Func<object>>(AstUtils.Convert(result.Expression, typeof(object))).Compile()();
    }

    private static object? Compare(ExpressionType op, Type leftType, object? left, Type rightType, object? right) {
        var x = Expression.Parameter(leftType, "x");
        var y = Expression.Parameter(rightType, "y");

        var result = new DefaultBinder().DoOperation(
            op,
            new DynamicMetaObject(x, BindingRestrictions.Empty, left!), // null is a valid value despite the annotation
            new DynamicMetaObject(y, BindingRestrictions.Empty, right!) // null is a valid value despite the annotation
        );

        Assert.That(Expression.Lambda(result.Restrictions.ToExpression(), x, y).Compile().DynamicInvoke(left, right), Is.True);
        return Expression.Lambda(AstUtils.Convert(result.Expression, typeof(object)), x, y).Compile().DynamicInvoke(left, right);
    }

    public sealed class Sample {
        public int InstanceField;

        internal int InternalField = 1;

        public int InstanceProperty { get; set; }

        public static int StaticProperty { get; set; }
    }

    public struct SampleStruct {
        public int InstanceField;
    }

    private sealed class PrivateBinder : DefaultBinder {
        public override bool PrivateBinding => true;
    }
}
