// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Microsoft.Scripting.Interpreter {
    /// <summary>
    /// The methods of object which Nullable&lt;T&gt; overrides, so that they can be called on a null T?.
    /// </summary>
    /// <remarks>
    /// The interpreter represents a null T? as a null reference, and any other value as a boxed T.
    /// </remarks>
    internal static class NullableObjectMethods {
        internal static bool TryGetReplacement(MethodInfo method, [NotNullWhen(true)] out MethodInfo? replacement) {
            replacement = null;
            if (method.DeclaringType == typeof(object) || method.DeclaringType == typeof(ValueType)) {
                string? name = method.Name switch {
                    nameof(object.ToString) => nameof(ToStringOrEmpty),
                    nameof(object.GetHashCode) => nameof(GetHashCodeOrZero),
                    nameof(object.Equals) => nameof(EqualsOrBothNull),
                    _ => null
                };
                if (name is not null) {
                    replacement = typeof(NullableObjectMethods).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
                }
            }
            return replacement is not null;
        }

        private static string? ToStringOrEmpty(object? value) => value is null ? "" : value.ToString();

        private static int GetHashCodeOrZero(object? value) => value?.GetHashCode() ?? 0;

        private static bool EqualsOrBothNull(object? value, object? other) => value?.Equals(other) ?? other is null;
    }
}
