using JewelryManager.Api.Auth;
using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books.Dtos;
using JewelryManager.Api.Features.Expenses;
using JewelryManager.Api.Features.Expenses.Dtos;
using JewelryManager.Api.Features.Payments;
using JewelryManager.Api.Features.RecurringCharges;
using JewelryManager.Api.Features.RecurringCharges.Dtos;
using JewelryManager.Api.Features.Suppliers;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Books;

/// <summary>
/// The short list of things the system could not settle by itself. Everything else happens without her;
/// this is the one place she decides. Items are worked out each time from the records, never stored.
/// </summary>
public class InboxService(
    AppDbContext db, CurrentUserAccessor tenant, ExpensesService expenses, ExpenseIntakeService intake,
    SuppliersService suppliers, RecurringChargesService recurring)
{
    // Charges older than this many months are not listed one by one (they were before the books started).
    private const int WindowMonths = 2;

    // A receipt's charge usually shows within days; only after this long is it worth asking about.
    private const int AwaitingChargeDays = 14;

    public async Task<InboxResponse> ListAsync()
    {
        var businessId = tenant.GetBusinessId();
        var today = BooksClock.Today();
        var windowStart = new DateOnly(today.Year, today.Month, 1).AddMonths(-WindowMonths);
        var items = new List<InboxItem>();

        // Charges nobody explained yet.
        var open = await db.StatementLines.AsNoTracking()
            .Where(l => l.BusinessId == businessId && l.Status == StatementLineStatus.Pending && l.Amount > 0)
            .OrderByDescending(l => l.Date).ToListAsync();
        var waiting = open.Count == 0 ? [] : await WaitingForChargeAsync(businessId, open.Min(l => l.Date));
        var singles = new List<(StatementLine Line, List<Expense> Candidates)>();
        foreach (var line in open)
        {
            // The exact amount first; a near one (a price change, a foreign currency) only when nothing is exact.
            var sameMonth = waiting.Where(e => BankMatching.DatesFit(e.Date, line.Date)).ToList();
            var exact = sameMonth.Where(e => BankMatching.AmountsFit(e.Amount, line.Amount)).ToList();
            var candidates = (exact.Count > 0 ? exact : sameMonth.Where(e => BankMatching.AmountsFit(e.Amount, line.Amount, 5)))
                .OrderBy(e => Math.Abs(e.Date.DayNumber - line.Date.DayNumber)).Take(3).ToList();
            candidates.AddRange((await PartlyPaidOfPayeeAsync(businessId, line)).Where(e => candidates.All(c => c.Id != e.Id)).Take(3));
            singles.Add((line, candidates));
        }

        // Many charges of one name with nothing to match (a subscription, a shop she buys from often): one
        // question for all of them. BIT and PayBox are never grouped: each transfer paid someone else.
        var groups = singles
            .Where(s => s.Candidates.Count == 0 && !SupplierNames.IsGenericPayee(s.Line.Description))
            .GroupBy(s => SupplierNames.Key(s.Line.Description))
            .Where(g => g.Key.Length >= 3 && g.Count() >= 2)
            .OrderByDescending(g => g.Count())
            .ToList();
        var grouped = groups.SelectMany(g => g.Select(s => s.Line.Id)).ToHashSet();
        foreach (var g in groups)
        {
            var lines = g.Select(s => s.Line).OrderBy(l => l.Date).ToList();
            items.Add(new InboxItem(InboxKind.ChargeGroup, $"group:{g.Key}", SupplierNames.WithoutReference(lines[^1].Description),
                $"{lines.Count} חיובים · {lines[0].Date:dd/MM/yy} עד {lines[^1].Date:dd/MM/yy}", lines.Sum(l => l.Amount), lines[^1].Date,
                null, null, null, null, null, null, null, null, lines.Select(l => l.Id).ToList()));
        }
        foreach (var (line, candidates) in singles.Where(s => !grouped.Contains(s.Line.Id)))
            items.Add(new InboxItem(InboxKind.Charge, $"charge:{line.Id}", line.Description, line.Source == StatementSource.Card ? "כרטיס אשראי" : "בנק",
                line.Amount, line.Date, line.Id, null, null, null, null, null, null,
                candidates.Count == 0 ? null : await expenses.ToResponsesAsync(candidates)));

        // Receipts that wait for details (the reader could not tell the amount).
        var linkedDocs = db.ExpenseDocuments.Select(l => l.DocumentId);
        var loose = await db.Documents.AsNoTracking()
            .Where(d => d.BusinessId == businessId && !d.Dismissed && !linkedDocs.Contains(d.Id))
            .OrderByDescending(d => d.UploadedAt).ToListAsync();
        items.AddRange(loose.Select(d => new InboxItem(InboxKind.ReceiptNeedsDetails, $"doc:{d.Id}",
            d.SupplierName ?? d.FileName, "קבלה שמחכה לפרטים", d.Total, d.DocumentDate, null, null, d.Id, null, null, null, null, null)));

        // Expenses missing a receipt, or waiting too long for their charge, and suspected doubles.
        var recentExpenses = await db.Expenses.AsNoTracking()
            .Where(e => e.BusinessId == businessId && (e.Date >= windowStart || e.PossibleDuplicateOfId != null))
            .ToListAsync();
        foreach (var e in await expenses.ToResponsesAsync(recentExpenses))
        {
            if (e.Status == ExpenseStatus.NeedsReview)
                items.Add(new InboxItem(InboxKind.PossibleDuplicate, $"dup:{e.Id}", e.SupplierName ?? e.Description, "אולי נרשמה פעמיים",
                    e.Amount, e.Date, null, e.Id, null, null, null, null, null,
                    e.PossibleDuplicateOfId is { } other ? [await expenses.GetAsync(other)] : null));
            else if (e.Status == ExpenseStatus.MissingReceipt)
                items.Add(new InboxItem(InboxKind.MissingReceipt, $"receipt:{e.Id}", e.SupplierName ?? e.Description, "חסרה קבלה",
                    e.Amount, e.Date, null, e.Id, null, e.SupplierId, null, null, null, null));
            else if (e.Status is ExpenseStatus.AwaitingCharge && today.DayNumber - e.Date.DayNumber > AwaitingChargeDays)
                items.Add(new InboxItem(InboxKind.AwaitingCharge, $"await:{e.Id}", e.SupplierName ?? e.Description, "החיוב לא הופיע בבנק",
                    e.Amount, e.Date, null, e.Id, null, e.SupplierId, null, null, null, null));
        }

        // Suppliers made by themselves from a new name.
        var provisional = await db.Suppliers.AsNoTracking().Where(s => s.BusinessId == businessId && s.IsProvisional).ToListAsync();
        items.AddRange(provisional.Select(s => new InboxItem(InboxKind.NewSupplier, $"supplier:{s.Id}", s.Name, "ספק חדש: לאשר או לאחד",
            null, null, null, null, null, s.Id, null, null, null, null)));

        // Recurring charges that did not come (this month and last).
        foreach (var month in new[] { today.AddMonths(-1), today })
            foreach (var o in (await recurring.MonthAsync(Months.Of(month))).Where(o => o.State == OccurrenceState.Missing))
                items.Add(new InboxItem(InboxKind.RecurringMissing, $"recurring:{o.ChargeId}:{o.DueDate:yyyy-MM}", o.Description,
                    o.PaidOutsideBank ? "לאשר שהתשלום בוצע" : "חיוב קבוע שלא הגיע", o.ExpectedAmount, o.DueDate,
                    null, null, null, null, o.ChargeId, null, null, null));

        // The month's marketing budget is decided at its start.
        var thisMonth = Months.Of(today);
        if (!await db.MarketingBudgets.AnyAsync(b => b.BusinessId == businessId && b.Month == thisMonth))
            items.Add(new InboxItem(InboxKind.MarketingBudget, $"budget:{thisMonth}", "תקציב שיווק לחודש הזה", "כמה מתכננים להוציא על שיווק החודש?",
                null, null, null, null, null, null, null, null, thisMonth, null));

        // VAT periods that ended and were not paid in full.
        items.AddRange(await VatDueAsync(businessId, today));

        // Deleted orders that still have money received on them.
        var deletedIds = db.Orders.Where(o => o.BusinessId == businessId && o.IsDeleted).Select(o => o.Id);
        var onDeleted = (await db.OrderPayments.AsNoTracking()
                .Where(p => p.BusinessId == businessId && p.OrderId != null && deletedIds.Contains(p.OrderId.Value)).ToListAsync())
            .GroupBy(p => p.OrderId!.Value)
            .Select(g => new { OrderId = g.Key, Label = g.First().OrderLabel, Net = OrderPaymentsService.Net(g) })
            .Where(x => x.Net > 0);
        items.AddRange(onDeleted.Select(x => new InboxItem(InboxKind.DeletedOrderWithPayment, $"deleted:{x.OrderId}", x.Label,
            "ההזמנה נמחקה אבל התקבל עליה כסף. היה החזר?", x.Net, null, null, null, null, null, null, x.OrderId, null, null)));

        return new InboxResponse(items, items.Count);
    }

    // ── Actions on a charge ───────────────────────────────────────────────────

    public async Task<ExpenseResponse> ChargeAsExpenseAsync(Guid lineId, ChargeAsExpenseDto dto)
    {
        var line = await OpenLineAsync(lineId);
        var result = await intake.CreateFromChargeAsync(line, new SaveExpenseDto(
            line.Date, line.Amount, dto.Description, SupplierId: dto.SupplierId, SupplierName: dto.SupplierName ?? (dto.SupplierId is null ? line.Description : null),
            CategoryId: dto.CategoryId, NoReceiptNeeded: dto.NoReceiptNeeded || dto.SupplierNeedsNoReceipt, OrderId: dto.OrderId));

        if (result.SupplierId is { } supplierId)
        {
            var supplier = await db.Suppliers.FirstAsync(s => s.Id == supplierId);
            supplier.IsProvisional = false;
            if (dto.SupplierNeedsNoReceipt) supplier.ReceiptExpected = false;
            await suppliers.LearnPayeeAsync(supplier, line.Description);
            await db.SaveChangesAsync();
        }
        return await expenses.GetAsync(result.Id);
    }

    public async Task<ExpenseResponse> LinkChargeAsync(Guid lineId, Guid expenseId)
    {
        await OpenLineAsync(lineId);
        return await expenses.LinkChargeAsync(expenseId, lineId, null);
    }

    /// <summary>All the charges of one name are expenses of the business, of the supplier she chose.</summary>
    public async Task<int> ChargesAsExpensesAsync(List<Guid> lineIds, ChargeAsExpenseDto dto)
    {
        var done = 0;
        foreach (var lineId in lineIds.Distinct())
        {
            await ChargeAsExpenseAsync(lineId, dto);
            done++;
        }
        return done;
    }

    /// <summary>None of these charges is an expense; optionally neither are the next ones of the name.</summary>
    public async Task IgnoreChargesAsync(List<Guid> lineIds, bool always)
    {
        var ids = lineIds.Distinct().ToList();
        for (var i = 0; i < ids.Count; i++) await IgnoreChargeAsync(ids[i], always && i == 0);
    }

    /// <summary>
    /// A business expense with no receipt (insurance, a fee, a tax): it is complete as it is. With always, the
    /// supplier never gives receipts, so its other and next expenses are complete too.
    /// </summary>
    public async Task NoReceiptAsync(Guid expenseId, bool always)
    {
        var businessId = tenant.GetBusinessId();
        var expense = await db.Expenses.FirstOrDefaultAsync(e => e.Id == expenseId && e.BusinessId == businessId)
            ?? throw new NotFoundException("Expense not found");
        expense.NoReceiptNeeded = true;
        expense.UpdatedAt = DateTime.UtcNow;
        if (always && expense.SupplierId is { } supplierId)
            await db.Suppliers.Where(s => s.Id == supplierId && s.BusinessId == businessId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReceiptExpected, false).SetProperty(x => x.IsProvisional, false));
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// An expense that is not of the business at all (private insurance paid from the account): it goes, and
    /// its charge is filed as not an expense. With always, the next charges of the supplier are filed the same
    /// way and its recurring payment stops being expected. One with a receipt is refused: a receipt is never removed.
    /// </summary>
    public async Task NotBusinessAsync(Guid expenseId, bool always)
    {
        var businessId = tenant.GetBusinessId();
        var expense = await db.Expenses.FirstOrDefaultAsync(e => e.Id == expenseId && e.BusinessId == businessId)
            ?? throw new NotFoundException("Expense not found");
        if (await db.ExpenseDocuments.AnyAsync(l => l.ExpenseId == expenseId))
            throw new BadRequestException("יש להוצאה הזאת קבלה, אז היא נשארת. אפשר למחוק אותה מהרשימה אם צריך.");

        var lineIds = await db.ExpenseStatementLines.Where(l => l.ExpenseId == expenseId).Select(l => l.StatementLineId).ToListAsync();
        await db.StatementLines.Where(l => l.BusinessId == businessId && lineIds.Contains(l.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Status, StatementLineStatus.Ignored));
        if (always && expense.SupplierId is { } supplierId)
            await db.Suppliers.Where(s => s.Id == supplierId && s.BusinessId == businessId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IgnoreCharges, true).SetProperty(x => x.IsProvisional, false));
        if (always && expense.ExpectedChargeId is { } chargeId)
            await db.ExpectedCharges.Where(c => c.Id == chargeId && c.BusinessId == businessId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.IsActive, false));
        await db.Expenses.Where(e => e.BusinessId == businessId && e.PossibleDuplicateOfId == expenseId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.PossibleDuplicateOfId, (Guid?)null));
        db.Expenses.Remove(expense);
        await db.SaveChangesAsync();
    }

    /// <summary>Not an expense (a transfer between accounts, a refund). Optionally always, for this payee.</summary>
    public async Task IgnoreChargeAsync(Guid lineId, bool always)
    {
        var line = await OpenLineAsync(lineId);
        line.Status = StatementLineStatus.Ignored;
        // "Always" never applies to BIT or PayBox: it would hide every transfer, to anyone.
        if (always && !SupplierNames.IsGenericPayee(line.Description))
        {
            var known = await suppliers.MatchPayeeAsync(line.Description);
            var (supplier, created) = known is not null ? (known, false) : await suppliers.ResolveAsync(line.Description, null, AliasSource.Bank);
            if (supplier is not null)
            {
                supplier.IgnoreCharges = true;
                supplier.IsProvisional = false;
                // Made only to remember "not an expense": kept out of her list of suppliers.
                if (created) supplier.IsArchived = true;
            }
        }
        await db.SaveChangesAsync();
    }

    /// <summary>The charge was her salary: an owner draw, not an expense.</summary>
    public async Task ChargeAsDrawAsync(Guid lineId, BooksService books)
    {
        var line = await OpenLineAsync(lineId);
        line.Status = StatementLineStatus.Ignored;
        await db.SaveChangesAsync();
        await books.AddDrawAsync(new SaveDrawDto(line.Date, line.Amount, line.Description), line.Id);
    }

    /// <summary>Charges from before the books started: she files them all as not needed, in one go.</summary>
    public async Task<int> IgnoreOlderAsync(DateOnly before)
    {
        var businessId = tenant.GetBusinessId();
        return await db.StatementLines
            .Where(l => l.BusinessId == businessId && l.Status == StatementLineStatus.Pending && l.Date < before)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Status, StatementLineStatus.Ignored));
    }

    // ── helpers ──

    private async Task<List<Expense>> WaitingForChargeAsync(Guid businessId, DateOnly since)
    {
        var charged = db.ExpenseStatementLines.Select(l => l.ExpenseId);
        return await db.Expenses.AsNoTracking()
            .Where(e => e.BusinessId == businessId && !e.PaidOutsideBank && e.Date >= since.AddMonths(-1) && !charged.Contains(e.Id))
            .ToListAsync();
    }

    // Expenses of the same payee that are not fully paid yet: the charge may be an installment or a balance.
    private async Task<List<Expense>> PartlyPaidOfPayeeAsync(Guid businessId, StatementLine line)
    {
        var supplier = await suppliers.MatchPayeeAsync(line.Description);
        if (supplier is null) return [];
        var from = line.Date.AddMonths(-13);
        var pool = await db.Expenses.AsNoTracking()
            .Where(e => e.BusinessId == businessId && e.SupplierId == supplier.Id && !e.PaidOutsideBank && e.Date >= from && e.Date <= line.Date)
            .ToListAsync();
        var ids = pool.Select(e => e.Id).ToList();
        var charged = await db.ExpenseStatementLines.AsNoTracking().Where(l => ids.Contains(l.ExpenseId))
            .GroupBy(l => l.ExpenseId).Select(g => new { g.Key, Sum = g.Sum(l => l.Amount) })
            .ToDictionaryAsync(x => x.Key, x => x.Sum);
        return pool.Where(e => e.Amount - charged.GetValueOrDefault(e.Id) >= line.Amount - 0.01m && e.Amount > line.Amount + 0.01m)
            .OrderByDescending(e => e.Date).ToList();
    }

    private async Task<List<InboxItem>> VatDueAsync(Guid businessId, DateOnly today)
    {
        var (months, _) = await BooksSettings.ScalarsAsync(db, businessId);
        var rate = await BooksSettings.VatRateAsync(db, businessId);
        var items = new List<InboxItem>();

        // The last two periods that already ended.
        var current = Months.VatPeriodOf(today, months);
        var (currentFrom, _) = Months.Range(current);
        foreach (var start in new[] { currentFrom.AddMonths(-(months == 1 ? 1 : 2)), currentFrom.AddMonths(-(months == 1 ? 2 : 4)) })
        {
            var period = Months.Of(start);
            var (from, to) = Months.VatPeriodRange(period, months);
            var sales = await db.Incomes.AsNoTracking().Where(i => i.BusinessId == businessId && i.Date >= from && i.Date <= to).SumAsync(i => (decimal?)i.Amount) ?? 0;
            if (sales == 0) continue;
            var vatCategories = db.CostCategories.Where(c => c.BusinessId == businessId && c.IsVatPayment).Select(c => c.Id);
            var input = await db.Expenses.AsNoTracking()
                .Where(e => e.BusinessId == businessId && e.Date >= from && e.Date <= to && !(e.CategoryId != null && vatCategories.Contains(e.CategoryId.Value)))
                .SumAsync(e => e.VatAmount ?? 0);
            var paid = await db.Expenses.AsNoTracking().Where(e => e.BusinessId == businessId && e.VatPeriod == period).SumAsync(e => (decimal?)e.Amount) ?? 0;
            var balance = Math.Round(VatMath.Inside(sales, rate) - input - paid, 2);
            if (balance > 1)
                items.Add(new InboxItem(InboxKind.VatPeriodDue, $"vat:{period}", $"מע\"מ {from:MM/yy}–{to:MM/yy}", "נשאר לשלם (הערכה)",
                    balance, to, null, null, null, null, null, null, period, null));
        }
        return items;
    }

    private async Task<StatementLine> OpenLineAsync(Guid lineId)
    {
        var businessId = tenant.GetBusinessId();
        var line = await db.StatementLines.FirstOrDefaultAsync(l => l.Id == lineId && l.BusinessId == businessId)
            ?? throw new NotFoundException("Charge not found");
        if (line.Amount <= 0) throw new BadRequestException("זו לא הוצאה: הכסף נכנס לחשבון");
        return line;
    }
}
