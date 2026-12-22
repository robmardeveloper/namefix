namespace Lab.Core;

// A method of an internal interface, implemented explicitly: renamed with its implementation.
internal interface IAction
{
    string run();
}

public class Action : IAction
{
    string IAction.run() => "done";
    public string Call() => ((IAction)this).run();
}
