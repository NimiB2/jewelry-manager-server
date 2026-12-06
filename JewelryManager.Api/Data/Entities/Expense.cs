namespace JewelryManager.Api.Data.Entities;

/// <summary>
/// One payment event: money that left the business once. Its evidence is linked to it: the receipt
/// (<see cref="ExpenseDocument"/>) and the bank or card charge (<see cref="ExpenseStatementLine"/>), in
/// whatever order they arrive. Whether it is complete is worked out from those links, never stored.
/// </summary>
public class Expense
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }

    public DateOnly Date { get; set; }

    // In shekels, including VAT: what was actually paid (the bank amount once a charge is linked).
    public decimal Amount { get; set; }

    // The VAT inside Amount, from the receipt. Null when not known yet.
    public decimal? VatAmount { get; set; }

    public string Description { get; set; } = "";
    public string? Notes { get; set; }

    public Guid? SupplierId { get; set; }
    public Guid? CategoryId { get; set; }

    // The order this was bought for (optional: material bought in bulk serves many orders).
    public Guid? OrderId { get; set; }

    // The recurring charge this is an occurrence of.
    public Guid? ExpectedChargeId { get; set; }

    // For a VAT payment: the first month of the VAT period it settles ("2026-11").
    public string? VatPeriod { get; set; }

    // No receipt will come (e.g. a bank fee), so a missing one is not a problem.
    public bool NoReceiptNeeded { get; set; }

    // Paid in cash or another way that never shows in the bank, so no charge is awaited.
    public bool PaidOutsideBank { get; set; }

    // Set when the system suspects this is the same payment as another expense; cleared when she decides.
    public Guid? PossibleDuplicateOfId { get; set; }

    // The first-model expense this was copied from.
    public Guid? LegacyExpenseId { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A receipt linked to an expense, with the part of the expense it covers.</summary>
public class ExpenseDocument
{
    public Guid ExpenseId { get; set; }
    public Guid DocumentId { get; set; }
    public Guid BusinessId { get; set; }
    public decimal Amount { get; set; }
}

/// <summary>A bank or card charge linked to an expense, with the part of the expense it paid (installments).</summary>
public class ExpenseStatementLine
{
    public Guid ExpenseId { get; set; }
    public Guid StatementLineId { get; set; }
    public Guid BusinessId { get; set; }
    public decimal Amount { get; set; }
}
