using JewelryManager.Api.Auth;
using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books.Dtos;
using JewelryManager.Api.Features.Finances;
using JewelryManager.Api.Features.Payments;
using JewelryManager.Api.Features.RecurringCharges;
using JewelryManager.Api.Features.RecurringCharges.Dtos;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Books;

/// <summary>
/// The month as she needs to see it: what was sold and received, where the money went (four buckets),
/// the VAT that is not hers, and how much she can safely take. Read-only, computed from the records.
/// </summary>
public class BooksService(
    AppDbContext db, CurrentUserAccessor tenant, RecurringChargesService recurring, FinancesService finances)
{
    private const string NoCategory = "ללא קטגוריה";

    public async Task<MonthResponse> MonthAsync(string month)
    {
        // Orders made before the books existed (or whose income row went missing) get their income first.
        await finances.EnsureIncomeForCompletedOrdersAsync();
        var businessId = tenant.GetBusinessId();
        var (from, to) = Months.Range(month);
        var rate = await BooksSettings.VatRateAsync(db, businessId);
        var settings = await BooksSettings.ScalarsAsync(db, businessId);
        var today = BooksClock.Today();

        var incomes = await db.Incomes.AsNoTracking().Where(i => i.BusinessId == businessId && i.Date >= from && i.Date <= to).ToListAsync();
        var payments = await db.OrderPayments.AsNoTracking().Where(p => p.BusinessId == businessId && p.Date >= from && p.Date <= to).ToListAsync();
        var expenses = await db.Expenses.AsNoTracking().Where(e => e.BusinessId == businessId && e.Date >= from && e.Date <= to).ToListAsync();
        var categories = await db.CostCategories.AsNoTracking().Where(c => c.BusinessId == businessId).ToDictionaryAsync(c => c.Id);

        bool IsVatPayment(Expense e) => e.CategoryId is { } c && categories.TryGetValue(c, out var cat) && cat.IsVatPayment;
        CostBucket BucketOf(Expense e) => e.CategoryId is { } c && categories.TryGetValue(c, out var cat) ? cat.Bucket : CostBucket.Operations;

        var costs = expenses.Where(e => !IsVatPayment(e)).ToList();
        var buckets = Enum.GetValues<CostBucket>().Select(bucket =>
        {
            var inBucket = costs.Where(e => BucketOf(e) == bucket).ToList();
            var byCategory = inBucket
                .GroupBy(e => e.CategoryId)
                .Select(g => new CategoryTotal(g.Key, g.Key is { } id && categories.TryGetValue(id, out var cat) ? cat.Name : NoCategory, g.Sum(e => e.Amount), g.Count()))
                .OrderByDescending(c => c.Total).ToList();
            return new BucketTotal(bucket, inBucket.Sum(e => e.Amount), inBucket.Sum(e => e.VatAmount ?? 0), inBucket.Count, byCategory);
        }).ToList();

        var sold = incomes.Sum(i => i.Amount);
        var received = payments.Where(p => p.Kind != PaymentKind.Refund).Sum(p => p.Amount) + incomes.Where(i => i.OrderId is null).Sum(i => i.Amount);
        var refunded = payments.Where(p => p.Kind == PaymentKind.Refund).Sum(p => p.Amount);
        var spent = costs.Sum(e => e.Amount);

        var vatOnSales = VatMath.Inside(sold, rate);
        var vatOnExpenses = costs.Sum(e => e.VatAmount ?? 0);
        var vat = new VatSummary(rate, vatOnSales, vatOnExpenses, vatOnSales - vatOnExpenses,
            costs.Count(e => e.VatAmount is null && BucketOf(e) != CostBucket.Authorities));

        var occurrences = await recurring.MonthAsync(month);
        var stillDue = to < today ? 0 : occurrences.Where(o => o.State != OccurrenceState.Arrived).Sum(o => o.ExpectedAmount);
        var drawn = await db.OwnerDraws.AsNoTracking().Where(d => d.BusinessId == businessId && d.Date >= from && d.Date <= to).SumAsync(d => (decimal?)d.Amount) ?? 0;

        var paidOut = await PaidOutAsync(businessId, from, to, categories);
        var marketing = await MarketingAsync(businessId, month, buckets.First(b => b.Bucket == CostBucket.Marketing).Total);
        var marketingPlanned = to < today ? 0 : Math.Max(0, marketing.Remaining ?? 0);
        var salary = await HoursSalaryAsync(businessId, incomes);

        var inputs = new DrawInputs(received, refunded, paidOut, Math.Max(0, vat.Owed), stillDue, marketingPlanned, settings.SafetyBuffer);
        var free = SafeToDraw.Calculate(inputs);
        var (canPay, leftToDraw) = SafeToDraw.ForSalary(free, salary.Amount, drawn);
        var draw = new DrawBreakdown(received, refunded, paidOut, inputs.VatToSetAside, stillDue, marketingPlanned, settings.SafetyBuffer, free,
            salary.Amount, canPay, drawn, leftToDraw);

        var orderIds = incomes.Where(i => i.OrderId != null).Select(i => i.OrderId!.Value).ToList();
        var material = await MaterialAsync(orderIds, buckets.First(b => b.Bucket == CostBucket.OrderCosts));

        var orders = await db.Orders.AsNoTracking().Where(o => o.BusinessId == businessId && orderIds.Contains(o.Id))
            .ToDictionaryAsync(o => o.Id, o => new { o.Number, o.Customer });
        var receivedByOrder = (await db.OrderPayments.AsNoTracking()
                .Where(p => p.BusinessId == businessId && p.OrderId != null && orderIds.Contains(p.OrderId.Value)).ToListAsync())
            .GroupBy(p => p.OrderId!.Value).ToDictionary(g => g.Key, g => OrderPaymentsService.Net(g));
        var soldOrders = incomes.OrderByDescending(i => i.Date)
            .Select(i => new SoldOrder(i.Id, i.OrderId, i.OrderId is { } o && orders.TryGetValue(o, out var order) ? order.Number : null,
                i.OrderId is { } c && orders.TryGetValue(c, out var of) ? of.Customer : null, i.Description, i.Date, i.Amount,
                i.OrderId is { } id ? receivedByOrder.GetValueOrDefault(id) : i.Amount))
            .ToList();

        var alerts = await db.Orders.CountAsync(o => o.BusinessId == businessId && !o.IsDeleted && o.StoreAlert != StoreOrderAlert.None);

        return new MonthResponse(
            month, sold, orderIds.Count, received, refunded, spent, buckets,
            expenses.Where(IsVatPayment).Sum(e => e.Amount),
            Math.Round(sold - vatOnSales - (spent - vatOnExpenses), 2),
            vat, occurrences, drawn, draw, marketing, material, soldOrders, alerts,
            salary,
            await AccountAsync(businessId, from, to, occurrences, settings.VatReportingMonths, orderIds));
    }

    private async Task<AccountMonth> AccountAsync(
        Guid businessId, DateOnly from, DateOnly to, List<OccurrenceResponse> occurrences, int vatMonths, List<Guid> orderIds)
    {
        var withReceipt = db.ExpenseDocuments.Select(l => l.ExpenseId);
        var noReceiptSuppliers = db.Suppliers.Where(s => s.BusinessId == businessId && !s.ReceiptExpected).Select(s => s.Id);
        var vatCategories = db.CostCategories.Where(c => c.BusinessId == businessId && c.IsVatPayment).Select(c => c.Id);
        var missing = await db.Expenses.CountAsync(e => e.BusinessId == businessId && e.Date >= from && e.Date <= to && !e.NoReceiptNeeded
            && !withReceipt.Contains(e.Id)
            && !(e.SupplierId != null && noReceiptSuppliers.Contains(e.SupplierId.Value))
            && !(e.CategoryId != null && vatCategories.Contains(e.CategoryId.Value)));

        var finals = await db.Orders.AsNoTracking().Where(o => orderIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.FinalAmount);
        var paid = (await db.OrderPayments.AsNoTracking().Where(p => p.OrderId != null && orderIds.Contains(p.OrderId.Value)).ToListAsync())
            .GroupBy(p => p.OrderId!.Value).ToDictionary(g => g.Key, g => OrderPaymentsService.Net(g));
        var notFullyPaid = finals.Count(o => paid.GetValueOrDefault(o.Key) < o.Value - 0.5m);

        // VAT of a period is paid by the 15th of the month after it ends.
        var period = Months.VatPeriodOf(from, vatMonths);
        var (_, periodEnd) = Months.VatPeriodRange(period, vatMonths);
        var due = new DateOnly(periodEnd.Year, periodEnd.Month, 1).AddMonths(1).AddDays(14);

        return new AccountMonth(
            occurrences.Where(o => o.State == OccurrenceState.Arrived).Sum(o => o.ActualAmount ?? o.ExpectedAmount),
            occurrences.Sum(o => o.ActualAmount ?? o.ExpectedAmount),
            missing, notFullyPaid, due, period);
    }

    /// <summary>
    /// What the business earned: sales without the VAT that is not hers, less what the orders cost and what
    /// running the business cost (all without VAT), then her salary by hours. Tax advances are not costs of the
    /// profit (they are paid from it), so they stay out. A month, or a whole year when month is null.
    /// </summary>
    public async Task<EarningsResponse> EarningsAsync(int year, int? month)
    {
        if (year is < 2000 or > 2100) throw new BadRequestException("Invalid year");
        if (month is < 1 or > 12) throw new BadRequestException("Invalid month");
        await finances.EnsureIncomeForCompletedOrdersAsync();
        var businessId = tenant.GetBusinessId();

        var (from, to) = month is { } m ? Months.Range($"{year:0000}-{m:00}") : (new DateOnly(year, 1, 1), new DateOnly(year, 12, 31));
        var (prevFrom, prevTo) = month is { } pm
            ? Months.Range(Months.Of(new DateOnly(year, pm, 1).AddMonths(-1)))
            : (new DateOnly(year - 1, 1, 1), new DateOnly(year - 1, 12, 31));

        var current = await EarnedAsync(businessId, from, to);
        var previous = await EarnedAsync(businessId, prevFrom, prevTo);

        var ids = current.Incomes.Where(i => i.OrderId != null).Select(i => i.OrderId!.Value).ToList();
        var orders = await db.Orders.AsNoTracking().Where(o => ids.Contains(o.Id)).ToDictionaryAsync(o => o.Id);
        var fallback = await db.Settings.AsNoTracking().Where(s => s.BusinessId == businessId).Select(s => s.LaborHourRate).FirstOrDefaultAsync();
        var lines = current.Incomes
            .Where(i => i.OrderId != null && (i.WorkHours ?? 0) > 0 && orders.ContainsKey(i.OrderId.Value))
            .Select(i =>
            {
                var o = orders[i.OrderId!.Value];
                var rate = i.LaborHourRate ?? fallback;
                return new SalaryOrder(o.Id, o.Number, o.Customer, i.WorkHours!.Value, rate, Math.Round(i.WorkHours!.Value * rate, 2));
            })
            .OrderByDescending(s => s.Salary).ToList();

        return new EarningsResponse(
            month is { } p ? $"{year:0000}-{p:00}" : $"{year:0000}", from, to,
            current.Salary.Amount, current.Salary.Hours, current.Salary.Rate, lines,
            current.Sales, current.Vat, current.OrderCosts, current.Operations, current.Marketing, current.Equipment,
            current.Before, current.TaxAdvances, Math.Round(current.Before - current.TaxAdvances - current.Salary.Amount, 2),
            current.Salary.Hours > 0 ? Math.Round((current.Sales - current.Vat) / current.Salary.Hours, 2) : null,
            previous.Sales == 0 && previous.Salary.Amount == 0 ? null : new EarningsCompare(previous.Sales, previous.Salary.Amount, previous.Before));
    }

    private sealed record Earned(
        List<Income> Incomes, decimal Sales, decimal Vat, decimal OrderCosts, decimal Operations, decimal Marketing,
        decimal Equipment, decimal Before, decimal TaxAdvances, HoursSalary Salary);

    private async Task<Earned> EarnedAsync(Guid businessId, DateOnly from, DateOnly to)
    {
        var rate = await BooksSettings.VatRateAsync(db, businessId);
        var incomes = await db.Incomes.AsNoTracking().Where(i => i.BusinessId == businessId && i.Date >= from && i.Date <= to).ToListAsync();
        var categories = await db.CostCategories.AsNoTracking().Where(c => c.BusinessId == businessId).ToDictionaryAsync(c => c.Id);
        var expenses = await db.Expenses.AsNoTracking().Where(e => e.BusinessId == businessId && e.Date >= from && e.Date <= to).ToListAsync();

        CostBucket BucketOf(Expense e) => e.CategoryId is { } c && categories.TryGetValue(c, out var cat) ? cat.Bucket : CostBucket.Operations;
        decimal Net(Expense e) => e.Amount - (e.VatAmount ?? 0);

        var sales = incomes.Sum(i => i.Amount);
        var vat = VatMath.Inside(sales, rate);
        var orderCosts = Math.Round(expenses.Where(e => BucketOf(e) == CostBucket.OrderCosts).Sum(Net), 2);
        var operations = Math.Round(expenses.Where(e => BucketOf(e) == CostBucket.Operations).Sum(Net), 2);
        var marketing = Math.Round(expenses.Where(e => BucketOf(e) == CostBucket.Marketing).Sum(Net), 2);
        var equipment = Math.Round(expenses.Where(e => BucketOf(e) == CostBucket.Equipment).Sum(Net), 2);
        bool IsVatPayment(Expense e) => e.CategoryId is { } c && categories.TryGetValue(c, out var cat) && cat.IsVatPayment;
        var taxes = Math.Round(expenses.Where(e => BucketOf(e) == CostBucket.Authorities && !IsVatPayment(e)).Sum(e => e.Amount), 2);
        var salary = await HoursSalaryAsync(businessId, incomes);
        return new Earned(incomes, sales, vat, orderCosts, operations, marketing, equipment,
            Math.Round(sales - vat - orderCosts - operations - marketing - equipment, 2), taxes, salary);
    }

    // The same salary the analysis shows: work hours of the month's orders times the rate each was priced with.
    private async Task<HoursSalary> HoursSalaryAsync(Guid businessId, List<Income> incomes)
    {
        var fallback = await db.Settings.AsNoTracking().Where(s => s.BusinessId == businessId).Select(s => s.LaborHourRate).FirstOrDefaultAsync();
        var fromOrders = incomes.Where(i => i.OrderId != null && (i.WorkHours ?? 0) > 0).ToList();
        var hours = fromOrders.Sum(i => i.WorkHours ?? 0);
        var amount = Math.Round(fromOrders.Sum(i => (i.WorkHours ?? 0) * (i.LaborHourRate ?? fallback)), 2);
        return new HoursSalary(amount, hours, hours > 0 ? Math.Round(amount / hours, 2) : fallback);
    }

    /// <summary>
    /// The money that actually left the account in the month: every charge on a statement line dated in the
    /// month (so a purchase in 12 installments weighs one installment a month), plus the expenses of the month
    /// that have no charge (cash, or not charged yet). VAT payments settle the VAT set aside and are left out.
    /// </summary>
    private async Task<decimal> PaidOutAsync(Guid businessId, DateOnly from, DateOnly to, Dictionary<Guid, CostCategory> categories)
    {
        var vatIds = categories.Values.Where(c => c.IsVatPayment).Select(c => c.Id).ToList();
        var charged = await db.ExpenseStatementLines.AsNoTracking()
            .Where(l => l.BusinessId == businessId)
            .Join(db.StatementLines.AsNoTracking(), l => l.StatementLineId, s => s.Id, (l, s) => new { l.ExpenseId, l.Amount, s.Date })
            .Where(x => x.Date >= from && x.Date <= to)
            .Join(db.Expenses.AsNoTracking(), x => x.ExpenseId, e => e.Id, (x, e) => new { x.Amount, e.CategoryId })
            .ToListAsync();
        var withCharges = db.ExpenseStatementLines.Select(l => l.ExpenseId);
        var uncharged = await db.Expenses.AsNoTracking()
            .Where(e => e.BusinessId == businessId && e.Date >= from && e.Date <= to && !withCharges.Contains(e.Id))
            .Select(e => new { e.Amount, e.CategoryId })
            .ToListAsync();

        return charged.Where(x => x.CategoryId is not { } c || !vatIds.Contains(c)).Sum(x => x.Amount)
            + uncharged.Where(x => x.CategoryId is not { } c || !vatIds.Contains(c)).Sum(x => x.Amount);
    }

    /// <summary>The VAT periods of a year: VAT on sales less VAT on purchases, what was paid, and what is left.</summary>
    public async Task<List<VatPeriodResponse>> VatPeriodsAsync(int year)
    {
        if (year is < 2000 or > 2100) throw new BadRequestException("Invalid year");
        var businessId = tenant.GetBusinessId();
        var rate = await BooksSettings.VatRateAsync(db, businessId);
        var (months, _) = await BooksSettings.ScalarsAsync(db, businessId);
        var size = months == 1 ? 1 : 2;
        var today = BooksClock.Today();

        var yearFrom = new DateOnly(year, 1, 1);
        var yearTo = new DateOnly(year, 12, 31);
        var incomes = await db.Incomes.AsNoTracking().Where(i => i.BusinessId == businessId && i.Date >= yearFrom && i.Date <= yearTo).ToListAsync();
        var expenses = await db.Expenses.AsNoTracking().Where(e => e.BusinessId == businessId && e.Date >= yearFrom && e.Date <= yearTo.AddMonths(3)).ToListAsync();
        var vatCategories = (await db.CostCategories.AsNoTracking().Where(c => c.BusinessId == businessId && c.IsVatPayment).Select(c => c.Id).ToListAsync()).ToHashSet();
        var authorities = (await db.CostCategories.AsNoTracking().Where(c => c.BusinessId == businessId && c.Bucket == CostBucket.Authorities).Select(c => c.Id).ToListAsync()).ToHashSet();

        var periods = new List<VatPeriodResponse>();
        for (var m = 1; m <= 12; m += size)
        {
            var period = $"{year:0000}-{m:00}";
            var (from, to) = Months.VatPeriodRange(period, months);
            var sales = incomes.Where(i => i.Date >= from && i.Date <= to).Sum(i => i.Amount);
            var costs = expenses.Where(e => e.Date >= from && e.Date <= to && !(e.CategoryId is { } c && vatCategories.Contains(c))).ToList();
            var vatOnSales = VatMath.Inside(sales, rate);
            var vatOnPurchases = costs.Sum(e => e.VatAmount ?? 0);
            var owed = vatOnSales - vatOnPurchases;
            var paid = expenses.Where(e => e.VatPeriod == period).Sum(e => e.Amount);
            periods.Add(new VatPeriodResponse(period, from, to, sales, vatOnSales, costs.Sum(e => e.Amount), vatOnPurchases,
                owed, paid, Math.Round(owed - paid, 2),
                costs.Count(e => e.VatAmount is null && !(e.CategoryId is { } c && authorities.Contains(c))),
                to >= today));
        }
        return periods;
    }

    // ── Settings ──────────────────────────────────────────────────────────────

    public async Task<BooksSettingsResponse> GetSettingsAsync()
    {
        var businessId = tenant.GetBusinessId();
        var (months, buffer) = await BooksSettings.ScalarsAsync(db, businessId);
        return new BooksSettingsResponse(await BooksSettings.VatRateAsync(db, businessId) * 100, months, buffer, await BooksSettings.MarketingPercentAsync(db, businessId));
    }

    public async Task<BooksSettingsResponse> SaveSettingsAsync(SaveBooksSettingsDto dto)
    {
        var businessId = tenant.GetBusinessId();
        var settings = await db.Settings.FirstOrDefaultAsync(s => s.BusinessId == businessId)
            ?? throw new NotFoundException("Settings not found for this business");
        settings.VatReportingMonths = dto.VatReportingMonths;
        settings.SafetyBuffer = Math.Round(dto.SafetyBuffer, 2);
        if (dto.MarketingPercent is { } percent) settings.MarketingPercent = Math.Round(percent, 2);
        settings.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return await GetSettingsAsync();
    }

    // ── Owner draws ───────────────────────────────────────────────────────────

    public async Task<List<DrawResponse>> DrawsAsync(DateOnly from, DateOnly to)
    {
        var businessId = tenant.GetBusinessId();
        return await db.OwnerDraws.AsNoTracking()
            .Where(d => d.BusinessId == businessId && d.Date >= from && d.Date <= to)
            .OrderByDescending(d => d.Date)
            .Select(d => new DrawResponse(d.Id, d.Date, d.Amount, d.Note, d.StatementLineId != null))
            .ToListAsync();
    }

    /// <summary>
    /// A salary she took. The same money is often told twice (by the button and by the bank transfer), so a
    /// typed draw takes an open transfer of the same amount, and a transfer joins a typed draw that has none.
    /// </summary>
    public async Task<DrawResponse> AddDrawAsync(SaveDrawDto dto, Guid? lineId = null)
    {
        var businessId = tenant.GetBusinessId();
        var amount = Math.Round(dto.Amount, 2);
        if (lineId is null)
        {
            var open = await db.StatementLines
                .Where(l => l.BusinessId == businessId && l.Status == StatementLineStatus.Pending && l.Amount == amount
                    && l.Source == StatementSource.Bank && l.Date >= dto.Date.AddDays(-31) && l.Date <= dto.Date.AddDays(31))
                .ToListAsync();
            // A salary leaves by bank transfer; taken only when exactly one transfer fits.
            var fits = open.Where(l => BankMatching.DatesFit(dto.Date, l.Date)).ToList();
            var line = fits.Count == 1 ? fits[0] : null;
            if (line is not null)
            {
                line.Status = StatementLineStatus.Ignored;
                lineId = line.Id;
            }
        }
        else
        {
            var lineDate = dto.Date;
            var typed = await db.OwnerDraws
                .Where(d => d.BusinessId == businessId && d.StatementLineId == null && d.Amount == amount
                    && d.Date >= lineDate.AddDays(-31) && d.Date <= lineDate.AddDays(31))
                .ToListAsync();
            var same = typed.Where(d => BankMatching.DatesFit(d.Date, lineDate)).OrderBy(d => Math.Abs(d.Date.DayNumber - lineDate.DayNumber)).FirstOrDefault();
            if (same is not null)
            {
                same.StatementLineId = lineId;
                await db.SaveChangesAsync();
                return new DrawResponse(same.Id, same.Date, same.Amount, same.Note, true);
            }
        }

        var draw = new OwnerDraw
        {
            Id = Guid.NewGuid(), BusinessId = businessId, Date = dto.Date, Amount = amount,
            Note = string.IsNullOrWhiteSpace(dto.Note) ? null : dto.Note.Trim(), StatementLineId = lineId, CreatedAt = DateTime.UtcNow,
        };
        db.OwnerDraws.Add(draw);
        await db.SaveChangesAsync();
        return new DrawResponse(draw.Id, draw.Date, draw.Amount, draw.Note, lineId != null);
    }

    public async Task DeleteDrawAsync(Guid id)
    {
        var businessId = tenant.GetBusinessId();
        var draw = await db.OwnerDraws.FirstOrDefaultAsync(d => d.Id == id && d.BusinessId == businessId)
            ?? throw new NotFoundException("Draw not found");

        // A draw that came from the bank sends its line back to the inbox.
        if (draw.StatementLineId is { } lineId)
            await db.StatementLines.Where(l => l.Id == lineId).ExecuteUpdateAsync(s => s.SetProperty(l => l.Status, StatementLineStatus.Pending));
        db.OwnerDraws.Remove(draw);
        await db.SaveChangesAsync();
    }

    // ── Marketing budget ──────────────────────────────────────────────────────

    public async Task SetBudgetAsync(string month, decimal amount)
    {
        Months.Range(month);
        var businessId = tenant.GetBusinessId();
        var row = await db.MarketingBudgets.FirstOrDefaultAsync(b => b.BusinessId == businessId && b.Month == month);
        if (row is null) db.MarketingBudgets.Add(new MarketingBudget { Id = Guid.NewGuid(), BusinessId = businessId, Month = month, Amount = Math.Round(amount, 2) });
        else row.Amount = Math.Round(amount, 2);
        await db.SaveChangesAsync();
    }

    private async Task<MarketingSummary> MarketingAsync(Guid businessId, string month, decimal spent)
    {
        var next = Months.Of(Months.Range(month).From.AddMonths(1));
        var budgets = (await db.MarketingBudgets.AsNoTracking().Where(b => b.BusinessId == businessId).ToListAsync())
            .Where(b => string.CompareOrdinal(b.Month, next) <= 0)
            .OrderByDescending(b => b.Month).ToList();
        var current = budgets.FirstOrDefault(b => b.Month == month);
        var nextBudget = budgets.FirstOrDefault(b => b.Month == next);
        var lastSet = budgets.FirstOrDefault(b => string.CompareOrdinal(b.Month, month) < 0);

        var percent = await BooksSettings.MarketingPercentAsync(db, businessId);
        var (expectedNow, fromLastYear) = await ExpectedSalesAsync(businessId, month);
        var (expectedNext, nextFromLastYear) = await ExpectedSalesAsync(businessId, next);
        // Without any sales to go by, the last budget she set is the best guess.
        decimal? Suggest(decimal expected, decimal? fallback) => expected > 0 ? MarketingMath.Suggest(expected, percent) : fallback;

        return new MarketingSummary(
            current?.Amount, spent, current is null ? null : current.Amount - spent, Suggest(expectedNow, lastSet?.Amount),
            next, nextBudget?.Amount, Suggest(expectedNext, current?.Amount ?? lastSet?.Amount), percent, nextFromLastYear);
    }

    /// <summary>
    /// The sales a month will probably have: the same month last year (jewelry sells by season), or, without it,
    /// the average of the three months before the month.
    /// </summary>
    private async Task<(decimal Expected, bool FromLastYear)> ExpectedSalesAsync(Guid businessId, string month)
    {
        var (from, to) = Months.Range(month);
        var lastYear = await db.Incomes.AsNoTracking()
            .Where(i => i.BusinessId == businessId && i.Date >= from.AddYears(-1) && i.Date <= to.AddYears(-1))
            .SumAsync(i => (decimal?)i.Amount) ?? 0;
        if (lastYear > 0) return (lastYear, true);
        var recent = await db.Incomes.AsNoTracking()
            .Where(i => i.BusinessId == businessId && i.Date >= from.AddMonths(-3) && i.Date < from)
            .SumAsync(i => (decimal?)i.Amount) ?? 0;
        return (recent / 3, false);
    }

    // What the sold orders' material should have cost, next to what was bought for orders (both without VAT).
    private async Task<MaterialSummary> MaterialAsync(List<Guid> orderIds, BucketTotal orderCosts)
    {
        var lines = await db.OrderLineItems.AsNoTracking().Where(l => orderIds.Contains(l.OrderId))
            .Select(l => new { l.OrderId, l.ExpectedMaterialCost, l.Quantity }).ToListAsync();
        var expected = lines.Sum(l => (l.ExpectedMaterialCost ?? 0) * l.Quantity);
        var without = lines.Where(l => l.ExpectedMaterialCost is null).Select(l => l.OrderId).Distinct().Count();
        return new MaterialSummary(Math.Round(expected, 2), Math.Round(orderCosts.Total - orderCosts.Vat, 2), without);
    }
}
