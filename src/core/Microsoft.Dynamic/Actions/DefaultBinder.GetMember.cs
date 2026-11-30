// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Diagnostics.CodeAnalysis;
using System.Dynamic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

using Microsoft.Scripting.Actions.Calls;
using Microsoft.Scripting.Runtime;
using Microsoft.Scripting.Utils;
using AstUtils = Microsoft.Scripting.Ast.Utils;

namespace Microsoft.Scripting.Actions {

    public partial class DefaultBinder : ActionBinder {
        /// <summary>
        /// Builds a MetaObject for performing a member get.  Supports all built-in .NET members, the OperatorMethod 
        /// GetBoundMember, and StrongBox instances.
        /// </summary>
        /// <param name="name">
        /// The name of the member to retrieve.  This name is not processed by the DefaultBinder and
        /// is instead handed off to the GetMember API which can do name mangling, case insensitive lookups, etc...
        /// </param>
        /// <param name="target">
        /// The MetaObject from which the member is retrieved.
        /// </param>
        /// <returns>
        /// Returns a DynamicMetaObject which represents the value that will be returned when the member is accessed.
        /// 
        /// The returned DynamicMetaObject may be strongly typed to a value type which needs boxing before being
        /// returned from a standard DLR GetMemberBinder.  The language is responsible for performing any boxing
        /// so that it has an opportunity to perform custom boxing.
        /// </returns>
        public DynamicMetaObject GetMember(string name, DynamicMetaObject target) {
            return GetMember(
                name,
                target,
                new DefaultOverloadResolverFactory(this),
                false,
                null
            );
        }

        /// <summary>
        /// Builds a MetaObject for performing a member get.  Supports all built-in .NET members, the OperatorMethod 
        /// GetBoundMember, and StrongBox instances.
        /// </summary>
        /// <param name="name">
        /// The name of the member to retrieve.  This name is not processed by the DefaultBinder and
        /// is instead handed off to the GetMember API which can do name mangling, case insensitive lookups, etc...
        /// </param>
        /// <param name="target">
        /// The MetaObject from which the member is retrieved.
        /// </param>
        /// <param name="resolverFactory">
        /// Provides overload resolution and method binding for any calls which need to be performed for the GetMember.
        /// </param>
        /// <returns>
        /// Returns a DynamicMetaObject which represents the value that will be returned when the member is accessed.
        /// 
        /// The returned DynamicMetaObject may be strongly typed to a value type which needs boxing before being
        /// returned from a standard DLR GetMemberBinder.  The language is responsible for performing any boxing
        /// so that it has an opportunity to perform custom boxing.
        /// </returns>
        public DynamicMetaObject GetMember(string name, DynamicMetaObject target, OverloadResolverFactory resolverFactory) {
            return GetMember(
                name,
                target,
                resolverFactory,
                false,
                null
            );
        }

        /// <summary>
        /// Builds a MetaObject for performing a member get.  Supports all built-in .NET members, the OperatorMethod 
        /// GetBoundMember, and StrongBox instances.
        /// </summary>
        /// <param name="name">
        /// The name of the member to retrieve.  This name is not processed by the DefaultBinder and
        /// is instead handed off to the GetMember API which can do name mangling, case insensitive lookups, etc...
        /// </param>
        /// <param name="target">
        /// The MetaObject from which the member is retrieved.
        /// </param>
        /// <param name="resolverFactory">
        /// An OverloadResolverFactory which can be used for performing overload resolution and method binding.
        /// </param>
        /// <param name="isNoThrow">
        /// True if the operation should return Operation.Failed on failure, false if it
        /// should return the exception produced by MakeMissingMemberError.
        /// </param>
        /// <param name="errorSuggestion">
        /// The meta object to be used if the get results in an error.
        /// </param>
        /// <returns>
        /// Returns a DynamicMetaObject which represents the value that will be returned when the member is accessed.
        /// 
        /// The returned DynamicMetaObject may be strongly typed to a value type which needs boxing before being
        /// returned from a standard DLR GetMemberBinder.  The language is responsible for performing any boxing
        /// so that it has an opportunity to perform custom boxing.
        /// </returns>
        public DynamicMetaObject GetMember(string name, DynamicMetaObject target, OverloadResolverFactory resolverFactory, bool isNoThrow, DynamicMetaObject? errorSuggestion) {
            ContractUtils.RequiresNotNull(name, nameof(name));
            ContractUtils.RequiresNotNull(target, nameof(target));
            ContractUtils.RequiresNotNull(resolverFactory, nameof(resolverFactory));

            return MakeGetMemberTarget(
                new GetMemberInfo(
                    name,
                    resolverFactory,
                    isNoThrow,
                    errorSuggestion
                ),
                target
            );
        }

        /// <summary>
        /// Builds a MetaObject for performing a member get.  Supports all built-in .NET members, the OperatorMethod 
        /// GetBoundMember, and StrongBox instances.
        /// </summary>
        /// <param name="name">
        /// The name of the member to retrieve.  This name is not processed by the DefaultBinder and
        /// is instead handed off to the GetMember API which can do name mangling, case insensitive lookups, etc...
        /// </param>
        /// <param name="target">
        /// The MetaObject from which the member is retrieved.
        /// </param>
        /// <param name="isNoThrow">
        /// True if the operation should return Operation.Failed on failure, false if it
        /// should return the exception produced by MakeMissingMemberError.
        /// </param>
        /// <param name="errorSuggestion">
        /// The meta object to be used if the get results in an error.
        /// </param>
        /// <returns>
        /// Returns a DynamicMetaObject which represents the value that will be returned when the member is accessed.
        /// 
        /// The returned DynamicMetaObject may be strongly typed to a value type which needs boxing before being
        /// returned from a standard DLR GetMemberBinder.  The language is responsible for performing any boxing
        /// so that it has an opportunity to perform custom boxing.
        /// </returns>
        public DynamicMetaObject GetMember(string name, DynamicMetaObject target, bool isNoThrow, DynamicMetaObject? errorSuggestion) {
            ContractUtils.RequiresNotNull(name, nameof(name));
            ContractUtils.RequiresNotNull(target, nameof(target));

            return MakeGetMemberTarget(
                new GetMemberInfo(
                    name,
                    new DefaultOverloadResolverFactory(this),
                    isNoThrow,
                    errorSuggestion
                ),
                target
            );
        }

        private DynamicMetaObject MakeGetMemberTarget(GetMemberInfo getMemInfo, DynamicMetaObject target) {
            Type targetType = target.GetLimitType();
            BindingRestrictions restrictions = target.Restrictions;
            DynamicMetaObject? self = target;
            target = target.Restrict(target.GetLimitType());

            // Specially recognized types: TypeTracker, NamespaceTracker, and StrongBox.  
            // TODO: TypeTracker and NamespaceTracker should technically be IDO's.
            MemberGroup members = MemberGroup.EmptyGroup;
            if (typeof(TypeTracker).IsAssignableFrom(targetType)) {
                restrictions = restrictions.Merge(
                    BindingRestrictions.GetInstanceRestriction(target.Expression, target.Value)
                );

                if (target.Value is not TypeGroup tg || tg.TryGetNonGenericType(out Type? _)) {
                    TypeTracker typeTracker = (TypeTracker?)target.Value ?? throw new InvalidOperationException("Expected a TypeTracker value.");
                    members = GetMember(MemberRequestKind.Get, typeTracker.Type, getMemInfo.Name);
                    if (members.Count > 0) {
                        // we have a member that's on the type associated w/ the tracker, return that...
                        targetType = typeTracker.Type;
                        self = null;
                    }
                }
            }

            if (members.Count == 0) {
                // Get the members
                members = GetMember(MemberRequestKind.Get, targetType, getMemInfo.Name);
            }

            if (members.Count == 0) {
                if (typeof(TypeTracker).IsAssignableFrom(targetType)) {
                    // Throws an exception if we don't have a non-generic type, and if we do report an error now.  This matches
                    // the rule version of the default binder but should probably be removed long term.
                    EnsureTrackerRepresentsNonGenericType((TypeTracker?)target.Value ?? throw new InvalidOperationException("Expected a TypeTracker value."));
                } else if (targetType.IsInterface) {
                    // all interfaces have object members
                    targetType = typeof(object);
                    members = GetMember(MemberRequestKind.Get, targetType, getMemInfo.Name);
                }
            }

            DynamicMetaObject? propSelf = self;
            // if lookup failed try the strong-box type if available.
            if (members.Count == 0 && typeof(IStrongBox).IsAssignableFrom(targetType) && propSelf is not null) {
                IStrongBox strongBox = (IStrongBox?)propSelf.Value ?? throw new InvalidOperationException("Expected an IStrongBox value.");
                // properties/fields need the direct value, methods hold onto the strong box.
                propSelf = new DynamicMetaObject(
                    Expression.Field(AstUtils.Convert(propSelf.Expression, targetType), targetType.GetInheritedFields("Value").First()),
                    propSelf.Restrictions,
                    strongBox.Value! // null is a valid value despite the annotation
                );

                targetType = targetType.GetGenericArguments()[0];

                members = GetMember(
                    MemberRequestKind.Get,
                    targetType,
                    getMemInfo.Name
                );
            }

            MakeBodyHelper(getMemInfo, self, propSelf, targetType, members);

            getMemInfo.Body.Restrictions = restrictions;
            return getMemInfo.Body.GetMetaObject(target);
        }

        private static Type EnsureTrackerRepresentsNonGenericType(TypeTracker tracker) {
            // might throw an exception
            return tracker.Type;
        }

        private void MakeBodyHelper(GetMemberInfo getMemInfo, DynamicMetaObject? self, DynamicMetaObject? propSelf, Type targetType, MemberGroup members) {
            if (propSelf is not null) { // null exactly when self is null
                MakeOperatorGetMemberBody(getMemInfo, propSelf, targetType, "GetCustomMember");
            }

            TrackerTypes memberType = GetMemberType(members, out Expression? error);

            if (error is null) {
                MakeSuccessfulMemberAccess(getMemInfo, self, propSelf, targetType, members, memberType);
            } else {
                getMemInfo.Body.FinishError(getMemInfo.ErrorSuggestion?.Expression ?? error);
            }
        }

        private void MakeSuccessfulMemberAccess(GetMemberInfo getMemInfo, DynamicMetaObject? self, DynamicMetaObject? propSelf, Type selfType, MemberGroup members, TrackerTypes memberType) {
            switch (memberType) {
                case TrackerTypes.TypeGroup:
                case TrackerTypes.Type:
                    MakeTypeBody(getMemInfo, selfType, members);
                    break;
                case TrackerTypes.Method:
                    // turn into a MethodGroup                    
                    MethodGroup methodGroup = ReflectionCache.GetMethodGroup(getMemInfo.Name, members)
                        ?? throw new InvalidOperationException("Expected at least one method.");
                    MakeGenericBodyWorker(getMemInfo, selfType, methodGroup, self);
                    break;
                case TrackerTypes.Event:
                case TrackerTypes.Field:
                case TrackerTypes.Property:
                case TrackerTypes.Constructor:
                case TrackerTypes.Custom:
                    MakeGenericBody(getMemInfo, selfType, members, propSelf);
                    break;
                case TrackerTypes.All:
                    // no members were found
                    if (propSelf is not null) { // null exactly when self is null
                        MakeOperatorGetMemberBody(getMemInfo, propSelf, selfType, "GetBoundMember");
                    }

                    MakeMissingMemberRuleForGet(getMemInfo, self, selfType);
                    break;
                default:
                    throw new InvalidOperationException(memberType.ToString());
            }
        }

        private void MakeGenericBody(GetMemberInfo getMemInfo, Type instanceType, MemberGroup members, DynamicMetaObject? instance) {
            MemberTracker bestMember = members[0];
            if (members.Count > 1) {
                // if we were given multiple members pick the member closest to the type...                
                Type? bestMemberDeclaringType = members[0].DeclaringType;

                for (int i = 1; i < members.Count; i++) {
                    Type? declaringType = members[i].DeclaringType;
                    if (!IsDeclaringTypeApplicableForType(instanceType, declaringType)) {
                        continue;
                    }

                    if (!IsDeclaringTypeApplicableForType(instanceType, bestMemberDeclaringType) ||
                        declaringType.IsSubclassOf(bestMemberDeclaringType)) {
                        bestMember = members[i];
                        bestMemberDeclaringType = declaringType;
                    }
                }
            }

            MakeGenericBodyWorker(getMemInfo, instanceType, bestMember, instance);
        }

        private static bool IsDeclaringTypeApplicableForType(Type type, [NotNullWhen(true)] Type? declaringType) {
            return declaringType is not null && (declaringType == type || type.IsSubclassOf(declaringType));
        }

        private void MakeTypeBody(GetMemberInfo getMemInfo, Type instanceType, MemberGroup members) {
            TypeTracker typeTracker = (TypeTracker)members[0];
            for (int i = 1; i < members.Count; i++) {
                typeTracker = TypeGroup.UpdateTypeEntity(typeTracker, (TypeTracker)members[i]);
            }

            getMemInfo.Body.FinishCondition(
                typeTracker.GetValue(getMemInfo.ResolutionFactory, this, instanceType)
                    ?? throw new InvalidOperationException($"The type tracker '{typeTracker.Name}' produced no value.")
            );
        }

        private void MakeGenericBodyWorker(GetMemberInfo getMemInfo, Type instanceType, MemberTracker tracker, DynamicMetaObject? instance) {
            if (instance is not null) {
                tracker = tracker.BindToInstance(instance);
            }

            DynamicMetaObject? val = tracker.GetValue(getMemInfo.ResolutionFactory, this, instanceType);

            if (val is not null) {
                getMemInfo.Body.FinishCondition(val);
            } else {
                ErrorInfo ei = tracker.GetError(this, instanceType)
                    ?? throw new InvalidOperationException($"The member tracker '{tracker.Name}' produced neither a value nor an error.");
                if (ei.Kind != ErrorInfoKind.Success && getMemInfo.IsNoThrow) {
                    getMemInfo.Body.FinishError(MakeOperationFailed());
                } else {
                    getMemInfo.Body.FinishError(MakeError(ei, typeof(object)));
                }
            }
        }

        /// <summary> if a member-injector is defined-on or registered-for this type call it </summary>
        private void MakeOperatorGetMemberBody(GetMemberInfo getMemInfo, DynamicMetaObject instance, Type instanceType, string name) {
            MethodInfo? getMem = GetMethod(instanceType, name);
            if (getMem is not null) {
                ParameterExpression tmp = Expression.Variable(typeof(object), "getVal");
                getMemInfo.Body.AddVariable(tmp);

                getMemInfo.Body.AddCondition(
                    Expression.NotEqual(
                        Expression.Assign(
                            tmp,
                            MakeCallExpression(
                                getMemInfo.ResolutionFactory,
                                getMem,
                                new DynamicMetaObject(
                                    Expression.Convert(instance.Expression, instanceType),
                                    instance.Restrictions,
                                    instance.Value! // null is a valid value despite the annotation
                                ),
                                new DynamicMetaObject(
                                    Expression.Constant(getMemInfo.Name),
                                    BindingRestrictions.Empty,
                                    getMemInfo.Name
                                )
                            ).Expression
                        ),
                        MakeOperationFailed()
                    ),
                    tmp
                );
            }
        }

        private void MakeMissingMemberRuleForGet(GetMemberInfo getMemInfo, DynamicMetaObject? self, Type type) {
            if (getMemInfo.ErrorSuggestion is not null) {
                getMemInfo.Body.FinishError(getMemInfo.ErrorSuggestion.Expression);
            } else if (getMemInfo.IsNoThrow) {
                getMemInfo.Body.FinishError(MakeOperationFailed());
            } else {
                getMemInfo.Body.FinishError(
                    MakeError(MakeMissingMemberError(type, self, getMemInfo.Name), typeof(object))
                );
            }
        }

        private static MemberExpression MakeOperationFailed() {
            return Expression.Field(null, typeof(OperationFailed).GetDeclaredField(nameof(OperationFailed.Value))!);
        }

        /// <summary>
        /// Helper class for flowing information about the GetMember request.
        /// </summary>
        private sealed class GetMemberInfo {
            public readonly string Name;
            public readonly OverloadResolverFactory ResolutionFactory;
            public readonly bool IsNoThrow;
            public readonly ConditionalBuilder Body = new();
            public readonly DynamicMetaObject? ErrorSuggestion;

            public GetMemberInfo(string name, OverloadResolverFactory resolutionFactory, bool noThrow, DynamicMetaObject? errorSuggestion) {
                Name = name;
                ResolutionFactory = resolutionFactory;
                IsNoThrow = noThrow;
                ErrorSuggestion = errorSuggestion;
            }
        }
    }
}
