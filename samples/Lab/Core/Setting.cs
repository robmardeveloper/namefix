namespace Lab.Core;

// A private field read by reflection from App: renamed, and the string is listed to check.
public class Setting
{
    private int level = 3;
    public int Level() => level;
}
