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
        var help = args.Any(a => a is "-h" or "--help");
        if (options is null)
        {
            Console.Error.WriteLine("""
                usage: namefix <solution.sln|solution.slnx|project.csproj> [--dry-run] [--verbose] [--include-public] [--allow-errors]

                Renames every symbol that breaks a naming rule of your .editorconfig (IDE1006),
                with all its references, and keeps a rename only if the code still compiles.
                Public and protected names are listed but not renamed unless --include-public.
                Names that a serializer writes, or that code left out by #if still uses, are not renamed.
                Renames whose old name is still used by reflection, dynamic or nameof are listed to check by hand.
                Exit code: 0 every name renamed and nothing to check, 2 some names not renamed or to check, 1 error.
                """);
            return help ? 0 : 1;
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
