using JewelryManager.Api.Auth;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books.Dtos;
using JewelryManager.Api.Features.Expenses;
using JewelryManager.Api.Features.Expenses.Dtos;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Books;

/// <summary>
/// The tidy-up of all the books at once: first a look (how messy they are, year by year, and what it would do),
/// then the doing, which works the plan out again from the books as they are at that moment. Running it twice
/// does nothing the second time. Suppliers are never created and receipts are never removed.
/// </summary>
public class TidyService(AppDbContext db, CurrentUserAccessor tenant, ExpensesService expenses, ExpenseIntakeService intake)
{
    public async Task<TidyResultResponse> ApplyAsync()
    {
        var businessId = tenant.GetBusinessId();
        var plan = TidyPlanner.Plan(await ReadAsync());
        var skipped = 0;

        // Categories, in one save.
        var learnedIds = plan.SupplierDefaults.Select(d => d.SupplierId).ToList();
        foreach (var supplier in await db.Suppliers.Where(s => s.BusinessId == businessId && learnedIds.Contains(s.Id)).ToListAsync())
            supplier.DefaultCategoryId = plan.SupplierDefaults.First(d => d.SupplierId == supplier.Id).CategoryId;
        var fillIds = plan.CategoryFills.Select(f => f.ExpenseId).ToList();
        foreach (var expense in await db.Expenses.Where(e => e.BusinessId == businessId && fillIds.Contains(e.Id) && e.CategoryId == null).ToListAsync())
        {
            expense.CategoryId = plan.CategoryFills.First(f => f.ExpenseId == expense.Id).CategoryId;
            expense.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync();

        // The rest one by one, through the same paths she uses, so each step keeps their rules. One that fails
        // (the books changed meanwhile) is skipped and stays a question.
        async Task<bool> Try(Func<Task> step)
        {
            try { await step(); return true; }
            catch (Exception) { db.ChangeTracker.Clear(); skipped++; return false; }
        }

        var linked = 0;
        foreach (var (chargeId, expenseId) in plan.ChargeLinks.Concat(plan.TransferLinks))
            if (await Try(() => expenses.LinkChargeAsync(expenseId, chargeId, null))) linked++;

        var merged = 0;
        foreach (var (removeId, keepId) in plan.Merges)
            if (await Try(() => expenses.MergeIntoAsync(removeId, keepId))) merged++;

        var created = 0;
        var receiptFree = (await db.Suppliers.AsNoTracking().Where(s => s.BusinessId == businessId && !s.ReceiptExpected).Select(s => s.Id).ToListAsync()).ToHashSet();
        foreach (var (chargeId, supplierId) in plan.ExpensesFromCharges)
        {
            var line = await db.StatementLines.FirstOrDefaultAsync(l => l.Id == chargeId && l.BusinessId == businessId && l.Status == StatementLineStatus.Pending);
            if (line is null) { skipped++; continue; }
            if (await Try(() => intake.CreateFromChargeAsync(line, new SaveExpenseDto(line.Date, line.Amount, null, SupplierId: supplierId, NoReceiptNeeded: receiptFree.Contains(supplierId)))))
                created++;
        }

        var ignored = await db.StatementLines
            .Where(l => l.BusinessId == businessId && plan.IgnoredCharges.Contains(l.Id) && l.Status == StatementLineStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Status, StatementLineStatus.Ignored));

        return new TidyResultResponse(plan.CategoryFills.Count, plan.SupplierDefaults.Count, linked, merged, created, ignored, skipped,
            plan.ChargesUnknownPayee + plan.ChargesAmbiguous);
    }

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
                plan.CategoryFills.Count, plan.SupplierDefaults.Count, plan.ChargeLinks.Count, plan.TransferLinks.Count, plan.Merges.Count,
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
            .Select(l => new TidyCharge(l.Id, l.Date, l.Amount, payees(l.Description), SupplierNames.IsGenericPayee(l.Description)))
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
            if (SupplierNames.IsGenericPayee(payee)) return null;
            var key = SupplierNames.Key(payee);
            if (key.Length < 3) return null;
            if (exact.TryGetValue(key, out var id)) return id;
            var owners = aliases.Where(a => SupplierNames.Overlap(key, a.Key)).Select(a => a.SupplierId).Distinct().ToList();
            return owners.Count == 1 ? owners[0] : null;
        };
    }
}
