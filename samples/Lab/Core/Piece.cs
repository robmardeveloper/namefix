namespace Lab.Core;

// A partial method declared here and implemented in Piece.Impl.cs: renamed once, both parts.
public partial class Piece
{
    partial void onChange();
    public string Change() { onChange(); return "changed " + times; }
}
