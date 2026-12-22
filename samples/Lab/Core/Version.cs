namespace Lab.Core;

// Each target framework compiles one branch, and the rename reaches both: renamed.
public class Version
{
    private string brand = "m";
#if NET10_0_OR_GREATER
    public string Which() => brand + " net10";
#else
    public string Which() => brand + " net8";
#endif
}
