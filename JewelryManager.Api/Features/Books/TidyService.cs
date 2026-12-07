using JewelryManager.Api.Auth;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books.Dtos;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Books;

/// <summary>
/// The tidy-up of all the books at once. For now it only looks: how messy they are, year by year, and what the
/// tidy-up would do. Nothing is changed here.
/// </summary>
public class TidyService(AppDbContext db, CurrentUserAccessor tenant)
{
    public async Task<TidyPreviewResponse> PreviewAsync()
    {
        var input = await ReadAsync();
        var plan = TidyPlanner.Plan(input);
        var suppliers = input.Suppliers.ToDictionary(s => s.Id);

        bool MissingReceipt(TidyExpense e) =>
            !e.HasReceipt && !e.NoReceiptNeeded && (e.SupplierId is not { } s || !suppliers.TryGetValue(s, out var sup) || sup.ReceiptExpected);

        var years = input.Expenses.Select(e => e.Date.Year).Concat(input.Charges.Select(c => c.Date.Year)).Distinct().OrderByDescending(y => y)
            .Select(year =>
            {
                var of = input.Expenses.Where(e => e.Date.Year == year).ToList();
                return new TidyYear(
                    year, of.Count,
                    of.Count(e => e.CategoryId is null),
                    of.Count(e => e.SupplierId is null),
                    of.Count(MissingReceipt),
                    of.Count(e => !e.HasCharge && !e.PaidOutsideBank),
                    input.Charges.Count(c => c.Date.Year == year));
            }).ToList();

        return new TidyPreviewResponse(
            years,
            input.Suppliers.Count(s => s.IsProvisional),
            input.Expenses.Count(e => e.PossibleDuplicateOfId is not null),
            new TidyActions(
                plan.CategoryFills.Count, plan.SupplierDefaults.Count, plan.ChargeLinks.Count, plan.Merges.Count,
                plan.ExpensesFromCharges.Count, plan.IgnoredCharges.Count, plan.ChargesUnknownPayee, plan.ChargesAmbiguous));
    }

    private async Task<TidyInput> ReadAsync()
    {
        var businessId = tenant.GetBusinessId();
        var withReceipt = (await db.ExpenseDocuments.AsNoTracking().Where(l => l.BusinessId == businessId).Select(l => l.ExpenseId).Distinct().ToListAsync()).ToHashSet();
        var withCharge = (await db.ExpenseStatementLines.AsNoTracking().Where(l => l.BusinessId == businessId).Select(l => l.ExpenseId).Distinct().ToListAsync()).ToHashSet();

        var expenses = (await db.Expenses.AsNoTracking().Where(e => e.BusinessId == businessId).ToListAsync())
            .Select(e => new TidyExpense(e.Id, e.Date, e.Amount, e.SupplierId, e.CategoryId, e.PaidOutsideBank, e.NoReceiptNeeded,
                withReceipt.Contains(e.Id), withCharge.Contains(e.Id), e.PossibleDuplicateOfId))
            .ToList();

        var suppliers = await db.Suppliers.AsNoTracking().Where(s => s.BusinessId == businessId)
            .Select(s => new TidySupplier(s.Id, s.DefaultCategoryId, s.ReceiptExpected, s.IgnoreCharges, s.IsProvisional))
            .ToListAsync();
        var payees = await PayeeMatcherAsync(businessId);

        var charges = (await db.StatementLines.AsNoTracking()
                .Where(l => l.BusinessId == businessId && l.Status == StatementLineStatus.Pending && l.Amount > 0)
                .ToListAsync())
            .Select(l => new TidyCharge(l.Id, l.Date, l.Amount, payees(l.Description)))
            .ToList();

        var vatCategories = (await db.CostCategories.AsNoTracking().Where(c => c.BusinessId == businessId && c.IsVatPayment).Select(c => c.Id).ToListAsync()).ToHashSet();
        return new TidyInput(expenses, charges, suppliers, vatCategories);
    }

    // The same rule as recognising a bank payee one charge at a time (an exact spelling, or one known spelling
    // inside it), done in memory for all the charges at once.
    private async Task<Func<string, Guid?>> PayeeMatcherAsync(Guid businessId)
    {
        var aliases = await db.SupplierAliases.AsNoTracking().Where(a => a.BusinessId == businessId).Select(a => new { a.Key, a.SupplierId }).ToListAsync();
        var names = await db.Suppliers.AsNoTracking().Where(s => s.BusinessId == businessId).Select(s => new { s.Id, s.Name }).ToListAsync();
        var exact = new Dictionary<string, Guid>();
        foreach (var a in aliases) exact.TryAdd(a.Key, a.SupplierId);
        foreach (var n in names) exact.TryAdd(SupplierNames.Key(n.Name), n.Id);

        return payee =>
        {
            var key = SupplierNames.Key(payee);
            if (key.Length < 3) return null;
            if (exact.TryGetValue(key, out var id)) return id;
            var owners = aliases.Where(a => SupplierNames.Overlap(key, a.Key)).Select(a => a.SupplierId).Distinct().ToList();
            return owners.Count == 1 ? owners[0] : null;
        };
    }
}
