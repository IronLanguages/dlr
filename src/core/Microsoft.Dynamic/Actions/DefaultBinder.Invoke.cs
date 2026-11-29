// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Dynamic;
using System.Linq.Expressions;
using System.Reflection;

using Microsoft.Scripting.Actions.Calls;
using Microsoft.Scripting.Generation;
using Microsoft.Scripting.Runtime;
using Microsoft.Scripting.Utils;
using AstUtils = Microsoft.Scripting.Ast.Utils;

namespace Microsoft.Scripting.Actions {

    public partial class DefaultBinder : ActionBinder {
        // TODO: Rename Call to Invoke, obsolete Call
        // TODO: Invoke overloads should also take CallInfo objects to simplify use for languages which don't need CallSignature features.

        /// <summary>
        /// Provides default binding for performing a call on the specified meta objects.
        /// </summary>
        /// <param name="signature">The signature describing the call</param>
        /// <param name="target">The meta object to be called.</param>
        /// <param name="args">
        /// Additional meta objects are the parameters for the call as specified by the CallSignature in the CallAction.
        /// </param>
        /// <returns>A MetaObject representing the call or the error.</returns>
        public DynamicMetaObject Call(CallSignature signature, DynamicMetaObject target, params DynamicMetaObject[] args) {
            return Call(signature, new DefaultOverloadResolverFactory(this), target, args);
        }
        
        /// <summary>
        /// Provides default binding for performing a call on the specified meta objects.
        /// </summary>
        /// <param name="signature">The signature describing the call</param>
        /// <param name="target">The meta object to be called.</param>
        /// <param name="args">
        /// Additional meta objects are the parameters for the call as specified by the CallSignature in the CallAction.
        /// </param>
        /// <param name="resolverFactory">Overload resolver factory.</param>
        /// <returns>A MetaObject representing the call or the error.</returns>
        public DynamicMetaObject Call(CallSignature signature, OverloadResolverFactory resolverFactory, DynamicMetaObject target, params DynamicMetaObject[] args) {
            return Call(signature, null, resolverFactory, target, args);
        }

        /// <summary>
        /// Provides default binding for performing a call on the specified meta objects.
        /// </summary>
        /// <param name="signature">The signature describing the call</param>
        /// <param name="target">The meta object to be called.</param>
        /// <param name="args">
        /// Additional meta objects are the parameters for the call as specified by the CallSignature in the CallAction.
        /// </param>
        /// <param name="resolverFactory">Overload resolver factory.</param>
        /// <param name="errorSuggestion">The result should the object be uncallable.</param>
        /// <returns>A MetaObject representing the call or the error.</returns>
        public DynamicMetaObject Call(CallSignature signature, DynamicMetaObject? errorSuggestion, OverloadResolverFactory resolverFactory, DynamicMetaObject target, params DynamicMetaObject[] args) {
            ContractUtils.RequiresNotNullItems(args, nameof(args));
            ContractUtils.RequiresNotNull(resolverFactory, nameof(resolverFactory));

            TargetInfo? targetInfo = GetTargetInfo(target, args);

            if (targetInfo is not null) {
                // we're calling a well-known MethodBase
                DynamicMetaObject res = MakeMetaMethodCall(signature, resolverFactory, targetInfo);
                if (res.Expression.Type.IsValueType) {
                    res = new DynamicMetaObject(
                        AstUtils.Convert(res.Expression, typeof(object)),
                        res.Restrictions
                    );
                }

                return res;
            }

            // we can't call this object
            return errorSuggestion ?? MakeCannotCallRule(target, target.GetLimitType());
        }

        #region Method Call Rule

        private DynamicMetaObject MakeMetaMethodCall(CallSignature signature, OverloadResolverFactory resolverFactory, TargetInfo targetInfo) {
            BindingRestrictions restrictions = BindingRestrictions.Combine(targetInfo.Arguments).Merge(targetInfo.Restrictions);
            if (targetInfo.Instance is not null) {
                restrictions = targetInfo.Instance.Restrictions.Merge(restrictions);
            }

            DynamicMetaObject[] args;
            CallTypes callType;
            if (targetInfo.Instance is not null) {
                args = ArrayUtils.Insert(targetInfo.Instance, targetInfo.Arguments);
                callType = CallTypes.ImplicitInstance;
            } else {
                args = targetInfo.Arguments;
                callType = CallTypes.None;
            }

            return CallMethod(resolverFactory.CreateOverloadResolver(args, signature, callType), targetInfo.Targets, restrictions);
        }

        #endregion

        #region Target acquisition

        /// <summary>
        /// Gets a TargetInfo object for performing a call on this object.  
        /// 
        /// If this object is a delegate we bind to the Invoke method.
        /// If this object is a MemberGroup or MethodGroup we bind to the methods in the member group.
        /// If this object is a RuntimeBoundMemberTracker we bind to the methods with the bound instance.
        /// If the underlying type has defined an operator Call method we'll bind to that method.
        /// </summary>
        private TargetInfo? GetTargetInfo(DynamicMetaObject target, DynamicMetaObject[] args) {
            Debug.Assert(target.HasValue);
            object? objTarget = target.Value;

            return
                TryGetDelegateTargets(target, args, objTarget as Delegate) ??
                TryGetMemberGroupTargets(target, args, objTarget as MemberGroup) ??
                TryGetMethodGroupTargets(target, args, objTarget as MethodGroup) ??
                TryGetBoundMemberTargets(target, args, objTarget as RuntimeBoundMemberTracker) ??
                TryGetObsoleteBoundMemberTargets(target, args, objTarget as BoundMemberTracker) ??
                TryGetOperatorTargets(target, args, target);
        }

        /// <summary>
        /// Binds to the methods in a method group.
        /// </summary>
        private static TargetInfo? TryGetMethodGroupTargets(DynamicMetaObject target, DynamicMetaObject[] args, MethodGroup? mthgrp) {
            if (mthgrp is null)
                return null;

            List<MethodBase> foundTargets = new List<MethodBase>();
            foreach (MethodTracker mt in mthgrp.Methods) {
                foundTargets.Add(mt.Method);
            }

            return new TargetInfo(null, ArrayUtils.Insert(target, args), BindingRestrictions.GetInstanceRestriction(target.Expression, mthgrp), foundTargets.ToArray());
        }

        /// <summary>
        /// Binds to the methods in a member group.  
        /// 
        /// TODO: We should really only have either MemberGroup or MethodGroup, not both.
        /// </summary>
        private static TargetInfo? TryGetMemberGroupTargets(DynamicMetaObject target, DynamicMetaObject[] args, MemberGroup? mg) {
            if (mg is null)
                return null;

            List<MethodInfo> foundTargets = new List<MethodInfo>();
            foreach (MemberTracker mt in mg) {
                if (mt.MemberType == TrackerTypes.Method) {
                    foundTargets.Add(((MethodTracker)mt).Method);
                }
            }

            MethodBase[] targets = foundTargets.ToArray();
            return new TargetInfo(null, ArrayUtils.Insert(target, args), targets);
        }

        /// <summary>
        /// Binds to the RuntimeBoundMemberTracker and uses the instance in the tracker and restricts
        /// based upon the object instance type.
        /// </summary>
        private static TargetInfo? TryGetBoundMemberTargets(DynamicMetaObject self, DynamicMetaObject[] args, RuntimeBoundMemberTracker? bmt) {
            if (bmt is null) {
                return null;
            }

            Expression tracker = Expression.Convert(self.Expression, typeof(RuntimeBoundMemberTracker));
            return MakeBoundMemberTargets(
                self,
                args,
                bmt.BoundTo,
                Expression.Property(tracker, typeof(RuntimeBoundMemberTracker).GetDeclaredProperty(nameof(RuntimeBoundMemberTracker.BoundTo))!),
                bmt.Instance,
                Expression.Property(tracker, typeof(RuntimeBoundMemberTracker).GetDeclaredProperty(nameof(RuntimeBoundMemberTracker.Instance))!)
            );
        }

        /// <summary>
        /// Binds to a BoundMemberTracker created over a run-time instance object with the obsolete constructor,
        /// in the same way as to a RuntimeBoundMemberTracker.
        /// </summary>
        private static TargetInfo? TryGetObsoleteBoundMemberTargets(DynamicMetaObject self, DynamicMetaObject[] args, BoundMemberTracker? bmt) {
            if (bmt is null) {
                return null;
            }

            Debug.Assert(bmt.Instance is null); // should be null for trackers that leak to user code

            Expression tracker = Expression.Convert(self.Expression, typeof(BoundMemberTracker));
#pragma warning disable CS0618 // Type or member is obsolete
            return MakeBoundMemberTargets(
                self,
                args,
                bmt.BoundTo,
                Expression.Property(tracker, typeof(BoundMemberTracker).GetDeclaredProperty(nameof(BoundMemberTracker.BoundTo))!),
                bmt.ObjectInstance,
                Expression.Property(tracker, typeof(BoundMemberTracker).GetDeclaredProperty(nameof(BoundMemberTracker.ObjectInstance))!)
            );
#pragma warning restore CS0618
        }

        /// <summary>
        /// Binds to the methods of a member bound to a run-time instance object.
        ///
        /// The expressions read the bound member and the instance from the tracker that self evaluates to.
        /// </summary>
        private static TargetInfo MakeBoundMemberTargets(DynamicMetaObject self, DynamicMetaObject[] args, MemberTracker boundTo, Expression boundToExpression, object? instanceValue, Expression instanceExpression) {
            MethodBase[] targets;
            Type declaringType = boundTo.DeclaringType ?? throw new InvalidOperationException("Expected a bound member declared on a type.");

            // instance is pulled from the tracker and restricted to the correct type.
            DynamicMetaObject instance = new DynamicMetaObject(
                AstUtils.Convert(instanceExpression, declaringType),
                self.Restrictions
            ).Restrict(CompilerHelpers.GetType(instanceValue));

            // we also add a restriction to make sure we're going to the same bound member
            BindingRestrictions restrictions = BindingRestrictions.GetExpressionRestriction(
                Expression.Equal(boundToExpression, AstUtils.Constant(boundTo))
            );

            switch (boundTo.MemberType) {
                case TrackerTypes.MethodGroup:
                    targets = ((MethodGroup)boundTo).GetMethodBases();
                    break;
                case TrackerTypes.Method:
                    targets = new MethodBase[] { ((MethodTracker)boundTo).Method };
                    break;
                default:
                    throw new InvalidOperationException(); // nothing else binds yet
            }

            return new TargetInfo(instance, args, restrictions, targets);
        }

        /// <summary>
        /// Binds to the Invoke method on a delegate if this is a delegate type.
        /// </summary>
        private static TargetInfo? TryGetDelegateTargets(DynamicMetaObject target, DynamicMetaObject[] args, Delegate? d) {
            if (d is not null) {
                return new TargetInfo(target, args, d.GetType().GetMethod("Invoke")!); // every delegate type has Invoke
            }
            return null;
        }

        /// <summary>
        /// Attempts to bind to an operator Call method.
        /// </summary>
        private TargetInfo? TryGetOperatorTargets(DynamicMetaObject self, DynamicMetaObject[] args, object target) {
            Type targetType = CompilerHelpers.GetType(target);

            MemberGroup callMembers = GetMember(MemberRequestKind.Invoke, targetType, "Call");
            List<MethodBase> callTargets = new List<MethodBase>();
            foreach (MemberTracker mi in callMembers) {
                if (mi.MemberType == TrackerTypes.Method) {
                    MethodInfo method = ((MethodTracker)mi).Method;
                    if (method.IsSpecialName) {
                        callTargets.Add(method);
                    }
                }
            }

            if (callTargets.Count > 0) {
                return new TargetInfo(null, ArrayUtils.Insert(self, args), callTargets.ToArray());
            }

            return null;
        }

        #endregion

        #region Error support

        private DynamicMetaObject MakeCannotCallRule(DynamicMetaObject self, Type type) {
            return MakeError(
                ErrorInfo.FromException(
                    Expression.New(
                        typeof(ArgumentTypeException).GetConstructor(new Type[] { typeof(string) })!, // ArgumentTypeException(string)
                        AstUtils.Constant(GetTypeName(type) + " is not callable")
                    )
                ),
                self.Restrictions.Merge(BindingRestrictionsHelpers.GetRuntimeTypeRestriction(self.Expression, type)),
                typeof(object)
            );
        }

        #endregion

        /// <summary>
        /// Encapsulates information about the target of the call.  This includes an implicit instance for the call,
        /// the methods that we'll be calling as well as any restrictions required to perform the call.
        /// </summary>
        private sealed class TargetInfo {
            public readonly DynamicMetaObject? Instance;
            public readonly DynamicMetaObject[] Arguments;
            public readonly MethodBase[] Targets;
            public readonly BindingRestrictions Restrictions;

            public TargetInfo(DynamicMetaObject? instance, DynamicMetaObject[] arguments, params MethodBase[] args) :
                this(instance, arguments, BindingRestrictions.Empty, args) {
            }

            public TargetInfo(DynamicMetaObject? instance, DynamicMetaObject[] arguments, BindingRestrictions restrictions, params MethodBase[] targets) {
                Assert.NotNullItems(targets);
                Assert.NotNull(restrictions);

                Instance = instance;
                Arguments = arguments;
                Targets = targets;
                Restrictions = restrictions;
            }
        }
    }
}
