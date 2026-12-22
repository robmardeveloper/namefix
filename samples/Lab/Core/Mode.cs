namespace Lab.Core;

// A private field also used in the #else branch, which Debug does not compile: not renamed.
public class Mode
{
    private string label = "x";
#if DEBUG
    public string Show() => label + " debug";
#else
    public string Show() => label + " release";
#endif
}
