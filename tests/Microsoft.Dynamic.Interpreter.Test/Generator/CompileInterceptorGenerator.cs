using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Microsoft.Dynamic.Interpreter.Test.Generator
{
    // Intercepts the upstream tests' LambdaExpression.Compile(bool) / Expression<T>.Compile(bool) calls
    // and routes them to DlrCompile, so the upstream sources can be used unmodified.
    // Any reference to those methods that can't be intercepted is an error: it would silently test the BCL.
    [Generator]
    public sealed class CompileInterceptorGenerator : IIncrementalGenerator
    {
        private enum Kind { NonGeneric, Generic, NotInterceptable }

        private static readonly DiagnosticDescriptor NotInterceptable = new(
            "DLRTEST001",
            "Compile(bool) reference not intercepted",
            "'{0}' is not a direct call, so it can't be intercepted and would use the BCL instead of the DLR interpreter",
            "Usage",
            DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var references = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is IdentifierNameSyntax { Identifier.ValueText: "Compile" },
                static (ctx, ct) => Transform(ctx, ct))
                .Where(static r => r is not null)
                .Select(static (r, _) => r!.Value)
                .Collect();

            context.RegisterSourceOutput(references, Emit);
        }

        private static (Kind Kind, int Version, string Data, Location Location)? Transform(GeneratorSyntaxContext ctx, CancellationToken ct)
        {
            var name = (IdentifierNameSyntax)ctx.Node;
            var info = ctx.SemanticModel.GetSymbolInfo(name, ct);
            var method = (info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) as IMethodSymbol;
            if (method is null || method.IsStatic || method.Parameters.Length != 1 || method.Parameters[0].Type.SpecialType != SpecialType.System_Boolean) return null;

            Kind kind;
            switch (method.ContainingType.OriginalDefinition.ToDisplayString())
            {
                case "System.Linq.Expressions.LambdaExpression": kind = Kind.NonGeneric; break;
                case "System.Linq.Expressions.Expression<TDelegate>": kind = Kind.Generic; break;
                default: return null;
            }

            SyntaxNode callee = name.Parent is MemberAccessExpressionSyntax ma && ma.Name == name ? ma : name;
            if (callee.Parent is InvocationExpressionSyntax invocation && invocation.Expression == callee
                && ctx.SemanticModel.GetInterceptableLocation(invocation, ct) is { } location)
            {
                return (kind, location.Version, location.Data, name.GetLocation());
            }

            return (Kind.NotInterceptable, 0, callee.ToString(), name.GetLocation());
        }

        private static void Emit(SourceProductionContext context, ImmutableArray<(Kind Kind, int Version, string Data, Location Location)> references)
        {
            foreach (var r in references.Where(r => r.Kind == Kind.NotInterceptable))
                context.ReportDiagnostic(Diagnostic.Create(NotInterceptable, r.Location, r.Data));

            var sb = new StringBuilder();
            sb.AppendLine("""
                namespace System.Runtime.CompilerServices
                {
                    [global::System.AttributeUsage(global::System.AttributeTargets.Method, AllowMultiple = true)]
                    file sealed class InterceptsLocationAttribute : global::System.Attribute
                    {
                        public InterceptsLocationAttribute(int version, string data) { }
                    }
                }

                namespace Microsoft.Dynamic.Interpreter.Test
                {
                    file static class CompileInterceptors
                    {
                """);

            AppendAttributes(sb, references, Kind.NonGeneric);
            sb.AppendLine("""
                        public static global::System.Delegate Compile(this global::System.Linq.Expressions.LambdaExpression lambda, bool useInterpreter)
                            => global::Microsoft.Dynamic.Interpreter.Test.DlrCompile.Compile(lambda, useInterpreter);

                """);

            AppendAttributes(sb, references, Kind.Generic);
            sb.AppendLine("""
                        public static TDelegate CompileGeneric<TDelegate>(this global::System.Linq.Expressions.Expression<TDelegate> lambda, bool useInterpreter)
                            => global::Microsoft.Dynamic.Interpreter.Test.DlrCompile.Compile(lambda, useInterpreter);
                    }
                }
                """);

            context.AddSource("CompileInterceptors.g.cs", sb.ToString());
        }

        private static void AppendAttributes(StringBuilder sb, ImmutableArray<(Kind Kind, int Version, string Data, Location Location)> references, Kind kind)
        {
            foreach (var r in references.Where(r => r.Kind == kind))
                sb.AppendLine($"        [global::System.Runtime.CompilerServices.InterceptsLocation({r.Version}, \"{r.Data}\")]");
        }
    }
}
