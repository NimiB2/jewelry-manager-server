namespace JewelryManager.Api.Data.Entities;

/// <summary>
/// A charge that comes back every few months (rent, software, tax advances). It is only an expectation:
/// the real charge, when it arrives, is the expense. Nothing is invented ahead of time.
/// </summary>
public class ExpectedCharge
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }

    public string Description { get; set; } = "";
    public Guid? SupplierId { get; set; }
    public Guid? CategoryId { get; set; }

    public decimal Amount { get; set; }

    // How far the real charge may differ from Amount and still be this one (prices change a little).
    public decimal TolerancePercent { get; set; } = 10;

    // 1 = monthly, 2 = every two months, 12 = yearly.
    public int EveryMonths { get; set; } = 1;

    // The day of the month it is usually charged.
    public int DayOfMonth { get; set; } = 1;

    // The month the series starts in; occurrences fall every EveryMonths months from it.
    public DateOnly StartDate { get; set; }

    // Paid without a receipt (bank fee, tax advance), so its charge alone is a complete expense.
    public bool NoReceiptNeeded { get; set; }

    // Paid in cash or by standing order outside the connected accounts: she confirms it herself.
    public bool PaidOutsideBank { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTime CreatedAt { get; set; }
}
