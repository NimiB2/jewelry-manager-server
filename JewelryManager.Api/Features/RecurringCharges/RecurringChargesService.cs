using JewelryManager.Api.Auth;
using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books;
using JewelryManager.Api.Features.Expenses;
using JewelryManager.Api.Features.Expenses.Dtos;
using JewelryManager.Api.Features.RecurringCharges.Dtos;
using JewelryManager.Api.Features.Suppliers;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.RecurringCharges;

/// <summary>
/// Charges that come back on their own. They are expectations, not expenses: the real charge, when it
/// comes from the bank, becomes the expense of that month. One paid outside the bank she confirms herself.
/// </summary>
public class RecurringChargesService(AppDbContext db, CurrentUserAccessor tenant, SuppliersService suppliers, ExpenseIntakeService intake)
{
    // A charge counts as missing only a few days after its due date (banks are late sometimes).
    public const int GraceDays = 5;

    public async Task<List<RecurringChargeResponse>> ListAsync()
    {
        var businessId = tenant.GetBusinessId();
        var charges = await db.ExpectedCharges.AsNoTracking().Where(c => c.BusinessId == businessId)
            .OrderByDescending(c => c.IsActive).ThenBy(c => c.DayOfMonth).ToListAsync();
        var supplierNames = await db.Suppliers.AsNoTracking().Where(s => s.BusinessId == businessId).ToDictionaryAsync(s => s.Id, s => s.Name);
        var categoryNames = await db.CostCategories.AsNoTracking().Where(c => c.BusinessId == businessId).ToDictionaryAsync(c => c.Id, c => c.Name);
        var today = BooksClock.Today();

        return charges.Select(c => new RecurringChargeResponse(
            c.Id, c.Description, c.Amount, c.EveryMonths, c.DayOfMonth, c.StartDate,
            c.SupplierId, c.SupplierId is { } s ? supplierNames.GetValueOrDefault(s) : null,
            c.CategoryId, c.CategoryId is { } k ? categoryNames.GetValueOrDefault(k) : null,
            c.TolerancePercent, c.NoReceiptNeeded, c.PaidOutsideBank, c.IsActive,
            c.IsActive ? NextDue(c, today) : null)).ToList();
    }

    public async Task<RecurringChargeResponse> CreateAsync(SaveRecurringChargeDto dto)
    {
        var charge = new ExpectedCharge { Id = Guid.NewGuid(), BusinessId = tenant.GetBusinessId(), CreatedAt = DateTime.UtcNow };
        await ApplyAsync(charge, dto);
        db.ExpectedCharges.Add(charge);
        await db.SaveChangesAsync();
        return (await ListAsync()).First(c => c.Id == charge.Id);
    }

    public async Task<RecurringChargeResponse> UpdateAsync(Guid id, SaveRecurringChargeDto dto)
    {
        var charge = await FindAsync(id);
        await ApplyAsync(charge, dto);
        await db.SaveChangesAsync();
        return (await ListAsync()).First(c => c.Id == id);
    }

    /// <summary>Stops expecting it. The expenses it already had stay as they are.</summary>
    public async Task DeleteAsync(Guid id)
    {
        db.ExpectedCharges.Remove(await FindAsync(id));
        await db.SaveChangesAsync();
    }

    /// <summary>Every charge due in the month, with whether it came.</summary>
    public async Task<List<OccurrenceResponse>> MonthAsync(string month)
    {
        var businessId = tenant.GetBusinessId();
        var (from, to) = Months.Range(month);
        var charges = await db.ExpectedCharges.AsNoTracking().Where(c => c.BusinessId == businessId && c.IsActive).ToListAsync();
        var due = charges.Where(c => ExpectedChargeSchedule.OccursIn(c, from.Year, from.Month)).ToList();
        if (due.Count == 0) return [];

        var ids = due.Select(c => c.Id).ToList();
        var arrived = await db.Expenses.AsNoTracking()
            .Where(e => e.BusinessId == businessId && e.ExpectedChargeId != null && ids.Contains(e.ExpectedChargeId.Value)
                && e.Date >= from.AddDays(-BankMatching.MonthEdgeDays) && e.Date <= to.AddDays(BankMatching.MonthEdgeDays))
            .ToListAsync();
        var today = BooksClock.Today();

        return due.Select(c =>
        {
            var date = ExpectedChargeSchedule.DueDate(c, from.Year, from.Month);
            var expense = arrived.Where(e => e.ExpectedChargeId == c.Id && BankMatching.DatesFit(date, e.Date)).OrderBy(e => Math.Abs(e.Date.DayNumber - date.DayNumber)).FirstOrDefault();
            var state = expense is not null ? OccurrenceState.Arrived
                : today.DayNumber > date.DayNumber + GraceDays ? OccurrenceState.Missing
                : OccurrenceState.Upcoming;
            return new OccurrenceResponse(c.Id, c.Description, c.Amount, date, state, expense?.Id, expense?.Amount, c.PaidOutsideBank);
        }).OrderBy(o => o.DueDate).ToList();
    }

    /// <summary>She confirms a charge was paid (cash, standing order outside the connected accounts).</summary>
    public async Task<IntakeResult> MarkPaidAsync(Guid id, MarkPaidDto dto)
    {
        var charge = await FindAsync(id);
        return await intake.CreateManualAsync(new SaveExpenseDto(
            dto.DueDate, dto.Amount ?? charge.Amount, charge.Description,
            SupplierId: charge.SupplierId, CategoryId: charge.CategoryId, NoReceiptNeeded: charge.NoReceiptNeeded,
            PaidOutsideBank: true, ExpectedChargeId: charge.Id, Force: true));
    }

    public static DateOnly? NextDue(ExpectedCharge c, DateOnly today)
    {
        for (var i = 0; i <= 24; i++)
        {
            var month = new DateOnly(today.Year, today.Month, 1).AddMonths(i);
            if (!ExpectedChargeSchedule.OccursIn(c, month.Year, month.Month)) continue;
            var due = ExpectedChargeSchedule.DueDate(c, month.Year, month.Month);
            if (i > 0 || due >= today) return due;
        }
        return null;
    }

    private async Task ApplyAsync(ExpectedCharge charge, SaveRecurringChargeDto dto)
    {
        var businessId = tenant.GetBusinessId();
        Guid? supplierId = dto.SupplierId;
        if (supplierId is { } s && !await db.Suppliers.AnyAsync(x => x.Id == s && x.BusinessId == businessId))
            throw new BadRequestException("Unknown supplier");
        if (supplierId is null && !string.IsNullOrWhiteSpace(dto.SupplierName))
            supplierId = (await suppliers.ResolveAsync(dto.SupplierName, null, AliasSource.Manual)).Supplier?.Id;
        if (dto.CategoryId is { } c && !await db.CostCategories.AnyAsync(x => x.Id == c && x.BusinessId == businessId))
            throw new BadRequestException("Unknown category");

        charge.Description = dto.Description.Trim();
        charge.Amount = Math.Round(dto.Amount, 2);
        charge.EveryMonths = dto.EveryMonths;
        charge.DayOfMonth = dto.DayOfMonth;
        charge.StartDate = new DateOnly(dto.StartDate.Year, dto.StartDate.Month, 1);
        charge.SupplierId = supplierId;
        charge.CategoryId = dto.CategoryId ?? (supplierId is { } sid ? await db.Suppliers.Where(x => x.Id == sid).Select(x => x.DefaultCategoryId).FirstOrDefaultAsync() : null);
        charge.TolerancePercent = dto.TolerancePercent;
        charge.NoReceiptNeeded = dto.NoReceiptNeeded;
        charge.PaidOutsideBank = dto.PaidOutsideBank;
        charge.IsActive = dto.IsActive;
        if (charge.Description.Length == 0) throw new BadRequestException("A description is required");
    }

    private async Task<ExpectedCharge> FindAsync(Guid id)
    {
        var businessId = tenant.GetBusinessId();
        return await db.ExpectedCharges.FirstOrDefaultAsync(c => c.Id == id && c.BusinessId == businessId)
            ?? throw new NotFoundException("Recurring charge not found");
    }
}
