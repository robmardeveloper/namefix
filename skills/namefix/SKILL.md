---
name: namefix
description: Fix every C# naming rule violation of the .editorconfig (IDE1006) across a whole solution with the namefix command-line tool, then check the result. Use when the user asks to fix naming warnings, apply naming conventions (_camelCase fields, PascalCase methods) to a whole solution, fix IDE1006, or when `dotnet format` says it cannot fix IDE1006.
---

# Fixing C# names with namefix

namefix renames every symbol that breaks a naming rule of the `.editorconfig`, with all its references, using Roslyn's own analyzer and code fix. It drops any rename that adds a compile error, and writes nothing unless the whole solution compiles the same as before. Do not rename symbols by hand when namefix can do it: it checks things you would have to check yourself.

## Install

First check whether it is already installed: `namefix --help` or `dotnet tool list --global`. If not, it is not on NuGet yet, so build it from the source (ask the user before cloning):

```
git clone https://github.com/robmardeveloper/namefix
dotnet pack namefix/src/NameFix -c Release -o namefix/nupkg
dotnet tool install --global namefix --add-source namefix/nupkg
```

It needs the .NET 10 SDK. It loads the solution with the SDK installed on the machine, so the solution must build with it.

## Steps

1. **Start from a clean git working tree.** Run `git status`. If there are changes, ask the user to commit or stash them first. That way `git diff` shows only what namefix did and `git checkout .` undoes it.
2. **Make sure the solution builds.** namefix refuses to run on a solution with compile errors (unless `--allow-errors`, which you should not use without asking the user).
3. **Dry run first:**
   ```
   namefix path/to/Solution.sln --dry-run
   ```
   It takes from seconds to several minutes on big solutions. Run it with a generous timeout.
4. **Read the output** and tell the user, in short:
   - how many names would be renamed,
   - which were not renamed and why (each line says the reason),
   - every entry under *Renamed, check by hand*.
5. **Public and protected names are skipped by default.** Serializers, bindings and code outside the solution may use them. Only add `--include-public` if the user confirms that nothing outside the solution uses them and they are not serialized by name. Do not decide it yourself.
6. **Run it for real** with the same options, without `--dry-run`.
7. **After writing:** show `git diff --stat`, build the solution in Release too (namefix compiles only the default configuration), and run the tests.

## Exit codes

- `0` every name renamed, nothing needs a human look.
- `2` done, but something needs a human look: names that were not renamed, or renamed names whose old name is still used where the compiler cannot see it (a string used for reflection, a call on a `dynamic` value, a `nameof` whose text appears in a message or a file). List them for the user. Do not change those strings or put the old name back without asking: some of them are bugs the rename causes, others are on purpose.
- `1` error, or nothing written because the final check failed. Report the message as it is. Do not work around it by renaming by hand.

## Do not

- Do not use `--allow-errors` or `--include-public` without asking the user.
- Do not run it on a working tree with uncommitted changes.
- Do not rename the names it skipped by hand: it skipped them because the rename would change data (a serializer writes them) or break code it cannot compile (an inactive `#if` branch).
