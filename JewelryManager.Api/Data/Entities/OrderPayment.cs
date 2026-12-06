namespace JewelryManager.Api.Data.Entities;

public enum PaymentKind
{
    Deposit,
    Partial,
    Full,
    Refund,
}

public enum PaymentMethod
{
    Card,
    Bit,
    Transfer,
    Cash,
    Store,
    Other,
}

/// <summary>
/// Money that actually came in for an order (or went back, for a refund). The order says what was sold;
/// these say what was received and when. Kept even if the order is deleted, until a refund is recorded.
/// </summary>
public class OrderPayment
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }

    // Cleared if the order is ever removed; the label keeps saying which order it was.
    public Guid? OrderId { get; set; }
    public string OrderLabel { get; set; } = "";

    public DateOnly Date { get; set; }

    // Always positive; a refund is money going back.
    public decimal Amount { get; set; }
    public PaymentKind Kind { get; set; }
    public PaymentMethod Method { get; set; }
    public string? Note { get; set; }

    // Created by the system (a paid store order, or the first fill of the books), not typed by her.
    public bool IsAutomatic { get; set; }

    public DateTime CreatedAt { get; set; }
}
