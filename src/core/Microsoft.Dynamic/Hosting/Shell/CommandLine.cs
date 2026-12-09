// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Threading;
using Microsoft.Scripting.Hosting.Providers;
using Microsoft.Scripting.Runtime;
using Microsoft.Scripting.Utils;

namespace Microsoft.Scripting.Hosting.Shell {
    /// <summary>
    /// Command line hosting service.
    /// </summary>
    public class CommandLine {
        private LanguageContext? _language;
        private IConsole? _console;
        private ConsoleOptions? _options;
        private ScriptScope? _scope;
        private ScriptEngine? _engine;
        private ICommandDispatcher? _commandDispatcher;
        private int? _terminatingExitCode;
        private int _exitCode = 1;

        protected IConsole Console { get { return _console ?? throw NotRunning(); } }
        protected ConsoleOptions Options { get { return _options ?? throw NotRunning(); } }
        protected ScriptEngine Engine { get { return _engine ?? throw NotRunning(); } }
        public ScriptScope? ScriptScope { get { return _scope; } protected set { _scope = value; } }
        public int ExitCode { get { return _exitCode; } protected set { _exitCode = value; } }

        /// <summary>
        /// Scope is not remotable, and this only works in the same AppDomain.
        /// </summary>
        [DisallowNull]
        protected Scope? Scope {
            get {
                if (_scope is null) {
                    return null;
                }
                return HostingHelpers.GetScope(_scope); 
            }
            set {
                _scope = HostingHelpers.CreateScriptScope(Engine, value);
            }
        }
        
        protected LanguageContext Language {
            get {
                // LanguageContext is not remotable, and this only works in the same AppDomain.
                _language ??= HostingHelpers.GetLanguageContext(Engine);
                return _language;
            }
        }

        private ScriptScope CurrentScope { get { return _scope ?? throw new InvalidOperationException("The command line has no scope."); } }

        private static InvalidOperationException NotRunning() {
            return new InvalidOperationException("The command line is not running.");
        }

        internal static InvalidOperationException NoExceptionOperations() {
            return new InvalidOperationException("The engine does not provide exception operations.");
        }

        protected virtual string Prompt { get { return ">>> "; } }
        public virtual string PromptContinuation { get { return "... "; } }
        protected virtual string? Logo { get { return null; } }

        protected virtual void Initialize() {
            _commandDispatcher ??= CreateCommandDispatcher();
        }

        protected virtual Scope CreateScope() {
            return new Scope();
        }

        protected virtual ICommandDispatcher CreateCommandDispatcher() {
            return new SimpleCommandDispatcher();
        }

        public virtual void Terminate(int exitCode) {
            // The default implementation just sets a flag. Derived types can support better termination
            _terminatingExitCode = exitCode;
        }

        /// <summary>
        /// Executes the comand line - depending upon the options provided we will
        /// either run a single file, a single command, or enter the interactive loop.
        /// </summary>
        public void Run(ScriptEngine engine, IConsole console, ConsoleOptions options) {
            ContractUtils.RequiresNotNull(engine, nameof(engine));
            ContractUtils.RequiresNotNull(console, nameof(console));
            ContractUtils.RequiresNotNull(options, nameof(options));

            _engine = engine;
            _options = options;
            _console = console;

            Initialize();

            try {
                _exitCode = Run();

#if FEATURE_EXCEPTION_STATE
            } catch (System.Threading.ThreadAbortException tae) {
                if (tae.ExceptionState is KeyboardInterruptException) {
#pragma warning disable SYSLIB0006 // Type or member is obsolete
                    Thread.ResetAbort();
#pragma warning restore SYSLIB0006 // Type or member is obsolete
                    _exitCode = -1;
                } else {
                    throw;
                }
#endif
            } finally {
                Shutdown();
                _engine = null;
                _options = null;
                _console = null;
            }
        }

        /// <summary>
        /// Runs the command line.  Languages can override this to provide custom behavior other than:
        ///     1. Running a single command
        ///     2. Running a file
        ///     3. Entering the interactive console loop.
        /// </summary>
        /// <returns></returns>
        protected virtual int Run() {
            int result;

            if (Options.Command is not null) {
                result = RunCommand(Options.Command);
            } else if (Options.FileName is not null) {
                result = RunFile(Options.FileName);
            } else {
                return RunInteractive();
            }

            if (Options.Introspection) {
                return RunInteractiveLoop();
            }

            return result;
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
        protected virtual void Shutdown() {
            try {
                Engine.Runtime.Shutdown();
            } catch (Exception e) {
                UnhandledException(e);
            }
        }

        protected virtual int RunFile(string fileName) {
            return RunFile(Engine.CreateScriptSourceFromFile(fileName));
        }

        protected virtual int RunCommand(string command) {
            return RunFile(Engine.CreateScriptSourceFromString(command, SourceCodeKind.Statements));
        }

        /// <summary>
        /// Runs the specified filename
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
        protected virtual int RunFile(ScriptSource source) {
            int result = 1;

            if (Options.HandleExceptions) {
                try {
                    result = source.ExecuteProgram();
                } catch (Exception e) {
                    UnhandledException(e);
                }
            } else {
                result = source.ExecuteProgram();
            }

            return result;
        }

        protected void PrintLogo() {
            if (Logo is not null) {
                Console.Write(Logo, Style.Out);
            }
        }

        #region Interactivity

        /// <summary>
        /// Starts the interactive loop.  Performs any initialization necessary before
        /// starting the loop and then calls RunInteractiveLoop to start the loop.
        /// 
        /// Returns the exit code when the interactive loop is completed.
        /// </summary>
        protected virtual int RunInteractive() {
            PrintLogo();
            return RunInteractiveLoop();
        }

        /// <summary>
        /// Runs the interactive loop.  Repeatedly parse and run interactive actions
        /// until an exit code is received.  If any exceptions are unhandled displays
        /// them to the console
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
        protected virtual int RunInteractiveLoop() {
            _scope ??= Engine.CreateScope();

#if FEATURE_REMOTING
            string? remoteRuntimeChannel = Options.RemoteRuntimeChannel;
            if (remoteRuntimeChannel is not null) {
                // Publish the ScriptScope so that the host can use it
                Remote.RemoteRuntimeServer.StartServer(remoteRuntimeChannel, _scope);
                return 0;
            }
#endif
            int? res = null;

            do {
                if (Options.HandleExceptions) {
                    try {
                        res = TryInteractiveAction();
#if !FEATURE_PROCESS
                    } catch (ExitProcessException e) {
                        res = e.ExitCode;
#endif
                    }  catch (Exception e) {
                        if (CommandLine.IsFatalException(e)) {
                            // Some exceptions are too dangerous to try to catch
                            throw;
                        }

                        // There should be no unhandled exceptions in the interactive session
                        // We catch all (most) exceptions here, and just display it,
                        // and keep on going
                        UnhandledException(e);
                    }
                } else {
                    res = TryInteractiveAction();
                }

            } while (res is null);

            return res.Value;
        }

        internal static bool IsFatalException(Exception e) {
            if (e is ThreadAbortException tae) {
#if !FEATURE_EXCEPTION_STATE
                return true;
#else
                if ((tae.ExceptionState as KeyboardInterruptException) is null) {
                    return true;
                }
#endif
            }
            return false;
        }

        protected virtual void UnhandledException(Exception e) {
            ExceptionOperations exceptionOperations = Engine.GetService<ExceptionOperations>() ?? throw NoExceptionOperations();
            Console.WriteLine(exceptionOperations.FormatException(e), Style.Error);
        }

        /// <summary>
        /// Attempts to run a single interaction and handle any language-specific
        /// exceptions.  Base classes can override this and call the base implementation
        /// surrounded with their own exception handling.
        /// 
        /// Returns null if successful and execution should continue, or an exit code.
        /// </summary>
        protected virtual int? TryInteractiveAction() {
            int? result = null;

            try {
                result = RunOneInteraction();
#if !FEATURE_EXCEPTION_STATE
            } catch (ThreadAbortException) {
#else
            } catch (ThreadAbortException tae) {
                if (tae.ExceptionState is KeyboardInterruptException pki) {
                    UnhandledException(tae);
#pragma warning disable SYSLIB0006 // Type or member is obsolete
                    Thread.ResetAbort();
#pragma warning restore SYSLIB0006 // Type or member is obsolete
                } else {
                    throw;
                }
#endif
            }

            return result;
        }

        /// <summary>
        /// Parses a single interactive command or a set of statements and executes it.
        /// 
        /// Returns null if successful and execution should continue, or the appropiate exit code.
        /// 
        /// We check if the code read is an interactive command or statements is by checking for NewLine
        /// If the code contains NewLine, it's a set of statements (most probably from SendToConsole)
        /// If the code does not contain a NewLine, it's an interactive command typed by the user at the prompt
        /// </summary>
        private int? RunOneInteraction() {
            string? s = ReadStatement(out bool continueInteraction);

            if (continueInteraction == false) {
                return _terminatingExitCode ?? 0;
            }

            if (s is null || s.Length == 0) {
                // Is it an empty line?
                Console.Write(String.Empty, Style.Out);
                return null;
            }

            ExecuteCommand(s);
            return null;
        }

        protected virtual void ExecuteCommand(string command) {
            ExecuteCommand(Engine.CreateScriptSourceFromString(command, SourceCodeKind.InteractiveCode));
        }

        protected object? ExecuteCommand(ScriptSource source) {
            ErrorListener errorListener = new ErrorSinkProxyListener(ErrorSink);
            CompiledCode compiledCode = source.Compile(Engine.GetCompilerOptions(CurrentScope), errorListener)
                ?? throw new InvalidOperationException("The command could not be compiled.");
            ICommandDispatcher commandDispatcher = _commandDispatcher ?? throw new InvalidOperationException("The command line has not been initialized.");
            return commandDispatcher.Execute(compiledCode, CurrentScope);
        }

        protected virtual ErrorSink ErrorSink {
            get { return ErrorSink.Default; }
        }

        /// <summary>
        /// Private helper function to see if we should treat the current input as a blank link.
        /// 
        /// We do this if we only have auto-indent text.
        /// </summary>
        private static bool TreatAsBlankLine(string line, int autoIndentSize) {
            if (line.Length == 0) return true;
            if (autoIndentSize != 0 && line.Trim().Length == 0 && line.Length == autoIndentSize) {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Read a statement, which can potentially be a multiple-line statement suite (like a class declaration).
        /// </summary>
        /// <param name="continueInteraction">Should the console session continue, or did the user indicate 
        /// that it should be terminated?</param>
        /// <returns>Expression to evaluate. null for empty input</returns>
        protected string? ReadStatement(out bool continueInteraction) {
            StringBuilder b = new StringBuilder();
            int autoIndentSize = 0;

            Console.Write(Prompt, Style.Prompt);

            while (true) {
                string? line = ReadLine(autoIndentSize);
                continueInteraction = true;

                if (line is null || (_terminatingExitCode is not null)) {
                    continueInteraction = false;
                    return null;
                }

                bool allowIncompleteStatement = TreatAsBlankLine(line, autoIndentSize);
                b.Append(line);
                // Note that this does not use Environment.NewLine because some languages (eg. Python) only
                // recognize \n as a line terminator.
                b.Append("\n");

                string code = b.ToString();

                var props = GetCommandProperties(code);
                if (SourceCodePropertiesUtils.IsCompleteOrInvalid(props, allowIncompleteStatement)) {
                    return props != ScriptCodeParseResult.Empty ? code : null;
                }

                if (Options.AutoIndent && Options.AutoIndentSize != 0) {
                    autoIndentSize = GetNextAutoIndentSize(code);
                }

                // Keep on reading input
                Console.Write(PromptContinuation, Style.Prompt);
            }
        }

        protected virtual ScriptCodeParseResult GetCommandProperties(string code) {
            ScriptSource command = Engine.CreateScriptSourceFromString(code, SourceCodeKind.InteractiveCode);
            return command.GetCodeProperties(Engine.GetCompilerOptions(CurrentScope));
        }

        /// <summary>
        /// Gets the next level for auto-indentation
        /// </summary>
        protected virtual int GetNextAutoIndentSize(string text) {
            return 0;
        }

        protected virtual string? ReadLine(int autoIndentSize) {
            return Console.ReadLine(autoIndentSize);
        }

        protected internal virtual TextWriter GetOutputWriter(bool isErrorOutput) {
            return isErrorOutput ? System.Console.Error : System.Console.Out;
        }

        //private static DynamicSite<object, IList<string>>  _memberCompletionSite =
        //    new DynamicSite<object, IList<string>>(OldDoOperationAction.Make(Operators.GetMemberNames));

        public IList<string> GetMemberNames(string code) {
            object? value = Engine.CreateScriptSourceFromString(code, SourceCodeKind.Expression).Execute(CurrentScope);
            return Engine.Operations.GetMemberNames(value);
            // TODO: why doesn't this work ???
            //return _memberCompletionSite.Invoke(new CodeContext(_scope, _engine), value);
        }

        public virtual IList<string> GetGlobals(string name) {
            List<string> res = new List<string>();
            foreach (string scopeName in CurrentScope.GetVariableNames()) {
                if (scopeName.StartsWith(name, StringComparison.Ordinal)) {
                    res.Add(scopeName);
                }
            }

            return res;
        }

        #endregion

        private sealed class SimpleCommandDispatcher : ICommandDispatcher {
            public object? Execute(CompiledCode compiledCode, ScriptScope scope) {
                return compiledCode.Execute(scope);
            }
        }
    }

}
