// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

using Microsoft.Scripting.Generation;
using Microsoft.Scripting.Runtime;
using Microsoft.Scripting.Utils;

namespace Microsoft.Scripting.Hosting.Shell {

    [Serializable]
    public class InvalidOptionException : Exception {
        public InvalidOptionException() { }
        public InvalidOptionException(string? message) : base(message) { }
        public InvalidOptionException(string? message, Exception? inner) : base(message, inner) { }

#if FEATURE_SERIALIZATION
        protected InvalidOptionException(SerializationInfo info, StreamingContext context) : base(info, context) { }
#endif
    }

    public abstract class OptionsParser {
        private ScriptRuntimeSetup? _runtimeSetup;
        private LanguageSetup? _languageSetup;
        private PlatformAdaptationLayer? _platform;

        private readonly List<string> _ignoredArgs = [];
        private string[]? _args;
        private int _current = -1;

        protected OptionsParser() {
        }

        public ScriptRuntimeSetup RuntimeSetup {
            get { return _runtimeSetup ?? throw new InvalidOperationException("No arguments are being parsed."); }
        }

        public LanguageSetup LanguageSetup {
            get { return _languageSetup ?? throw new InvalidOperationException("No arguments are being parsed."); }
        }

        public PlatformAdaptationLayer Platform {
            get { return _platform ?? throw new InvalidOperationException("No arguments are being parsed."); }
        }

        private string[] Args {
            get { return _args ?? throw new InvalidOperationException("No arguments are being parsed."); }
        }

        public abstract ConsoleOptions CommonConsoleOptions {
            get;
        }

        public IList<string> IgnoredArgs {
            get { return _ignoredArgs; }
        }

        /// <exception cref="InvalidOptionException">On error.</exception>
        public void Parse(string[] args, ScriptRuntimeSetup setup, LanguageSetup languageSetup, PlatformAdaptationLayer platform) {
            ContractUtils.RequiresNotNull(args, nameof(args));
            ContractUtils.RequiresNotNull(setup, nameof(setup));
            ContractUtils.RequiresNotNull(languageSetup, nameof(languageSetup));
            ContractUtils.RequiresNotNull(platform, nameof(platform));

            _args = args;
            _runtimeSetup = setup;
            _languageSetup = languageSetup;
            _platform = platform;
            _current = 0;
            try {
                BeforeParse();
                while (_current < args.Length) {
                    ParseArgument(args[_current++]);
                }
                AfterParse();
            } finally {
                _args = null;
                _runtimeSetup = null;
                _languageSetup = null;
                _platform = null;
                _current = -1;
            }
        }

        protected virtual void BeforeParse() {
            // nop
        }

        protected virtual void AfterParse() {
        }

        protected abstract void ParseArgument(string arg);

        protected void IgnoreRemainingArgs() {
            while (_current < Args.Length) {
                _ignoredArgs.Add(Args[_current++]);
            }
        }

        protected string[] PopRemainingArgs() {
            string[] result = ArrayUtils.ShiftLeft(Args, _current);
            _current = Args.Length;
            return result;
        }

        protected string PeekNextArg() {
            if (_current < Args.Length)
                return Args[_current];

            throw new InvalidOptionException($"Argument expected for the {(_current > 0 ? Args[_current - 1] : string.Empty)} option.");
        }

        protected string PopNextArg() {
            string result = PeekNextArg();
            _current++;
            return result;
        }

        protected void PushArgBack() {
            _current--;
        }

        protected static Exception InvalidOptionValue(string option, string value) {
            return new InvalidOptionException($"'{value}' is not a valid value for option '{option}'");
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Performance", "CA1814:PreferJaggedArraysOverMultidimensional")] // TODO: fix
        public abstract void GetHelp(out string? commandLine, out string[,]? options, out string[,]? environmentVariables, out string? comments);
    }

    public class OptionsParser<TConsoleOptions> : OptionsParser
        where TConsoleOptions : ConsoleOptions, new() {

        private TConsoleOptions? _consoleOptions;

#if FEATURE_REFEMIT && DEBUG
        private bool _saveAssemblies = false;
        private string? _assembliesDir = null;
#endif

        public TConsoleOptions ConsoleOptions {
            get {
                _consoleOptions ??= new TConsoleOptions();

                return _consoleOptions;
            }
            set {
                ContractUtils.RequiresNotNull(value, nameof(value));
                _consoleOptions = value;
            }
        }

        public sealed override ConsoleOptions CommonConsoleOptions {
            get { return ConsoleOptions; }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Maintainability", "CA1502:AvoidExcessiveComplexity")]
        protected override void ParseArgument(string arg) {
            ContractUtils.RequiresNotNull(arg, nameof(arg));

            // the following extension switches are in alphabetic order
            switch (arg) {
                case "-h":
                case "-help":
                case "-?":
                case "/?":
                    ConsoleOptions.PrintUsage = true;
                    ConsoleOptions.Exit = true;
                    IgnoreRemainingArgs();
                    break;

                case "-D":
                    RuntimeSetup.DebugMode = true;
                    break;

                case "-X:PrivateBinding":
                case "-X:PassExceptions":
                // TODO: #if !IRONPYTHON_WINDOW
                case "-X:TabCompletion":
                case "-X:AutoIndent":
                // #endif
#if DEBUG
#if FEATURE_REFEMIT
                case "-X:SaveAssemblies":
#endif
                case "-X:TrackPerformance":
#endif
                case "-X:Interpret":
                case "-X:NoAdaptiveCompilation":
                case "-X:ExceptionDetail":
                case "-X:ShowClrExceptions":
#if DEBUG
                case "-X:PerfStats":
#endif
                    // Option without argument
                    HandleImplementationSpecificOption(arg.Substring(3), null);
                    break;

#if DEBUG && FEATURE_REFEMIT
                case "-X:AssembliesDir":
#endif
                case "-X:CompilationThreshold":
#if FEATURE_REMOTING
                case "-X:" + Remote.RemoteRuntimeServer.RemoteRuntimeArg:
#endif
                    // Option with mandatory argument
                    HandleImplementationSpecificOption(arg.Substring(3), PopNextArg());
                    break;

                default:
                    string[] split = arg.Split(new[] { '=' }, 2);
                    switch (split[0]) {
                        case "-X:ColorfulConsole":
                            // Option with optional argument
                            HandleImplementationSpecificOption(split[0].Substring(3), split.Length > 1 ? split[1] : null);
                            break;
                        default:
                            ConsoleOptions.FileName = arg.Trim();
                            break;
                    }
                    break;
            }
        }

        protected virtual void HandleImplementationSpecificOption(string arg, string? val) {
            switch (arg) {
                case "PrivateBinding":
                    RuntimeSetup.PrivateBinding = true;
                    break;

                case "PassExceptions":
                    ConsoleOptions.HandleExceptions = false;
                    break;

                // TODO: #if !IRONPYTHON_WINDOW

                case "ColorfulConsole":
                    ConsoleOptions.ColorfulConsole = true;
                    ConsoleOptions.DarkConsole = val switch {
                        "dark" => true,
                        "light" => false,
                        null => null,
                        _ => throw new InvalidOptionException($"Argument for -X:{arg} option must be \"dark\" or \"light\".")
                    };
                    break;

                case "TabCompletion":
                    ConsoleOptions.TabCompletion = true;
                    break;

                case "AutoIndent":
                    ConsoleOptions.AutoIndent = true;
                    break;

                //#endif

#if DEBUG
#if FEATURE_REFEMIT

                case "AssembliesDir":
                    if (string.IsNullOrEmpty(val)) throw new InvalidOptionException($"Argument expected for the -X:{arg} option.");
                    _assembliesDir = val;
                    if (_saveAssemblies) {
                        Snippets.SetSaveAssemblies(true, _assembliesDir);
                    }
                    break;

                case "SaveAssemblies":
                    _saveAssemblies = true;
                    Snippets.SetSaveAssemblies(true, _assembliesDir);
                    break;
#endif

                case "TrackPerformance":
                    SetDlrOption(arg);
                    break;
#endif

                // TODO: remove
                case "Interpret":
                    LanguageSetup.Options["InterpretedMode"] = ScriptingRuntimeHelpers.True;
                    break;

                case "NoAdaptiveCompilation":
                    LanguageSetup.Options["NoAdaptiveCompilation"] = true;
                    break;

                case "CompilationThreshold":
                    int threshold;
                    if (!int.TryParse(val, out threshold)) {
                        throw new InvalidOptionException($"The argument for the -X:{arg} option must be an integer.");
                    }
                    LanguageSetup.Options["CompilationThreshold"] = threshold;
                    break;

                case "ExceptionDetail":
                case "ShowClrExceptions":
#if DEBUG
                case "PerfStats":
#endif
                    LanguageSetup.Options[arg] = ScriptingRuntimeHelpers.True;
                    break;

#if FEATURE_REMOTING
                case Remote.RemoteRuntimeServer.RemoteRuntimeArg:
                    if (string.IsNullOrEmpty(val)) throw new InvalidOptionException($"Argument expected for the -X:{arg} option.");
                    ConsoleOptions.RemoteRuntimeChannel = val;
                    break;
#endif
            }
        }

        internal static void SetDlrOption(string option) {
            SetDlrOption(option, "true");
        }

        // Note: this works because it runs before the compiler picks up the
        // environment variable
        internal static void SetDlrOption(string option, string value) {
            Environment.SetEnvironmentVariable("DLR_" + option, value);
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Performance", "CA1814:PreferJaggedArraysOverMultidimensional")] // TODO: fix
        public override void GetHelp(out string commandLine, out string[,] options, out string[,] environmentVariables, out string? comments) {
            commandLine = "[options] [file|- [arguments]]";

            options = new string[,] {
                { "-c cmd",                      "Program passed in as string (terminates option list)" },
                { "-h",                          "Display usage" },
                { "-i",                          "Inspect interactively after running script" }, // TODO: remove this? not handled by OptionsParser.ParseArgument
                { "-V",                          "Print the version number and exit" }, // TODO: remove this? not handled by OptionsParser.ParseArgument
                { "-D",                          "Enable application debugging" },

                { "-X:AutoIndent",               "Enable auto-indenting in the REPL loop" },
                { "-X:ExceptionDetail",          "Enable ExceptionDetail mode" },
                { "-X:NoAdaptiveCompilation",    "Disable adaptive compilation" },
                { "-X:CompilationThreshold",     "The number of iterations before the interpreter starts compiling" },
                { "-X:PassExceptions",           "Do not catch exceptions that are unhandled by script code" },
                { "-X:PrivateBinding",           "Enable binding to private members" },
                { "-X:ShowClrExceptions",        "Display CLS Exception information" },
                { "-X:TabCompletion",            "Enable TabCompletion mode" },
                { "-X:ColorfulConsole[=(dark|light)]",
                                                 "Enable ColorfulConsole (on dark or light background)" },
#if DEBUG
                { "-X:AssembliesDir <dir>",      "Set the directory for saving generated assemblies [debug only]" },
                { "-X:SaveAssemblies",           "Save generated assemblies [debug only]" },
                { "-X:TrackPerformance",         "Track performance sensitive areas [debug only]" },
                { "-X:PerfStats",                "Print performance stats when the process exists [debug only]" },
#if FEATURE_REMOTING
                { $"-X:{Remote.RemoteRuntimeServer.RemoteRuntimeArg} <channel_name>",
                                                 "Start a remoting server for a remote console session." },
#endif
#endif
            };

            environmentVariables = new string[0, 0];

            comments = null;
        }
    }
}
