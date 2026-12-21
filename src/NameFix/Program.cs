using System.Globalization;
using Microsoft.Build.Locator;

namespace NameFix;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // Code fix titles are parsed for the new name, so keep them in English.
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

        var options = Options.Parse(args);
        if (options is null)
        {
            Console.Error.WriteLine("""
                usage: namefix <solution.sln|solution.slnx|project.csproj> [--dry-run] [--verbose] [--include-public] [--allow-errors]

                Renames every symbol that breaks a naming rule of your .editorconfig (IDE1006),
                with all its references, and keeps a rename only if the code still compiles.
                Public and protected names are listed but not renamed unless --include-public.
                Exit code: 0 nothing left to fix, 2 some names need review, 1 error.
                """);
            return 1;
        }

        MSBuildLocator.RegisterDefaults();
        try
        {
            return await Runner.RunAsync(options);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            if (options.Verbose) Console.Error.WriteLine(ex);
            return 1;
        }
    }
}

public sealed class Options
{
    public required string Path { get; init; }
    public bool DryRun { get; init; }
    public bool Verbose { get; init; }
    public bool AllowErrors { get; init; }
    public bool IncludePublic { get; init; }

    public static Options? Parse(string[] args)
    {
        string? path = null;
        bool dryRun = false, verbose = false, allowErrors = false, includePublic = false;
        foreach (var a in args)
        {
            switch (a)
            {
                case "--dry-run": dryRun = true; break;
                case "--verbose": verbose = true; break;
                case "--allow-errors": allowErrors = true; break;
                case "--include-public": includePublic = true; break;
                case "-h" or "--help": return null;
                default:
                    if (a.StartsWith('-') || path is not null) return null;
                    path = a;
                    break;
            }
        }
        return path is null ? null : new Options { Path = System.IO.Path.GetFullPath(path), DryRun = dryRun, Verbose = verbose, AllowErrors = allowErrors, IncludePublic = includePublic };
    }
}
