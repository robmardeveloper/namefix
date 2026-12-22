namespace Lab.Core;

// An internal method called through dynamic: renamed, and the dynamic call is listed to check.
public class Engine
{
    internal string start() => "vroom";
    public string Try() { dynamic d = this; return d.start(); }
}
