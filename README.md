# namefix

Fix every naming rule violation (IDE1006) in a .NET solution at once, and keep a rename only if the code still
compiles.

Your `.editorconfig` says how things are named: `_camelCase` private fields, `PascalCase` methods and so on. Visual
Studio and VS Code warn about each name that breaks a rule, but they only fix **one at a time**. `dotnet format` cannot
fix them at all:

```
$ dotnet format style --diagnostics IDE1006
Unable to fix IDE1006. Code fix NamingStyleCodeFixProvider doesn't support Fix All in Solution.
```

This has been asked for since 2016 ([dotnet/roslyn#14983](https://github.com/dotnet/roslyn/issues/14983)). namefix does
it from the command line.

## What it does

1. Loads the solution and finds every name that breaks a naming rule, with **Roslyn's own analyzer and code fix**, so
   the new names are exactly the ones the IDE would suggest.
2. Renames each symbol with all its references across the solution.
3. Checks the files a rename touched. If the new name adds a compile error, for example because it clashes with
   another member, that rename is dropped and reported.
4. At the end it compiles every project again and writes nothing unless the errors are the same as before.

Public and protected names are **not renamed by default**. Code outside the solution can depend on them, and so can
serializers, reflection and bindings, which a compiler cannot see. See [Why not public names](#why-not-public-names).

## Usage

```
dotnet restore MySolution.sln
namefix MySolution.sln --dry-run     # list what would change
namefix MySolution.sln               # rename and write the files
```

```
namefix <solution.sln|solution.slnx|project.csproj> [--dry-run] [--verbose] [--include-public] [--allow-errors]
```

| Option | |
|---|---|
| `--dry-run` | Show the renames, write nothing. |
| `--include-public` | Also rename public and protected names. |
| `--allow-errors` | Run even if the solution does not compile as loaded (not recommended: Roslyn may miss uses). |
| `--verbose` | Print each rename as it happens. |

Exit code: `0` nothing left to fix, `2` some names were left for you to review, `1` error.

Output on the sample in this repository:

```
Found 10 naming rule violations in 1 C# projects.

Renamed (5):
  Hard.cs:10  radius -> _radius
  Hard.cs:26  doubled -> Doubled
  Shop.cs:5  count -> _count
  Shop.cs:6  total -> _total
  Shop.cs:19  cart -> _cart
Not renamed (5):
  Hard.cs:5  area: public or protected, may be serialized or used outside the solution (--include-public to rename)
  Hard.cs:20  value: '_value' would not compile: CS0102 The type 'Clash' already contains a definition for '_value'
  Shop.cs:8  addItem: public or protected, may be serialized or used outside the solution (--include-public to rename)
  ...

Compile errors before: 0, after: 0 (same in every project)
```

## Tried on a real project

[Jellyfin](https://github.com/jellyfin/jellyfin) at commit `c8635f9`, 41 C# projects, with its own `.editorconfig`:

- 143 names break its naming rules.
- 45 renamed (private and static fields, local constants, locals) in 21 files, in about a minute.
- 98 left alone because they are public or protected.
- The solution builds with 0 errors afterwards and its 4,526 tests pass.

## Why not public names

The first version renamed public names too. On Jellyfin it turned `strArtist` into `StrArtist` and `imdbID` into
`ImdbID`. Those are properties of classes filled from the JSON of external APIs, and Jellyfin's JSON options are case
sensitive. Everything compiled, and those fields would have silently stopped loading.

That is why public and protected names are listed but not renamed unless you pass `--include-public`. If you do, check
the list for anything that is serialized, bound by name or used outside the solution.

## Limits

- C# only.
- The compiler does not see names used from XAML, Razor, reflection or serialization by name. A property with
  `[JsonPropertyName]` keeps its JSON name, but one without it changes. Review the diff before you commit.
- Each rename checks the files it touched, and the whole solution is compiled once at the end. Very large solutions
  are slower than in the IDE.
- Needs a restored solution that compiles, like any tool built on Roslyn workspaces.

## How it works

Roslyn's naming analyzer and its code fix are internal types in `Microsoft.CodeAnalysis.Features`. namefix finds them
by the diagnostic id they handle (`IDE1006`), runs the analyzer through a `CompilationWithAnalyzers`, and applies the
code fix to one violation at a time, the same way the IDE does when you click it. Positions of the remaining
violations are moved along with each change.

## Tests

```
dotnet test NameFix.slnx
```

Unit tests for which names count as public, and end-to-end tests that run the tool on a copy of `samples/Shop` and
build the result.

## License

MIT
