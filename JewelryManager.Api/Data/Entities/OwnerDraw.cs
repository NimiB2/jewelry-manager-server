namespace JewelryManager.Api.Data.Entities;

/// <summary>Money the owner took for herself (her salary). Not an expense of the business.</summary>
public class OwnerDraw
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }

    public DateOnly Date { get; set; }
    public decimal Amount { get; set; }
    public string? Note { get; set; }

    // The bank transfer that took it out, when it came through the bank.
    public Guid? StatementLineId { get; set; }

    public DateTime CreatedAt { get; set; }
}
