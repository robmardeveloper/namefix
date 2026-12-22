using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace NameFix;

/// <summary>A place the compiler cannot check that still uses a name, so a person has to look at it.</summary>
public sealed record Mention(string File, int Line, string What);

/// <summary>
/// Where each name appears in ways a rename does not follow: string literals, code that an #if leaves out,
/// member access (to check later for dynamic) and nameof. Built once from the original solution, so that a
/// rename only has to look at the few documents that can matter.
/// </summary>
public sealed class NameIndex
{
    static readonly Regex Identifier = new(@"^@?[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    static readonly Regex Words = new(@"[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);

    readonly Dictionary<string, List<(DocumentId Doc, TextSpan Span)>> strings = new(StringComparer.Ordinal);
    readonly Dictionary<string, HashSet<DocumentId>> inactive = new(StringComparer.Ordinal);
    readonly Dictionary<string, List<(DocumentId Doc, TextSpan Span)>> memberAccess = new(StringComparer.Ordinal);
    readonly HashSet<string> inNameOf = new(StringComparer.Ordinal);
    readonly Solution original;
    readonly string root;

    NameIndex(Solution original, string root)
    {
        this.original = original;
        this.root = root;
    }

    public static async Task<NameIndex> BuildAsync(Solution solution, string root)
    {
        var index = new NameIndex(solution, root);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in solution.Projects.Where(p => p.Language == LanguageNames.CSharp))
        {
            foreach (var document in project.Documents)
            {
                var tree = await document.GetSyntaxTreeAsync();
                if (tree is null) continue;
                var syntax = await tree.GetRootAsync();
                // A file compiled by several projects is indexed once for strings and member access,
                // but its disabled text differs per project, so that is indexed for each of them.
                var first = document.FilePath is null || seen.Add(document.FilePath);

                foreach (var trivia in syntax.DescendantTrivia())
                {
                    if (!trivia.IsKind(SyntaxKind.DisabledTextTrivia)) continue;
                    foreach (Match w in Words.Matches(trivia.ToString()))
                        Add(index.inactive, w.Value, document.Id);
                }
                if (!first) continue;

                // Strings passed as an argument, as in GetField("name") or [Binding("name")]. Generated code such as
                // EF migrations is full of names in strings that belong to the data, not to the C# symbols.
                if (!IsGenerated(document, syntax))
                {
                    foreach (var token in syntax.DescendantTokens())
                    {
                        if (token.IsKind(SyntaxKind.StringLiteralToken) && Identifier.IsMatch(token.ValueText)
                            && token.Parent?.Parent is ArgumentSyntax or AttributeArgumentSyntax)
                            Add(index.strings, token.ValueText, (document.Id, token.Span));
                    }
                }
                foreach (var node in syntax.DescendantNodes())
                {
                    switch (node)
                    {
                        case MemberAccessExpressionSyntax m:
                            Add(index.memberAccess, m.Name.Identifier.ValueText, (document.Id, m.Span));
                            break;
                        case MemberBindingExpressionSyntax b:
                            Add(index.memberAccess, b.Name.Identifier.ValueText, (document.Id, b.Span));
                            break;
                        case InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } } n
                            when n.ArgumentList.Arguments.Count == 1:
                            var last = n.ArgumentList.Arguments[0].Expression.DescendantTokens().LastOrDefault(t => t.IsKind(SyntaxKind.IdentifierToken));
                            if (last != default) index.inNameOf.Add(last.ValueText);
                            break;
                    }
                }
            }
        }
        return index;
    }

    static bool IsGenerated(Document document, SyntaxNode syntax)
    {
        var name = Path.GetFileName(document.FilePath ?? document.Name);
        if (name.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase))
            return true;
        return syntax.GetLeadingTrivia().Any(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia)
            ? t.ToString().Contains("<auto-generated", StringComparison.OrdinalIgnoreCase)
            : false);
    }

    static void Add<T>(Dictionary<string, List<T>> map, string key, T value)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        list.Add(value);
    }

    static void Add(Dictionary<string, HashSet<DocumentId>> map, string key, DocumentId value)
    {
        if (!map.TryGetValue(key, out var set)) map[key] = set = [];
        set.Add(value);
    }

    /// <summary>
    /// The first place where the old name is used in code that an #if leaves out of every project that compiles
    /// the file, inside the part of the code that can see the symbol. Renaming would break that configuration.
    /// </summary>
    public async Task<Mention?> InactiveUseAsync(Solution solution, ISymbol symbol, string oldName)
    {
        if (!inactive.TryGetValue(oldName, out var documents)) return null;
        var word = new Regex(@"(?<![A-Za-z0-9_])" + Regex.Escape(oldName) + @"(?![A-Za-z0-9_])");
        var scope = Scope(symbol);

        foreach (var id in documents)
        {
            var document = solution.GetDocument(id);
            if (document is null) continue;
            var tree = (await document.GetSyntaxTreeAsync())!;
            var syntax = await tree.GetRootAsync();
            var nodes = scope is null
                ? new List<SyntaxNode> { syntax }
                : scope.Where(r => r.SyntaxTree.FilePath == tree.FilePath).Select(r => syntax.FindNode(r.Span, findInsideTrivia: false, getInnermostNodeForTie: false)).ToList();

            foreach (var node in nodes)
            {
                foreach (var trivia in node.DescendantTrivia())
                {
                    if (!trivia.IsKind(SyntaxKind.DisabledTextTrivia)) continue;
                    var match = word.Match(trivia.ToString());
                    if (!match.Success) continue;
                    var position = trivia.SpanStart + match.Index;
                    if (await ActiveInALinkedDocumentAsync(solution, document, position)) continue;
                    var line = tree.GetLineSpan(new TextSpan(position, 0)).StartLinePosition.Line + 1;
                    return new Mention(Relative(document.FilePath), line, "code left out by #if");
                }
            }
        }
        return null;
    }

    /// <summary>The same file compiled with other symbols defined, for example another target framework,
    /// where that text is real code and the rename already updates it.</summary>
    static async Task<bool> ActiveInALinkedDocumentAsync(Solution solution, Document document, int position)
    {
        foreach (var id in document.GetLinkedDocumentIds())
        {
            var linked = solution.GetDocument(id);
            if (linked is null) continue;
            var syntax = await linked.GetSyntaxRootAsync();
            if (syntax is null || position >= syntax.FullSpan.End) continue;
            if (!syntax.FindTrivia(position).IsKind(SyntaxKind.DisabledTextTrivia)) return true;
        }
        return false;
    }

    /// <summary>Syntax that can refer to the symbol by its simple name, or null for the whole solution.</summary>
    static List<SyntaxReference>? Scope(ISymbol symbol)
    {
        switch (symbol)
        {
            case ILocalSymbol or IParameterSymbol or ITypeParameterSymbol or IRangeVariableSymbol or ILabelSymbol:
            case IMethodSymbol { MethodKind: MethodKind.LocalFunction }:
                return symbol.ContainingSymbol?.DeclaringSyntaxReferences.ToList() is { Count: > 0 } owner ? owner : null;
        }
        if (symbol.DeclaredAccessibility == Accessibility.Private && symbol.ContainingType is { } type)
            return type.DeclaringSyntaxReferences.ToList();
        return null;
    }

    /// <summary>String literals equal to the old name, and member access on a dynamic value with that name.
    /// Reflection, bindings and dynamic calls find members this way, and the rename does not change them.</summary>
    public async Task<List<Mention>> UsesByNameAsync(Solution current, ISymbol symbol, string oldName)
    {
        var result = new List<Mention>();
        if (IsLocal(symbol)) return result;

        // Only code that can see the symbol's assembly can reach it by name.
        // A file compiled for several target frameworks belongs to one project per framework.
        var declaring = symbol.Locations.Where(l => l.IsInSource).Select(l => current.GetDocumentId(l.SourceTree))
            .OfType<DocumentId>().SelectMany(id => current.GetDocument(id)!.GetLinkedDocumentIds().Append(id))
            .Select(id => id.ProjectId).ToHashSet();
        var graph = original.GetProjectDependencyGraph();
        var visible = declaring.Concat(declaring.SelectMany(graph.GetProjectsThatTransitivelyDependOnThisProject)).ToHashSet();
        bool CanSee(DocumentId doc) => visible.Count == 0 || visible.Contains(doc.ProjectId);

        if (strings.TryGetValue(oldName, out var literals))
        {
            // Reflection needs the type first (typeof(T), GetType() inside T, Type.GetType("Ns.T")), so the file must name the type.
            var typeName = (symbol as INamedTypeSymbol ?? symbol.ContainingType)?.Name;
            foreach (var (doc, span) in literals.Where(l => CanSee(l.Doc)))
            {
                if (typeName is not null && !await NamesAsync(doc, typeName)) continue;
                result.Add(await MentionAsync(doc, span, $"\"{oldName}\" in a string"));
            }
        }
        if (memberAccess.TryGetValue(oldName, out var accesses))
        {
            foreach (var (doc, span) in accesses.Where(a => CanSee(a.Doc)))
            {
                var document = original.GetDocument(doc)!;
                var syntax = (await document.GetSyntaxRootAsync())!;
                var node = syntax.FindNode(span, getInnermostNodeForTie: true);
                var receiver = node switch
                {
                    MemberAccessExpressionSyntax m => m.Expression,
                    MemberBindingExpressionSyntax b => (b.Parent?.Parent as ConditionalAccessExpressionSyntax)?.Expression
                        ?? b.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
                    _ => null,
                };
                if (receiver is null) continue;
                var model = (await document.GetSemanticModelAsync())!;
                if (model.GetTypeInfo(receiver).Type?.TypeKind == TypeKind.Dynamic)
                    result.Add(await MentionAsync(doc, span, $".{oldName} on a dynamic value"));
            }
        }
        return result;
    }

    /// <summary>Names only code inside one member can use: nothing outside can look them up by name.</summary>
    public static bool IsLocal(ISymbol symbol) =>
        symbol is ILocalSymbol or IParameterSymbol or ITypeParameterSymbol or IRangeVariableSymbol or ILabelSymbol
            or IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction };

    /// <summary>nameof expressions that now give the new name: the value of that string changes.</summary>
    public async Task<List<Mention>> NameOfUsesAsync(Solution before, Solution after, string oldName, string newName,
        DocumentId declarationDocument, int declarationStart)
    {
        var result = new List<Mention>();
        if (!inNameOf.Contains(oldName)) return result;

        foreach (var projectChanges in after.GetChanges(before).GetProjectChanges())
        {
            foreach (var id in projectChanges.GetChangedDocuments())
            {
                var document = after.GetDocument(id)!;
                var syntax = (await document.GetSyntaxRootAsync())!;
                SemanticModel? model = null;
                foreach (var n in syntax.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (n.Expression is not IdentifierNameSyntax { Identifier.ValueText: "nameof" } || n.ArgumentList.Arguments.Count != 1) continue;
                    var last = n.ArgumentList.Arguments[0].Expression.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().LastOrDefault();
                    if (last is null || last.Identifier.ValueText != newName) continue;
                    model ??= await document.GetSemanticModelAsync();
                    var symbol = model!.GetSymbolInfo(last).Symbol ?? model.GetSymbolInfo(last).CandidateSymbols.FirstOrDefault();
                    if (symbol is null || !symbol.Locations.Any(l => l.IsInSource && after.GetDocumentId(l.SourceTree) == declarationDocument
                        && l.SourceSpan.Start == declarationStart)) continue;
                    var line = n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    result.Add(new Mention(Relative(document.FilePath), line, $"nameof now gives \"{newName}\" instead of \"{oldName}\""));
                }
            }
        }
        return result;
    }

    readonly Dictionary<DocumentId, HashSet<string>> identifiers = [];

    async Task<bool> NamesAsync(DocumentId doc, string name)
    {
        if (!identifiers.TryGetValue(doc, out var names))
        {
            var syntax = (await original.GetDocument(doc)!.GetSyntaxRootAsync())!;
            names = syntax.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken))
                .Select(t => t.ValueText).ToHashSet(StringComparer.Ordinal);
            // A type can also be named inside a string, as in Type.GetType("Lab.Core.Helper, Core").
            foreach (var t in syntax.DescendantTokens().Where(t => t.IsKind(SyntaxKind.StringLiteralToken)))
                names.UnionWith(Regex.Split(t.ValueText, @"[^\w]+").Where(w => w.Length > 0));
            identifiers[doc] = names;
        }
        return names.Contains(name);
    }

    async Task<Mention> MentionAsync(DocumentId doc, TextSpan span, string what)
    {
        var document = original.GetDocument(doc)!;
        var tree = (await document.GetSyntaxTreeAsync())!;
        return new Mention(Relative(document.FilePath), tree.GetLineSpan(span).StartLinePosition.Line + 1, what);
    }

    string Relative(string? path) =>
        path is null ? "?" : Path.GetRelativePath(root, path).Replace('\\', '/');
}

public static class Serialization
{
    static readonly string[] ByMemberName = ["JsonIncludeAttribute", "DataMemberAttribute", "JsonPropertyAttribute",
        "XmlElementAttribute", "XmlAttributeAttribute", "XmlArrayAttribute", "BsonElementAttribute"];

    /// <summary>The attribute that writes this field or property under its own name, or null if there is none
    /// or the name is fixed by the attribute or by [JsonPropertyName].</summary>
    public static string? SerializedByName(ISymbol symbol)
    {
        if (symbol is not (IFieldSymbol or IPropertySymbol)) return null;
        var attributes = symbol.GetAttributes();
        if (attributes.Any(a => a.AttributeClass?.Name == "JsonPropertyNameAttribute")) return null;
        foreach (var a in attributes)
        {
            var name = a.AttributeClass?.Name;
            if (name is null || !ByMemberName.Contains(name)) continue;
            var fixedName = a.ConstructorArguments.Any(c => c.Value is string { Length: > 0 })
                || a.NamedArguments.Any(n => n.Key is "Name" or "PropertyName" or "ElementName" or "AttributeName" && n.Value.Value is string { Length: > 0 });
            if (!fixedName) return "[" + name[..^"Attribute".Length] + "]";
        }
        return null;
    }
}
