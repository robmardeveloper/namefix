namespace Lab.Core;

// nameof of a private field: the text it gives changes, so it is listed to check.
public class Account
{
    private int balance = 5;
    public string Info() => nameof(balance) + "=" + balance;
}
