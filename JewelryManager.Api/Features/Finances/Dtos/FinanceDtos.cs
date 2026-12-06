using JewelryManager.Api.Features.Expenses.Dtos;

namespace JewelryManager.Api.Features.Finances.Dtos;

public enum FinanceKind
{
    Income,
    Expense,
}

/// <summary>One row of the mixed list. Income from an order is read-only (edited through the order).</summary>
public record FinanceItem(
    FinanceKind Kind,
    Guid Id,
    DateOnly Date,
    string Description,
    decimal Amount,
    Guid? OrderId,
    bool HasReceipt,
    string? Supplier,
    string? TypeName,
    string? Notes,
    ExpenseStatus? Status);

/// <summary>Totals for the whole period, regardless of the list filters.</summary>
public record FinanceSummary(decimal TotalIncome, decimal TotalExpenses, decimal NetProfit, int ExpensesWithoutReceipt);

public record FinanceListResponse(List<FinanceItem> Items, FinanceSummary Summary);
