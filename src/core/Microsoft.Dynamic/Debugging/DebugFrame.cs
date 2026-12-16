// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

using Microsoft.Scripting.Debugging.CompilerServices;
using Microsoft.Scripting.Runtime;

namespace Microsoft.Scripting.Debugging {
    [DebuggerDisplay("FunctionInfo = {_funcInfo.Name}, CurrentSequencePointIndex = {CurrentSequencePointIndex}")]
    public sealed class DebugFrame {
        private FunctionInfo _funcInfo;
        private Exception? _thrownException;
        private IRuntimeVariables? _liftedLocals;
        private IDebuggableGenerator? _generator;
        private int _lastKnownGeneratorYieldMarker = Int32.MaxValue;
        private bool _inTraceBack;
        private bool _inGeneratorLoop;
        private bool _forceToGeneratorLoop;
        private readonly Dictionary<IList<VariableInfo>, ScopeData> _variables;

        // Symbol used to set "$exception" variable when exceptions are thrown
        private const string _exceptionVariableSymbol = "$debugException";

        internal DebugFrame(
            DebugThread thread,
            FunctionInfo funcInfo) {
            Thread = thread;
            _funcInfo = funcInfo;
            _variables = new  Dictionary<IList<VariableInfo>, ScopeData>();
        }

        internal DebugFrame(
            DebugThread thread,
            FunctionInfo funcInfo,
            IRuntimeVariables liftedLocals,
            int frameOrder)
            : this(thread, funcInfo) {
            _liftedLocals = liftedLocals;
            StackDepth = frameOrder;
        }

        /// <summary>
        ///   Creates the frame of code that runs in a generator of its own, which keeps the frame's location.
        /// </summary>
        /// <remarks>
        ///   Unlike a synchronous frame, which switches to a generator only to change its location, such a frame is in its generator loop
        ///   from the start: the generator reports its location, and changing the location is up to the generator. Used for traced async
        ///   bodies, which run in their state machine (see <see cref="TracingStateMachine"/>).
        /// </remarks>
        internal DebugFrame(
            DebugThread thread,
            FunctionInfo funcInfo,
            IRuntimeVariables liftedLocals,
            int frameOrder,
            IDebuggableGenerator generator)
            : this(thread, funcInfo, liftedLocals, frameOrder) {
            _generator = generator;
            _inGeneratorLoop = true;
        }

        #region Internal members

        /// <summary>
        /// Thread
        /// </summary>
        internal DebugThread Thread { get; }

        /// <summary>
        /// FrameOrder
        /// </summary>
        internal int StackDepth { get; set; }

        /// <summary>
        /// Variables
        /// </summary>
        internal VariableInfo[] Variables {
            get {
                ScopeData scopeData = CurrentScopeData;
                VariableInfo[]? variables;
                if (_thrownException is null) {
                    variables = scopeData.VarInfos;
                } else {
                    variables = scopeData.VarInfosWithException;
                }
                if (variables is null) {
                    List<VariableInfo> visibleInfos = new List<VariableInfo>();

                    // Add parameters
                    foreach (VariableInfo varInfo in _funcInfo.Variables) {
                        if (varInfo.IsParameter && !varInfo.Hidden) {
                            visibleInfos.Add(varInfo);
                        }
                    }

                    // Add locals
                    foreach (VariableInfo varInfo in LocalsInCurrentScope) {
                        if (!varInfo.Hidden) {
                            visibleInfos.Add(varInfo);
                        }
                    }

                    List<VariableInfo> visibleInfosWithException = new List<VariableInfo>(visibleInfos);
                    visibleInfosWithException.Add(new VariableInfo(_exceptionVariableSymbol, typeof(Exception), false, false, false));

                    scopeData.VarInfos = visibleInfos.ToArray();
                    scopeData.VarInfosWithException = visibleInfosWithException.ToArray();

                    variables = _thrownException is null ? scopeData.VarInfos : scopeData.VarInfosWithException;
                }

                return variables;
            }
        }

        /// <summary>
        /// CurrentSequencePointIndex
        /// </summary>
        internal int CurrentSequencePointIndex {
            get {
                int debugMarker = CurrentLocationCookie;
                if (debugMarker >= _funcInfo.SequencePoints.Length) {
                    Debug.Assert(false, "DebugMarker doesn't match any location");
                    debugMarker = 0;
                }

                return debugMarker;
            }
            set {
                if (value < 0 || value >= _funcInfo.SequencePoints.Length) {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }

                // The location can only be changed in leaf frames which are inside trace events
                if (!_inTraceBack) {
                    Debug.Assert(false, "frame not in trace event");
                    throw new InvalidOperationException(ErrorStrings.JumpNotAllowedInNonLeafFrames);
                }

                bool needsGenerator = (value != CurrentLocationCookie || _thrownException is not null);

                // Remap to a generator if we're changing to a different location or if there's a thrown exception
                if (_generator is null && needsGenerator) {
                    RemapToGenerator(_funcInfo.Version);
                    Debug.Assert(_generator is not null);
                }

                // change location only if really needed
                if (value != CurrentLocationCookie) {
                    Utils.Assert.NotNull(_generator); // needsGenerator is true, so the frame has been remapped above
                    _generator.YieldMarkerLocation = value;
                }

                // Regardless of whether the location is changed or not, the pending
                // exception needs to be canceled.
                ThrownException = null;

                // If the current event is not coming from the generator loop,
                // we need to force it to go into the loop.
                if (!_inGeneratorLoop && needsGenerator)
                    _forceToGeneratorLoop = true;
            }
        }

        internal void RemapToLatestVersion() {
            RemapToGenerator(Int32.MaxValue);

            // Force to generator loop
            if (!_inGeneratorLoop)
                _forceToGeneratorLoop = true;
        }

        internal FunctionInfo FunctionInfo {
            get {
                return _funcInfo;
            }
        }

        internal Exception? ThrownException {
            get { return _thrownException; }
            set {
                if (_thrownException is not null && value is null) {
                    _thrownException = null;
                    GetLocalsScope().Remove(_exceptionVariableSymbol);
                } else if (value is not null && !GetLocalsScope().ContainsKey(_exceptionVariableSymbol)) {
                    _thrownException = value;
                    GetLocalsScope()[_exceptionVariableSymbol] = _thrownException;
                }
            }
        }

        internal IDebuggableGenerator? Generator {
            get { return _generator; }
        }

        internal bool IsInTraceback {
            get { return _inTraceBack; }
            set { _inTraceBack = value; }
        }

        internal bool InGeneratorLoop {
            get { return _inGeneratorLoop; }
            set { _inGeneratorLoop = value; }
        }

        internal bool ForceSwitchToGeneratorLoop {
            get { return _forceToGeneratorLoop; }
            set { _forceToGeneratorLoop = value; }
        }

        internal DebugContext DebugContext {
            get { return Thread.DebugContext; }
        }

        internal int CurrentLocationCookie {
            get {
                Debug.Assert(_generator is not null || _liftedLocals is IDebugRuntimeVariables);
                return (_generator is null ? ((IDebugRuntimeVariables?)_liftedLocals ?? throw new InvalidOperationException("The frame has neither a generator nor lifted locals.")).DebugMarker :
                    (_generator.YieldMarkerLocation != Int32.MaxValue ? _generator.YieldMarkerLocation : _lastKnownGeneratorYieldMarker));
            }
        }

        internal int LastKnownGeneratorYieldMarker {
            get { return _lastKnownGeneratorYieldMarker; }
            set { _lastKnownGeneratorYieldMarker = value; }
        }

        /// <summary>
        /// // This method is called from the generator to update the frame with generator's locals
        /// </summary>
        internal void ReplaceLiftedLocals(IRuntimeVariables liftedLocals) {
            Debug.Assert(_liftedLocals is null || liftedLocals.Count >= _liftedLocals.Count);

            IRuntimeVariables? oldLiftecLocals = _liftedLocals;

            // Replace the list of IStrongBoxes with the new list
            _liftedLocals = liftedLocals;

            if (oldLiftecLocals is not null) {
                for (int i = 0; i < oldLiftecLocals.Count; i++) {
                    if (!_funcInfo.Variables[i].IsParameter && i < _liftedLocals.Count)
                        _liftedLocals[i] = oldLiftecLocals[i];
                }
            }

            // Null out scope/variable states to force creation of new ones
            _variables.Clear();
        }

        /// <summary>
        /// Remaps the frame's state to use the generator for execution.
        /// </summary>
        /// <param name="version">Int32.MaxValue to map to latest version</param>
        [MemberNotNull(nameof(_generator))]
        internal void RemapToGenerator(int version) {
            Debug.Assert(_generator is null || _funcInfo.Version != version);

            // Try to find the target FunctionInfo for the specified version
            FunctionInfo? targetFuncInfo = GetFunctionInfo(version);
            if (targetFuncInfo is null) {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorStrings.InvalidFunctionVersion, version));
            }

            // Create the new generator
            CreateGenerator(targetFuncInfo);

            // Run to the first yield point
            ((IEnumerator)_generator).MoveNext();
        }

        internal IDictionary<object, object?> GetLocalsScope() {
            ScopeData scopeData = CurrentScopeData;
            IDictionary<object, object?>? scope = scopeData.Scope;
            if (scope is null) {
                Utils.Assert.NotNull(_liftedLocals);

                List<string> visibleSymbols = new List<string>();
                List<VariableInfo> visibleLocals = new List<VariableInfo>();

                // Add parameters
                for (int i = 0; i < _funcInfo.Variables.Count; i++) {
                    if (_funcInfo.Variables[i].IsParameter && !_funcInfo.Variables[i].Hidden) {
                        visibleSymbols.Add(_funcInfo.Variables[i].Name);
                        visibleLocals.Add(_funcInfo.Variables[i]);
                    }
                }

                // Add locals
                foreach (VariableInfo varInfo in LocalsInCurrentScope) {
                    if (!varInfo.Hidden) {
                        visibleSymbols.Add(varInfo.Name);
                        visibleLocals.Add(varInfo);
                    }
                }

                IRuntimeVariables scopedLocals = new ScopedRuntimeVariables(visibleLocals, _liftedLocals);

                scope = new LocalsDictionary(scopedLocals, visibleSymbols.ToArray());

                scopeData.Scope = scope;
            }

            return scope;
        }

        #endregion

        #region Private helpers
        [MemberNotNull(nameof(_generator))]
        private void CreateGenerator(FunctionInfo targetFuncInfo) {
            Delegate generatorFactory = targetFuncInfo.GeneratorFactory ?? throw new InvalidOperationException("The frame cannot be remapped to a generator because its function has no generator factory.");
            object?[] paramValues = GetParamValuesForGenerator();
            MethodInfo invoke = generatorFactory.GetType().GetMethod("Invoke")!; // delegate types have an Invoke method
            _generator = (IDebuggableGenerator?)invoke.Invoke(generatorFactory, paramValues) ?? throw new InvalidOperationException("The generator factory returned no generator.");

            // Update funcInfo to the new version
            if (_funcInfo != targetFuncInfo) {
                _funcInfo = targetFuncInfo;
            }
        }

        private object?[] GetParamValuesForGenerator() {
            List<object?> paramValues = new List<object?>();

            // First parameter is frame
            paramValues.Add(this);

            for (int i = 0; i < _funcInfo.Variables.Count; i++) {
                if (_funcInfo.Variables[i].IsParameter) {
                    paramValues.Add((_liftedLocals ?? throw new InvalidOperationException("The frame has no lifted locals to take the parameter values from."))[i]);
                }
            }

            return paramValues.ToArray();
        }

        private FunctionInfo? GetFunctionInfo(int version) {
            if (version == _funcInfo.Version)
                return _funcInfo;

            FunctionInfo? funcInfo = _funcInfo;
            FunctionInfo? lastFuncInfo = null;
            while (funcInfo is not null) {
                if (funcInfo.Version == version) {
                    return funcInfo;
                }

                lastFuncInfo = funcInfo;

                if (version > funcInfo.Version) {
                    funcInfo = funcInfo.NextVersion;
                } else {
                    funcInfo = funcInfo.PreviousVersion;
                }
            }

            // if version is Int32.MaxValue return the latest factory
            if (version == Int32.MaxValue)
                return lastFuncInfo;

            return null;
        }

        private ScopeData CurrentScopeData {
            get {
                IList<VariableInfo>? scopedVars = CurrentLocationCookie < _funcInfo.VariableScopeMap.Length ? _funcInfo.VariableScopeMap[CurrentLocationCookie] : null;
                if (scopedVars is null) {
                    Debug.Assert(false, "DebugMarker doesn't match any scope");
                    scopedVars = _funcInfo.VariableScopeMap[0] ?? Array.Empty<VariableInfo>();
                }

                if (!_variables.TryGetValue(scopedVars, out ScopeData? scopeData)) {
                    scopeData = new ScopeData();
                    _variables.Add(scopedVars, scopeData);
                }

                return scopeData;
            }
        }

        private IList<VariableInfo> LocalsInCurrentScope {
            get {
                IList<VariableInfo>? locals = CurrentLocationCookie < _funcInfo.VariableScopeMap.Length ? _funcInfo.VariableScopeMap[CurrentLocationCookie] : null;
                if (locals is null) {
                    Debug.Assert(false, "DebugMarker doesn't match any scope");
                    locals = _funcInfo.VariableScopeMap[0] ?? Array.Empty<VariableInfo>();
                }

                return locals;
            }
        }

        #endregion

        private sealed class ScopeData {
            public VariableInfo[]? VarInfos;
            public VariableInfo[]? VarInfosWithException;
            public IDictionary<object, object?>? Scope;
        }
    }
}
