using JewelryManager.Api.Auth;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Expenses;
using JewelryManager.Api.Features.Expenses.Dtos;
using JewelryManager.Api.Features.Finances.Dtos;
using JewelryManager.Api.Features.Incomes;
using JewelryManager.Api.Features.Orders;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Finances;

/// <summary>Income and expenses in one list with the period's totals (the agent's view of the books).</summary>
public class FinancesService(AppDbContext db, CurrentUserAccessor tenant, ExpensesService expenses)
{
    /// <param name="type">all (default), income or expense.</param>
    /// <param name="receipt">all (default), missing or has: expenses only.</param>
    public async Task<FinanceListResponse> GetFinancesAsync(DateOnly? from, DateOnly? to, string? type, string? receipt)
    {
        await EnsureIncomeForCompletedOrdersAsync();
        var businessId = tenant.GetBusinessId();

        var incomeQuery = db.Incomes.AsNoTracking().Where(i => i.BusinessId == businessId);
        if (from is { } f) incomeQuery = incomeQuery.Where(i => i.Date >= f);
        if (to is { } t) incomeQuery = incomeQuery.Where(i => i.Date <= t);
        var incomes = await incomeQuery.ToListAsync();

        var expenseList = (await expenses.ListAsync(from, to, null, null, null, null, null)).Items;
        bool HasReceipt(ExpenseResponse e) => e.Documents.Count > 0 || e.NoReceiptNeeded || e.IsVatPayment;

        var all = incomes.Select(i => new FinanceItem(FinanceKind.Income, i.Id, i.Date, i.Description, i.Amount, i.OrderId, true, null, null, null, null))
            .Concat(expenseList.Select(e => new FinanceItem(FinanceKind.Expense, e.Id, e.Date, e.Description, e.Amount, e.OrderId,
                HasReceipt(e), e.SupplierName, e.CategoryName, e.Notes, e.Status)))
            .OrderByDescending(i => i.Date).ThenBy(i => i.Description).ToList();

        // Totals cover the whole period; the filters only narrow the list. VAT payments settle VAT, they are not a cost.
        var costs = expenseList.Where(e => !e.IsVatPayment).ToList();
        var summary = new FinanceSummary(
            incomes.Sum(i => i.Amount), costs.Sum(e => e.Amount), incomes.Sum(i => i.Amount) - costs.Sum(e => e.Amount),
            costs.Count(e => !HasReceipt(e)));

        var items = all.Where(i => type switch
            {
                "income" => i.Kind == FinanceKind.Income,
                "expense" => i.Kind == FinanceKind.Expense,
                _ => true,
            })
            .Where(i => receipt switch
            {
                "missing" => i.Kind == FinanceKind.Expense && !i.HasReceipt,
                "has" => i.Kind == FinanceKind.Expense && i.HasReceipt,
                _ => true,
            })
            .ToList();

        return new FinanceListResponse(items, summary);
    }

    public async Task<List<int>> GetYearsAsync()
    {
        var businessId = tenant.GetBusinessId();
        var expenseYears = await db.Expenses.AsNoTracking().Where(e => e.BusinessId == businessId).Select(e => e.Date.Year).Distinct().ToListAsync();
        var incomeYears = await db.Incomes.AsNoTracking().Where(i => i.BusinessId == businessId).Select(i => i.Date.Year).Distinct().ToListAsync();
        return expenseYears.Union(incomeYears).OrderByDescending(y => y).ToList();
    }

    /// <summary>
    /// Orders created before finances existed (or whose income row went missing) get their income here.
    /// Demo orders never count, so test data cannot leak into the books. Neither does a store order that
    /// still waits for approval: it is not a sale yet, so it gets no income (and loses one it was given by mistake).
    /// </summary>
    public async Task EnsureIncomeForCompletedOrdersAsync()
    {
        var businessId = tenant.GetBusinessId();

        var premature = await db.Incomes
            .Where(i => i.BusinessId == businessId && db.Orders.Any(o => o.Id == i.OrderId && o.IsPendingApproval))
            .ToListAsync();
        if (premature.Count > 0)
        {
            db.Incomes.RemoveRange(premature);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        var missing = await db.Orders.AsNoTracking().Include(o => o.Items)
            .Where(o => o.BusinessId == businessId && !o.IsDeleted && !o.IsPendingApproval
                        && !db.Incomes.Any(i => i.OrderId == o.Id))
            .ToListAsync();
        if (missing.Count == 0) return;

        var testPrefix = await db.Settings.AsNoTracking()
            .Where(s => s.BusinessId == businessId).Select(s => s.TestOrderPrefix).FirstOrDefaultAsync();

        foreach (var order in missing.Where(o => !OrdersService.IsTestCustomer(o.Customer, testPrefix)))
            db.Incomes.Add(OrderIncomeFactory.Create(order, order.Items));

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // A parallel request created the same income first (unique per order); nothing is missing then.
        }

        db.ChangeTracker.Clear();
    }

}
