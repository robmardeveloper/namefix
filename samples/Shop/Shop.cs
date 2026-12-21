namespace Shop;

public class Cart
{
    private int count;
    private decimal total;

    public void addItem(decimal price)
    {
        count++;
        total += price;
    }

    public decimal getTotal() => total;
}

public class Checkout
{
    private readonly Cart cart = new();

    public decimal pay()
    {
        cart.addItem(1m);
        return cart.getTotal();
    }
}
