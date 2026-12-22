using System.Reflection;
using Lab.Core;

var c = new Counter(); c.Add(); c.Add();
Console.WriteLine("counter " + c.Value);
Console.WriteLine("info " + new Account().Info());
Console.WriteLine("json " + System.Text.Json.JsonSerializer.Serialize(new Card()));
var f = typeof(Setting).GetField("level", BindingFlags.NonPublic | BindingFlags.Instance);
Console.WriteLine("reflection " + (f is null ? "null" : f.GetValue(new Setting())));
Console.WriteLine("mode " + new Mode().Show());
Console.WriteLine("version " + new Lab.Core.Version().Which());
Console.WriteLine(new Piece().Change());
Console.WriteLine("action " + new Lab.Core.Action().Call());
Console.WriteLine("engine " + new Engine().Try());
Console.WriteLine("screen " + new Screen().Press());
