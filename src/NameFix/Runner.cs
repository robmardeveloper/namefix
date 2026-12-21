using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Text;

namespace NameFix;

public sealed record Violation(DocumentId DocumentId, string File, int Line, int Start, string OldName, Diagnostic Diagnostic)
{
    public int Start { get; set; } = Start;
}

public sealed record Outcome(string File, int Line, string OldName, string? NewName, string? Skipped);

public static class Runner
{
    public static async Task<int> RunAsync(Options options)
    {
        var parts = RoslynParts.Load();
        using var workspace = MSBuildWorkspace.Create();
        var loadErrors = new List<string>();
        workspace.RegisterWorkspaceFailedHandler(e =>
        {
            loadErrors.Add(e.Diagnostic.Kind + ": " + e.Diagnostic.Message);
        });

        Console.WriteLine($"Loading {options.Path}");
        var original = await OpenAsync(workspace, options.Path);
        foreach (var e in loadErrors.Distinct()) Console.WriteLine("  load warning: " + e);

        var root = Path.GetDirectoryName(options.Path)!;
        var errorsBefore = await CompileErrorsAsync(original);
        var broken = errorsBefore.Where(kv => kv.Value > 0).ToList();
        if (broken.Count > 0 && !options.AllowErrors)
        {
            // With unresolved references Roslyn cannot see every use of a symbol, so a rename could miss some.
            Console.WriteLine($"{broken.Count} projects do not compile as loaded ({broken.Sum(kv => kv.Value)} errors), for example "
                + string.Join(", ", broken.Take(3).Select(kv => kv.Key.Split(' ')[0])) + ".");
            Console.WriteLine("Run 'dotnet restore' and make sure the solution builds, then try again (or pass --allow-errors).");
            return 1;
        }
        var violations = await FindViolationsAsync(original, parts, root);
        Console.WriteLine($"Found {violations.Count} naming rule violations in {CSharpProjects(original).Count()} C# projects.");
        if (violations.Count == 0) return 0;

        var (solution, outcomes) = await FixAsync(original, violations, parts, options);

        var errorsAfter = await CompileErrorsAsync(solution);
        var remaining = await FindViolationsAsync(solution, parts, root);
        Report(outcomes, remaining, errorsBefore, errorsAfter, options);

        if (!SameErrors(errorsBefore, errorsAfter))
        {
            Console.WriteLine("The renamed code does not compile like the original. Nothing was written.");
            return 1;
        }

        if (!options.DryRun && outcomes.Any(o => o.NewName is not null))
        {
            if (!workspace.TryApplyChanges(solution)) throw new InvalidOperationException("Could not write the changes to disk.");
            Console.WriteLine("Changes written.");
        }
        else if (options.DryRun)
        {
            Console.WriteLine("Dry run: nothing was written.");
        }

        return remaining.Count == 0 ? 0 : 2;
    }

    static async Task<Solution> OpenAsync(MSBuildWorkspace workspace, string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".sln" or ".slnx") return await workspace.OpenSolutionAsync(path);
        if (ext == ".csproj") return (await workspace.OpenProjectAsync(path)).Solution;
        throw new ArgumentException("Expected a .sln, .slnx or .csproj file.");
    }

    static IEnumerable<Project> CSharpProjects(Solution solution) =>
        solution.Projects.Where(p => p.Language == LanguageNames.CSharp);

    public static async Task<List<Violation>> FindViolationsAsync(Solution solution, RoslynParts parts, string root)
    {
        var result = new List<Violation>();
        foreach (var project in CSharpProjects(solution))
        {
            var compilation = await project.GetCompilationAsync();
            if (compilation is null) continue;
            var diagnostics = await compilation.WithAnalyzers(parts.Analyzers, project.AnalyzerOptions).GetAnalyzerDiagnosticsAsync();
            foreach (var d in diagnostics)
            {
                if (d.Id != RoslynParts.DiagnosticId || d.IsSuppressed || !d.Location.IsInSource) continue;
                var document = solution.GetDocument(d.Location.SourceTree);
                if (document is null) continue;
                var text = await document.GetTextAsync();
                var line = d.Location.GetLineSpan().StartLinePosition.Line + 1;
                result.Add(new Violation(document.Id, Relative(root, document.FilePath), line,
                    d.Location.SourceSpan.Start, text.ToString(d.Location.SourceSpan), d));
            }
        }
        // The same declaration can be reported once per project that compiles the file (linked files, multi-targeting).
        return result
            .GroupBy(v => (v.File, v.Start))
            .Select(g => g.First())
            .OrderBy(v => v.File, StringComparer.Ordinal).ThenBy(v => v.Start)
            .ToList();
    }

    static async Task<(Solution, List<Outcome>)> FixAsync(Solution solution, List<Violation> violations, RoslynParts parts, Options options)
    {
        var outcomes = new List<Outcome>();
        var pending = violations.ToList();
        for (var i = 0; i < pending.Count; i++)
        {
            var v = pending[i];
            var (changed, newName, skipped) = await TryRenameAsync(solution, v, parts.Fixer, options.IncludePublic);
            if (changed is null)
            {
                outcomes.Add(new Outcome(v.File, v.Line, v.OldName, null, skipped));
                if (options.Verbose) Console.WriteLine($"  skip {v.File}:{v.Line} {v.OldName}: {skipped}");
                continue;
            }

            await ShiftPendingAsync(solution, changed, pending, i + 1);
            solution = changed;
            outcomes.Add(new Outcome(v.File, v.Line, v.OldName, newName, null));
            if (options.Verbose) Console.WriteLine($"  {v.File}:{v.Line} {v.OldName} -> {newName}");
        }
        return (solution, outcomes);
    }

    static readonly Regex QuotedName = new("'([^']+)'", RegexOptions.Compiled);

    static async Task<(Solution? Changed, string? NewName, string? Skipped)> TryRenameAsync(Solution solution, Violation v, CodeFixProvider fixer, bool includePublic)
    {
        var document = solution.GetDocument(v.DocumentId);
        if (document is null) return (null, null, "document not found");
        var tree = await document.GetSyntaxTreeAsync();
        var root = await tree!.GetRootAsync();
        var token = root.FindToken(v.Start);
        if (token.ValueText != v.OldName)
        {
            // Renamed already together with another symbol, for example an override with its base.
            return (null, null, "already renamed with a related symbol");
        }

        var model = await document.GetSemanticModelAsync();
        var declared = DeclaredSymbol(model!, token);
        if (declared is not null && !includePublic && IsPublicSurface(declared))
        {
            // Public names can be read by serializers, reflection, bindings or other code outside the solution.
            return (null, null, "public or protected, may be serialized or used outside the solution (--include-public to rename)");
        }

        var diagnostic = Diagnostic.Create(v.Diagnostic.Descriptor, Location.Create(tree, token.Span), v.Diagnostic.Properties);
        var actions = new List<CodeAction>();
        await fixer.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (a, _) => actions.Add(a), CancellationToken.None));
        var action = actions.SelectMany(Flatten).FirstOrDefault();
        if (action is null) return (null, null, "Roslyn offers no fix for this name");

        var newName = QuotedName.Match(action.Title) is { Success: true } m ? m.Groups[1].Value : null;
        var operations = await action.GetOperationsAsync(CancellationToken.None);
        var changed = operations.OfType<ApplyChangesOperation>().FirstOrDefault()?.ChangedSolution;
        if (changed is null && newName is not null && declared is not null)
        {
            changed = await Renamer.RenameSymbolAsync(solution, declared, new SymbolRenameOptions(), newName);
        }
        if (changed is null) return (null, null, "the fix produced no change");

        newName = await NameAtAsync(solution, changed, v.DocumentId, token.SpanStart) ?? newName;
        var newErrors = await NewErrorsAsync(solution, changed);
        if (newErrors is not null) return (null, null, $"'{newName}' would not compile: {newErrors}");
        return (changed, newName ?? "?", null);
    }

    /// <summary>True when the name is visible outside its own type: declared public or protected,
    /// or a parameter of such a method (callers can use it as a named argument).</summary>
    public static bool IsPublicSurface(ISymbol symbol)
    {
        switch (symbol)
        {
            case ILocalSymbol or IRangeVariableSymbol or ILabelSymbol:
                return false;
            case IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction }:
                return false;
            case IParameterSymbol or ITypeParameterSymbol:
                return symbol.ContainingSymbol is { } owner && IsPublicSurface(owner);
        }
        return symbol.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal;
    }

    static IEnumerable<CodeAction> Flatten(CodeAction action) =>
        action.NestedActions.IsDefaultOrEmpty ? [action] : action.NestedActions.SelectMany(Flatten);

    static ISymbol? DeclaredSymbol(SemanticModel model, SyntaxToken token)
    {
        for (var node = token.Parent; node is not null; node = node.Parent)
        {
            var symbol = model.GetDeclaredSymbol(node);
            if (symbol is not null && symbol.Name == token.ValueText) return symbol;
        }
        return null;
    }

    /// <summary>First compile error that the rename adds in the documents it touched, or null if there is none.</summary>
    static async Task<string?> NewErrorsAsync(Solution before, Solution after)
    {
        foreach (var projectChanges in after.GetChanges(before).GetProjectChanges())
        {
            foreach (var id in projectChanges.GetChangedDocuments())
            {
                var oldErrors = await DocumentErrorsAsync(before.GetDocument(id));
                var newErrors = await DocumentErrorsAsync(after.GetDocument(id));
                foreach (var e in newErrors)
                {
                    if (oldErrors.TryGetValue(e.Key, out var n) && n >= e.Value) continue;
                    return e.Key;
                }
            }
        }
        return null;
    }

    static async Task<Dictionary<string, int>> DocumentErrorsAsync(Document? document)
    {
        var result = new Dictionary<string, int>();
        if (document is null) return result;
        var model = await document.GetSemanticModelAsync();
        foreach (var d in model!.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error))
        {
            var key = d.Id + " " + d.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            result[key] = result.GetValueOrDefault(key) + 1;
        }
        return result;
    }

    /// <summary>Moves the start of the violations still to fix past the text the rename changed.</summary>
    static async Task ShiftPendingAsync(Solution before, Solution after, List<Violation> pending, int from)
    {
        var shifts = await ChangesAsync(before, after);
        for (var i = from; i < pending.Count; i++)
        {
            if (shifts.TryGetValue(pending[i].DocumentId, out var changes))
                pending[i].Start = Shift(pending[i].Start, changes);
        }
    }

    /// <summary>Token-level changes per document (a plain text diff can merge two renames into one block).</summary>
    static async Task<Dictionary<DocumentId, List<TextChange>>> ChangesAsync(Solution before, Solution after)
    {
        var result = new Dictionary<DocumentId, List<TextChange>>();
        foreach (var projectChanges in after.GetChanges(before).GetProjectChanges())
        {
            foreach (var id in projectChanges.GetChangedDocuments())
            {
                var changes = await after.GetDocument(id)!.GetTextChangesAsync(before.GetDocument(id)!);
                result[id] = changes.OrderBy(c => c.Span.Start).ToList();
            }
        }
        return result;
    }

    static int Shift(int position, List<TextChange> changes)
    {
        var delta = 0;
        foreach (var c in changes)
        {
            if (c.Span.End <= position && !(c.Span.Length == 0 && c.Span.Start == position))
                delta += (c.NewText?.Length ?? 0) - c.Span.Length;
        }
        return position + delta;
    }

    static async Task<string?> NameAtAsync(Solution before, Solution after, DocumentId id, int start)
    {
        var changes = await ChangesAsync(before, after);
        var position = changes.TryGetValue(id, out var c) ? Shift(start, c) : start;
        var root = await after.GetDocument(id)!.GetSyntaxRootAsync();
        return root!.FindToken(position).ValueText;
    }

    public static async Task<Dictionary<string, int>> CompileErrorsAsync(Solution solution)
    {
        var result = new Dictionary<string, int>();
        foreach (var project in CSharpProjects(solution))
        {
            var compilation = await project.GetCompilationAsync();
            var errors = compilation?.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList() ?? [];
            result[project.Name + " " + project.Id.Id] = errors.Count;
            if (Environment.GetEnvironmentVariable("NAMEFIX_ERRORS") == "1" && errors.Count > 0)
            {
                Console.WriteLine($"  {project.Name}: {errors.Count} errors, {project.MetadataReferences.Count} references, {project.Documents.Count()} documents");
                foreach (var g in errors.GroupBy(e => e.Id).OrderByDescending(g => g.Count()).Take(3))
                    Console.WriteLine($"    {g.Count()} {g.Key} {g.First().GetMessage(System.Globalization.CultureInfo.InvariantCulture)}");
            }
        }
        return result;
    }

    static bool SameErrors(Dictionary<string, int> a, Dictionary<string, int> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var n) && n == kv.Value);

    static void Report(List<Outcome> outcomes, List<Violation> remaining, Dictionary<string, int> before,
        Dictionary<string, int> after, Options options)
    {
        var renamed = outcomes.Where(o => o.NewName is not null).ToList();
        var skipped = outcomes.Where(o => o.Skipped is not null).ToList();

        Console.WriteLine();
        Console.WriteLine($"Renamed ({renamed.Count}):");
        foreach (var o in renamed) Console.WriteLine($"  {o.File}:{o.Line}  {o.OldName} -> {o.NewName}");
        if (skipped.Count > 0)
        {
            Console.WriteLine($"Not renamed ({skipped.Count}):");
            foreach (var o in skipped) Console.WriteLine($"  {o.File}:{o.Line}  {o.OldName}: {o.Skipped}");
        }
        if (remaining.Count > 0)
        {
            Console.WriteLine($"Still breaking a naming rule ({remaining.Count}):");
            foreach (var v in remaining) Console.WriteLine($"  {v.File}:{v.Line}  {v.OldName}");
        }

        var total = (Dictionary<string, int> d) => d.Values.Sum();
        Console.WriteLine();
        Console.WriteLine($"Compile errors before: {total(before)}, after: {total(after)}"
            + (SameErrors(before, after) ? " (same in every project)" : " (DIFFERENT)"));
        _ = options;
    }

    static string Relative(string root, string? path) =>
        path is null ? "?" : Path.GetRelativePath(root, path).Replace('\\', '/');
}
