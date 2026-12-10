// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;

using Microsoft.Scripting.Utils;

namespace Microsoft.Scripting.Hosting.Shell {

    [Serializable]
    public class ConsoleOptions {
        private string[] _remainingArgs;

        public bool AutoIndent { get; set; }

        public bool HandleExceptions { get; set; } = true;

        public bool TabCompletion { get; set; }

        public bool ColorfulConsole { get; set; }

        /// <summary>
        /// If ColorfulConsole is used, indicate preference for using a color scheme for a console with a dark background.
        /// Value <c>null</c> means no preference (use autodetect if possible).
        /// </summary>
        public bool? DarkConsole { get; set; }

        public bool PrintUsage { get; set; }

        /// <summary>
        /// Literal script command given using -c option
        /// </summary>
        public string? Command { get; set; }

        /// <summary>
        /// Filename to execute passed on the command line options.
        /// </summary>
        public string? FileName { get; set; }

        /// <summary>
        /// Only print the version of the script interpreter and exit
        /// </summary>
        public bool PrintVersion { get; set; }

        public bool Exit { get; set; }

        public int AutoIndentSize { get; set; } = 4;

        /// <summary>
        /// Gets or sets the remaining command line arguments after parsing known options.
        /// </summary>
        [Obsolete("Use RemainingArgsList instead.")]
        public string[] RemainingArgs {
            get => _remainingArgs;
            set => _remainingArgs = value;
        }

        /// <summary>
        /// Gets or sets the remaining command line arguments as a list after parsing known options.
        /// When setting, the list will be copied into the internal array.
        /// </summary>
        public IReadOnlyList<string> RemainingArgsList {
            get => _remainingArgs;
            set => _remainingArgs = [..value];
        }

        public bool Introspection { get; set; }

        public bool IsMta { get; set; }

#if FEATURE_REMOTING
        public string? RemoteRuntimeChannel { get; set; }
#endif

        public ConsoleOptions() {
            _remainingArgs = [];
        }

        protected ConsoleOptions(ConsoleOptions options) {
            ContractUtils.RequiresNotNull(options, nameof(options));

            Command = options.Command;
            FileName = options.FileName;
            PrintVersion = options.PrintVersion;
            Exit = options.Exit;
            AutoIndentSize = options.AutoIndentSize;
            _remainingArgs = [..options._remainingArgs];
            Introspection = options.Introspection;
            AutoIndent = options.AutoIndent;
            HandleExceptions = options.HandleExceptions;
            TabCompletion = options.TabCompletion;
            ColorfulConsole = options.ColorfulConsole;
            DarkConsole = options.DarkConsole;
            PrintUsage = options.PrintUsage;
            IsMta = options.IsMta;
#if FEATURE_REMOTING
            RemoteRuntimeChannel = options.RemoteRuntimeChannel;
#endif
        }
    }
}
