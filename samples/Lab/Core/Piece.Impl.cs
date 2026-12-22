namespace Lab.Core;

// The other part of Piece.
public partial class Piece
{
    private int times;
    partial void onChange() => times++;
}
