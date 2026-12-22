using System.Diagnostics;

namespace NameFix.Tests;

/// <summary>Runs the real tool on a copy of samples/Shop.</summary>
[Trait("Category", "EndToEnd")]
public class EndToEndTests
{
    [Fact]
    public void Renames_private_names_and_leaves_public_ones_and_collisions()
    {
        var dir = CopySample();
        var (exit, output) = Run(dir);

        Assert.Equal(2, exit);
        var shop = File.ReadAllText(Path.Combine(dir, "Shop.cs"));
        var hard = File.ReadAllText(Path.Combine(dir, "Hard.cs"));

        // Private fields, with every use.
        Assert.Contains("private int _count;", shop);
        Assert.Contains("_count++;", shop);
        Assert.Contains("_cart.addItem(1m);", shop);
        Assert.Contains("private readonly double _radius;", hard);
        Assert.Contains("private int Doubled() => Sum() * 2;", hard);
        Assert.Contains("public int Twice() => Doubled();", hard);

        // Public methods stay as they are.
        Assert.Contains("public void addItem(decimal price)", shop);
        Assert.Contains("double area();", hard);
        Assert.Contains("public or protected", output);

        // "value" -> "_value" would clash with the existing field.
        Assert.Contains("private int value;", hard);
        Assert.Contains("CS0102", output);

        Assert.Equal(0, Dotnet(dir, "build -nologo -v q").Exit);
    }

    [Fact]
    public void Include_public_renames_an_interface_method_with_its_implementation_and_callers()
    {
        var dir = CopySample();
        var (exit, _) = Run(dir, "--include-public");

        Assert.Equal(2, exit);
        var shop = File.ReadAllText(Path.Combine(dir, "Shop.cs"));
        var hard = File.ReadAllText(Path.Combine(dir, "Hard.cs"));
        Assert.Contains("double Area();", hard);
        Assert.Contains("public double Area() =>", hard);
        Assert.Contains("shape.Area()", hard);
        Assert.Contains("cart.GetTotal()", hard);
        Assert.Contains("public void AddItem(decimal price)", shop);
        Assert.Contains("private int value;", hard);
        Assert.Equal(0, Dotnet(dir, "build -nologo -v q").Exit);
    }

    [Fact]
    public void Dry_run_writes_nothing()
    {
        var dir = CopySample();
        var before = Snapshot(dir);
        var (exit, output) = Run(dir, "--dry-run");

        Assert.Equal(2, exit);
        Assert.Contains("count -> _count", output);
        Assert.Equal(before, Snapshot(dir));
    }

    [Fact]
    public void Refuses_a_solution_that_does_not_compile()
    {
        var dir = CopySample();
        File.WriteAllText(Path.Combine(dir, "Broken.cs"), "namespace Shop; class Broken { private Missing thing; }");
        var before = Snapshot(dir);
        var (exit, output) = Run(dir);

        Assert.Equal(1, exit);
        Assert.Contains("do not compile", output);
        Assert.Equal(before, Snapshot(dir));
    }

    static (int Exit, string Output) Run(string dir, params string[] args) => RunOn(dir, "Shop.csproj", args);

    static (int Exit, string Output) RunOn(string dir, string target, params string[] args)
    {
        var tool = Path.Combine(AppContext.BaseDirectory, "namefix.dll");
        var all = string.Join(' ', new[] { Quote(tool), Quote(Path.Combine(dir, target)) }.Concat(args));
        return Dotnet(dir, all);
    }

    static (int Exit, string Output) Dotnet(string dir, string args)
    {
        var start = new ProcessStartInfo("dotnet", args)
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        // Build servers left running keep the redirected output open, and reading it would never end.
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["UseSharedCompilation"] = "false";
        using var p = Process.Start(start)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(TimeSpan.FromMinutes(5)))
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException("dotnet " + args);
        }
        return (p.ExitCode, stdout.Result + stderr.Result);
    }

    static string CopySample(string name = "Shop")
    {
        var source = Path.Combine(RepoRoot(), "samples", name);
        var dir = Path.Combine(Path.GetTempPath(), "namefix-tests", Guid.NewGuid().ToString("N"));
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj")) continue;
            var target = Path.Combine(dir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        Assert.Equal(0, Dotnet(dir, "restore " + (name == "Lab" ? "Lab.slnx" : "")).Exit);
        return dir;
    }

    /// <summary>Lines of the Lab app's output that do not depend on a name the tool lists to check by hand.</summary>
    static readonly string[] StableLines = ["counter ", "json ", "mode ", "version ", "changed ", "action "];

    [Fact]
    public void Lab_names_the_compiler_cannot_follow_are_kept_or_listed()
    {
        var dir = CopySample("Lab");
        var before = Dotnet(dir, "run --project App").Output;
        var (exit, output) = RunOn(dir, "Lab.slnx");
        string Core(string file) => File.ReadAllText(Path.Combine(dir, "Core", file));

        Assert.Equal(2, exit);

        // Plain private field, and a field used by both target frameworks in different #if branches.
        Assert.Contains("private int _count;", Core("Counter.cs"));
        Assert.Contains("private string _brand", Core("Version.cs"));
        Assert.Contains("_brand + \" net8\"", Core("Version.cs"));

        // [JsonInclude] writes the field under its own name: renaming would change the JSON.
        Assert.Contains("private int points = 7;", Core("Card.cs"));
        Assert.Contains("[JsonInclude] writes it under its own name", output);

        // Used in the #else branch, which Debug does not compile: Release would not build.
        Assert.Contains("private string label", Core("Mode.cs"));
        Assert.Contains("code left out by #if at Core/Mode.cs:10", output);

        // Partial method: renamed once with both parts, and the second part is not reported as a problem.
        Assert.Contains("partial void OnChange();", Core("Piece.cs"));
        Assert.Contains("partial void OnChange() => _times++;", Core("Piece.Impl.cs"));
        Assert.DoesNotContain("already renamed", output);

        // Method of an internal interface, implemented explicitly: nothing outside can call it.
        Assert.Contains("string IAction.Run()", Core("Action.cs"));

        // Renamed, but the old name is still used where the compiler cannot see it.
        Assert.Contains("Renamed, check by hand (5)", output);
        Assert.Contains("Core/Account.cs:7  nameof now gives \"_balance\" instead of \"balance\"", output);
        Assert.Contains("App/Program.cs:8  \"level\" in a string", output);
        Assert.Contains("Core/Engine.cs:7  .start on a dynamic value", output);
        Assert.Contains("Core/Screen.cs:7  \"onClick\" in a string", output);
        Assert.Contains("App/Program.cs:16  \"calc\" in a string", output);

        Assert.Equal(0, Dotnet(dir, "build Lab.slnx -nologo -v q -c Debug").Exit);
        Assert.Equal(0, Dotnet(dir, "build Lab.slnx -nologo -v q -c Release").Exit);
        var after = Dotnet(dir, "run --project App").Output;
        foreach (var prefix in StableLines)
            Assert.Equal(Line(before, prefix), Line(after, prefix));
    }

    static string Line(string output, string prefix) =>
        output.Split('\n').Select(l => l.Trim()).Single(l => l.StartsWith(prefix, StringComparison.Ordinal));

    static Dictionary<string, string> Snapshot(string dir) =>
        Directory.GetFiles(dir, "*.cs").ToDictionary(Path.GetFileName, File.ReadAllText)!;

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "NameFix.slnx"))) return dir.FullName;
        throw new InvalidOperationException("NameFix.slnx not found above the test output.");
    }

    static string Quote(string s) => "\"" + s + "\"";
}
