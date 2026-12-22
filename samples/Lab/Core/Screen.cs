namespace Lab.Core;

// A private method invoked by its name: renamed, and the string is listed to check.
public class Screen
{
    private string onClick() => "click";
    public string Press() => (string)GetType().GetMethod("onClick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(this, null)!;
}
