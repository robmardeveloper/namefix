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

    static (int Exit, string Output) Run(string dir, params string[] args)
    {
        var tool = Path.Combine(AppContext.BaseDirectory, "namefix.dll");
        var all = string.Join(' ', new[] { Quote(tool), Quote(Path.Combine(dir, "Shop.csproj")) }.Concat(args));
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

    static string CopySample()
    {
        var source = Path.Combine(RepoRoot(), "samples", "Shop");
        var dir = Path.Combine(Path.GetTempPath(), "namefix-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
        Assert.Equal(0, Dotnet(dir, "restore").Exit);
        return dir;
    }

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
