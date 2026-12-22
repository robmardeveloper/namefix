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

public sealed record Outcome(string File, int Line, string OldName, string? NewName, string? Skipped)
{
    /// <summary>Places the rename could not update, for example reflection by name: a person has to check them.</summary>
    public List<Mention> Review { get; init; } = [];

    /// <summary>Skipped because another rename already covered this declaration (an override, the other part of a partial).</summary>
    public bool Covered { get; init; }
}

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
        // Restore reports vulnerable packages (NU1901-NU1904) as load failures, though the project loaded fine.
        var vulnerable = loadErrors.Distinct().Count(IsVulnerabilityWarning);
        foreach (var e in loadErrors.Distinct().Where(e => !IsVulnerabilityWarning(e))) Console.WriteLine("  load warning: " + e);
        if (vulnerable > 0) Console.WriteLine($"  {vulnerable} package vulnerability warnings from restore (NU1901-NU1904), not shown.");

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

        var index = await NameIndex.BuildAsync(original, root);
        var (solution, outcomes) = await FixAsync(original, violations, parts, index, options);

        var errorsAfter = await CompileErrorsAsync(solution);
        var remaining = await FindViolationsAsync(solution, parts, root);
        Report(outcomes, remaining, errorsBefore, errorsAfter, options);
        var review = outcomes.Count(o => o.NewName is not null && o.Review.Count > 0);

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

        return remaining.Count == 0 && review == 0 ? 0 : 2;
    }

    public static bool IsVulnerabilityWarning(string message) =>
        Regex.IsMatch(message, @"\bNU190[1-4]\b") || message.Contains("github.com/advisories/GHSA-", StringComparison.OrdinalIgnoreCase);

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

    static async Task<(Solution, List<Outcome>)> FixAsync(Solution solution, List<Violation> violations, RoslynParts parts, NameIndex index, Options options)
    {
        var outcomes = new List<Outcome>();
        var pending = violations.ToList();
        for (var i = 0; i < pending.Count; i++)
        {
            var v = pending[i];
            var (changed, newName, skipped, review) = await TryRenameAsync(solution, v, parts.Fixer, index, options.IncludePublic);
            if (changed is null)
            {
                outcomes.Add(new Outcome(v.File, v.Line, v.OldName, null, skipped) { Covered = skipped == AlreadyRenamed });
                if (options.Verbose) Console.WriteLine($"  skip {v.File}:{v.Line} {v.OldName}: {skipped}");
                continue;
            }

            await ShiftPendingAsync(solution, changed, pending, i + 1);
            solution = changed;
            outcomes.Add(new Outcome(v.File, v.Line, v.OldName, newName, null) { Review = review });
            if (options.Verbose) Console.WriteLine($"  {v.File}:{v.Line} {v.OldName} -> {newName}");
        }
        return (solution, outcomes);
    }

    static readonly Regex QuotedName = new("'([^']+)'", RegexOptions.Compiled);

    const string AlreadyRenamed = "already renamed with a related symbol";

    static async Task<(Solution? Changed, string? NewName, string? Skipped, List<Mention> Review)> TryRenameAsync(
        Solution solution, Violation v, CodeFixProvider fixer, NameIndex index, bool includePublic)
    {
        var (changed, newName, skipped, declared, start) = await RenameAsync(solution, v, fixer, index, includePublic);
        if (changed is null) return (null, null, skipped, []);

        var review = new List<Mention>();
        if (declared is not null)
        {
            review.AddRange(await index.UsesByNameAsync(solution, declared, v.OldName));
            if (!NameIndex.IsLocal(declared) && newName is not null)
            {
                var declarationStart = await ShiftedAsync(solution, changed, v.DocumentId, start);
                review.AddRange(await index.NameOfUsesAsync(solution, changed, v.OldName, newName, v.DocumentId, declarationStart));
            }
        }
        return (changed, newName ?? "?", null, review.Distinct().ToList());
    }

    static async Task<(Solution? Changed, string? NewName, string? Skipped, ISymbol? Declared, int Start)> RenameAsync(
        Solution solution, Violation v, CodeFixProvider fixer, NameIndex index, bool includePublic)
    {
        var document = solution.GetDocument(v.DocumentId);
        if (document is null) return (null, null, "document not found", null, 0);
        var tree = await document.GetSyntaxTreeAsync();
        var root = await tree!.GetRootAsync();
        var token = root.FindToken(v.Start);
        if (token.ValueText != v.OldName)
        {
            // Renamed already together with another symbol, for example an override with its base.
            return (null, null, AlreadyRenamed, null, 0);
        }

        var model = await document.GetSemanticModelAsync();
        var declared = DeclaredSymbol(model!, token);
        if (declared is not null && !includePublic && IsPublicSurface(declared))
        {
            // Public names can be read by serializers, reflection, bindings or other code outside the solution.
            return (null, null, "public or protected, may be serialized or used outside the solution (--include-public to rename)", null, 0);
        }
        if (declared is not null && Serialization.SerializedByName(declared) is { } attribute)
        {
            // The name is written into the data: renaming would change saved files and messages.
            return (null, null, $"{attribute} writes it under its own name, renaming would change the data", null, 0);
        }
        if (declared is not null && await index.InactiveUseAsync(solution, declared, v.OldName) is { } inactive)
        {
            // Code left out by #if is not compiled, so the rename cannot update it and another configuration would break.
            return (null, null, $"used in {inactive.What} at {inactive.File}:{inactive.Line}, the rename would not reach it", null, 0);
        }

        var diagnostic = Diagnostic.Create(v.Diagnostic.Descriptor, Location.Create(tree, token.Span), v.Diagnostic.Properties);
        var actions = new List<CodeAction>();
        await fixer.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (a, _) => actions.Add(a), CancellationToken.None));
        var action = actions.SelectMany(Flatten).FirstOrDefault();
        if (action is null) return (null, null, "Roslyn offers no fix for this name", null, 0);

        var newName = QuotedName.Match(action.Title) is { Success: true } m ? m.Groups[1].Value : null;
        var operations = await action.GetOperationsAsync(CancellationToken.None);
        var changed = operations.OfType<ApplyChangesOperation>().FirstOrDefault()?.ChangedSolution;
        if (changed is null && newName is not null && declared is not null)
        {
            changed = await Renamer.RenameSymbolAsync(solution, declared, new SymbolRenameOptions(), newName);
        }
        if (changed is null) return (null, null, "the fix produced no change", null, 0);

        newName = await NameAtAsync(solution, changed, v.DocumentId, token.SpanStart) ?? newName;
        var newErrors = await NewErrorsAsync(solution, changed);
        if (newErrors is not null) return (null, null, $"'{newName}' would not compile: {newErrors}", null, 0);
        return (changed, newName, null, declared, token.SpanStart);
    }

    /// <summary>True when the name can be used outside the solution: declared public or protected (a method only if
    /// its type is public too), or a parameter of such a method (callers can use it as a named argument).</summary>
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
        // Serializers and bindings read properties and fields, even of internal types, but not methods. A method
        // that nothing outside the assembly can reach is only called from the solution, and the rename updates those calls.
        if (symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary } && !VisibleOutside(symbol.ContainingType))
            return false;
        return IsPublicOrProtected(symbol);
    }

    static bool IsPublicOrProtected(ISymbol symbol) =>
        symbol.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal;

    static bool VisibleOutside(INamedTypeSymbol? type)
    {
        for (; type is not null; type = type.ContainingType)
            if (!IsPublicOrProtected(type)) return false;
        return true;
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
        var position = await ShiftedAsync(before, after, id, start);
        var root = await after.GetDocument(id)!.GetSyntaxRootAsync();
        return root!.FindToken(position).ValueText;
    }

    static async Task<int> ShiftedAsync(Solution before, Solution after, DocumentId id, int start)
    {
        var changes = await ChangesAsync(before, after);
        return changes.TryGetValue(id, out var c) ? Shift(start, c) : start;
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
        // Declarations renamed together with another one are not a problem, only noise in the list.
        var skipped = outcomes.Where(o => o.Skipped is not null && (!o.Covered || options.Verbose)).ToList();
        var review = renamed.Where(o => o.Review.Count > 0).ToList();

        Console.WriteLine();
        Console.WriteLine($"Renamed ({renamed.Count}):");
        foreach (var o in renamed) Console.WriteLine($"  {o.File}:{o.Line}  {o.OldName} -> {o.NewName}");
        if (review.Count > 0)
        {
            Console.WriteLine($"Renamed, check by hand ({review.Count}): the old name is still used where the compiler cannot see it");
            foreach (var o in review)
            {
                Console.WriteLine($"  {o.File}:{o.Line}  {o.OldName} -> {o.NewName}");
                foreach (var m in o.Review.Take(5)) Console.WriteLine($"    {m.File}:{m.Line}  {m.What}");
                if (o.Review.Count > 5) Console.WriteLine($"    and {o.Review.Count - 5} more");
            }
        }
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
    }

    static string Relative(string root, string? path) =>
        path is null ? "?" : Path.GetRelativePath(root, path).Replace('\\', '/');
}
