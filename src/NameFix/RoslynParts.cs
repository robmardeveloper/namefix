using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;

namespace NameFix;

/// <summary>
/// The naming rule analyzer and its code fix ship inside Roslyn's Features assemblies as internal types.
/// They are found by the diagnostic id they handle, so the rules are the same ones the IDE applies.
/// </summary>
public sealed class RoslynParts
{
    public const string DiagnosticId = "IDE1006";

    public required ImmutableArray<DiagnosticAnalyzer> Analyzers { get; init; }
    public required CodeFixProvider Fixer { get; init; }

    public static RoslynParts Load()
    {
        var assemblies = new[]
        {
            Assembly.Load("Microsoft.CodeAnalysis.Features"),
            Assembly.Load("Microsoft.CodeAnalysis.CSharp.Features"),
        };

        var analyzers = new List<DiagnosticAnalyzer>();
        CodeFixProvider? fixer = null;

        foreach (var type in assemblies.SelectMany(LoadableTypes))
        {
            if (type.IsAbstract || !type.Name.Contains("NamingStyle", StringComparison.Ordinal)) continue;

            if (typeof(DiagnosticAnalyzer).IsAssignableFrom(type)
                && Create(type) is DiagnosticAnalyzer analyzer
                && analyzer.SupportedDiagnostics.Any(d => d.Id == DiagnosticId)
                && IsForCSharp(type))
            {
                analyzers.Add(analyzer);
            }
            else if (typeof(CodeFixProvider).IsAssignableFrom(type)
                && Create(type) is CodeFixProvider provider
                && provider.FixableDiagnosticIds.Contains(DiagnosticId))
            {
                fixer ??= provider;
            }
        }

        if (analyzers.Count == 0) throw new InvalidOperationException("Roslyn's naming rule analyzer was not found.");
        if (fixer is null) throw new InvalidOperationException("Roslyn's naming rule code fix was not found.");
        return new RoslynParts { Analyzers = [.. analyzers], Fixer = fixer };
    }

    static bool IsForCSharp(Type type)
    {
        var attr = type.GetCustomAttribute<DiagnosticAnalyzerAttribute>();
        return attr is null || attr.Languages.Contains(Microsoft.CodeAnalysis.LanguageNames.CSharp);
    }

    static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t is not null)!; }
    }

    static object? Create(Type type)
    {
        try { return Activator.CreateInstance(type, nonPublic: true); }
        catch { return null; }
    }
}
