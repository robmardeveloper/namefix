namespace Shop;

public interface IShape
{
    double area();
}

public class Circle : IShape
{
    private readonly double radius;

    public Circle(double r) => radius = r;

    public double area() => 3.14159 * radius * radius;
}

public class Clash
{
    // Renaming "value" to "_value" would collide with the field below.
    private int value;
    private int _value;

    public int Sum() => value + _value;

    // Private, so it is renamed by default.
    private int doubled() => Sum() * 2;

    public int Twice() => doubled();
}

public static class Usage
{
    public static double Total(Cart cart, IShape shape) => (double)cart.getTotal() + shape.area();
}
