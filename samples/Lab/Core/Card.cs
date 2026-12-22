using System.Text.Json.Serialization;

namespace Lab.Core;

// A private field written to JSON under its own name: not renamed.
public class Card
{
    [JsonInclude] private int points = 7;
    public int Points() => points;
}
