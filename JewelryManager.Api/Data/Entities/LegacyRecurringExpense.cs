namespace JewelryManager.Api.Data.Entities;

/// <summary>
/// The first recurring-expense model (table "RecurringExpenses"), kept read-only after the finances redesign.
/// Active series were copied into <see cref="ExpectedCharge"/>.
/// </summary>
public class LegacyRecurringExpense
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }

    public ExpenseCategory Category { get; set; }
    public string Description { get; set; } = "";
    public decimal Amount { get; set; }
    public string? TypeName { get; set; }
    public string? Supplier { get; set; }
    public string? GroupName { get; set; }

    public int EveryMonths { get; set; }

    // The date of the next occurrence that was not generated yet.
    public DateOnly NextDate { get; set; }

    // The day of month the series started on, so Jan 31 -> Feb 28 -> Mar 31 and doesn't drift to the 28th.
    public int DayOfMonth { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTime CreatedAt { get; set; }
}
