using JewelryManager.Api.Auth;
using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books;
using JewelryManager.Api.Features.Documents;
using JewelryManager.Api.Features.Expenses.Dtos;
using JewelryManager.Api.Features.Suppliers;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Expenses;

/// <summary>
/// The one gate every expense comes through: a typed form, a receipt (app or WhatsApp), a bank or card
/// charge, a recurring charge. Each way ends in the same four outcomes, and the same rules keep a payment
/// from being counted twice: the very same file, the same invoice number, the same supplier-amount-date,
/// and a charge that belongs to an expense already there.
/// </summary>
public class ExpenseIntakeService(
    AppDbContext db, CurrentUserAccessor tenant, ExpensesService expenses, SuppliersService suppliers, DocumentsService documents)
{
    // Same supplier and amount within this many days is the same payment unless she says otherwise.
    private const int DuplicateDays = 3;

    // A foreign-currency receipt and its shekel charge differ by the exchange rate and the card fee.
    private const decimal ForeignTolerancePercent = 5;

    // ── A typed expense ───────────────────────────────────────────────────────

    public async Task<IntakeResult> CreateManualAsync(SaveExpenseDto dto, AliasSource source = AliasSource.Manual)
    {
        var businessId = tenant.GetBusinessId();
        var expense = NewExpense(businessId);
        await expenses.ApplyAsync(expense, dto, source);

        if (!dto.Force && expense.SupplierId is not null)
        {
            var same = await SamePaymentAsync(expense.SupplierId.Value, expense.Amount, expense.Date, null);
            if (same is not null)
            {
                db.ChangeTracker.Clear();
                return new IntakeResult(IntakeOutcome.Duplicate, await expenses.GetAsync(same.Id), null,
                    "כבר יש הוצאה מאותו ספק, באותו סכום ובאותם ימים. אם זו הוצאה אחרת, אפשר לשמור בכל זאת");
            }
        }

        db.Expenses.Add(expense);
        await db.SaveChangesAsync();
        if (!expense.PaidOutsideBank)
        {
            await TryLinkOpenChargeAsync(expense);
            await LinkWaitingInstallmentsAsync(expense);
        }
        return new IntakeResult(IntakeOutcome.Created, await expenses.GetAsync(expense.Id), null, "ההוצאה נשמרה");
    }

    // ── A receipt ─────────────────────────────────────────────────────────────

    /// <summary>
    /// "Upload and forget": the receipt is stored and read, its supplier found (or created provisionally),
    /// and it joins the expense it belongs to, or becomes a new one. Never blocks on a question.
    /// </summary>
    public async Task<IntakeResult> FromUploadAsync(string fileName, long length, Stream content, DocumentSource source)
    {
        var stored = await documents.StoreAsync(fileName, length, content, source);
        var document = await db.Documents.FirstAsync(d => d.Id == stored.Document.Id);

        if (stored.SameFile is not null)
        {
            var linked = await LinkedExpenseIdAsync(document.Id);
            if (linked is not null)
                return new IntakeResult(IntakeOutcome.Duplicate, await expenses.GetAsync(linked.Value), document.Id, "הקבלה הזו כבר הועלתה");
        }

        return await PlaceDocumentAsync(document);
    }

    /// <summary>Places a stored receipt that has no expense yet (also used after its details were typed in the inbox).</summary>
    public async Task<IntakeResult> PlaceDocumentAsync(Document document)
    {
        var businessId = tenant.GetBusinessId();

        // The same invoice number from the same supplier is the same invoice, even as another file.
        if (document.SupplierTaxId is not null && document.DocumentNumber is not null)
        {
            var twin = await db.Documents.AsNoTracking()
                .Where(d => d.BusinessId == businessId && d.Id != document.Id && !d.Dismissed
                    && d.SupplierTaxId == document.SupplierTaxId && d.DocumentNumber == document.DocumentNumber)
                .Select(d => d.Id).FirstOrDefaultAsync();
            var twinExpense = twin == Guid.Empty ? null : await LinkedExpenseIdAsync(twin);
            if (twinExpense is not null)
            {
                document.Dismissed = true;
                await db.SaveChangesAsync();
                return new IntakeResult(IntakeOutcome.Duplicate, await expenses.GetAsync(twinExpense.Value), document.Id,
                    $"חשבונית {document.DocumentNumber} כבר במערכת");
            }
        }

        if (document.Total is not > 0)
            return new IntakeResult(IntakeOutcome.NeedsDetails, null, document.Id, "הקבלה נשמרה. לא הצלחתי לקרוא את הסכום, היא מחכה בתיבה להשלמה");

        var (supplier, _) = await suppliers.ResolveAsync(document.SupplierName, document.SupplierTaxId, AliasSource.Document);
        var date = document.DocumentDate ?? BooksClock.Today();
        var foreign = document.Currency != "ILS";

        // An expense typed earlier (or made from a charge) that is still missing this receipt.
        var waiting = await ExpensesWithoutReceiptAsync(date);
        var fits = waiting
            .Where(e => (e.SupplierId is null || e.SupplierId == supplier?.Id)
                && BankMatching.AmountsFit(e.Amount, document.Total.Value, foreign ? ForeignTolerancePercent : 0)
                && BankMatching.DatesFit(e.Date, date))
            .ToList();
        var sameSupplier = fits.Where(e => supplier is not null && e.SupplierId == supplier.Id).ToList();
        var target = sameSupplier.Count == 1 ? sameSupplier[0] : fits.Count == 1 ? fits[0] : null;

        if (target is not null)
        {
            target.SupplierId ??= supplier?.Id;
            await db.SaveChangesAsync();
            var attached = await expenses.LinkDocumentAsync(target.Id, document.Id, target.Amount);
            return new IntakeResult(IntakeOutcome.Attached, attached, document.Id, "הקבלה צורפה להוצאה שכבר הייתה");
        }

        var categoryId = supplier?.DefaultCategoryId;
        var expense = NewExpense(businessId);
        expense.Date = date;
        expense.Amount = Math.Round(document.Total.Value, 2);
        expense.VatAmount = foreign ? null : document.VatAmount;
        expense.Description = document.Description ?? supplier?.Name ?? "קבלה";
        expense.Notes = foreign ? $"סכום הקבלה ב-{document.Currency}. יתעדכן לסכום בשקלים כשהחיוב יגיע" : null;
        expense.SupplierId = supplier?.Id;
        expense.CategoryId = categoryId;
        db.Expenses.Add(expense);
        db.ExpenseDocuments.Add(new ExpenseDocument { ExpenseId = expense.Id, DocumentId = document.Id, BusinessId = businessId, Amount = expense.Amount });
        await db.SaveChangesAsync();

        await TryLinkOpenChargeAsync(expense, foreign ? ForeignTolerancePercent : 0);
        await LinkWaitingInstallmentsAsync(expense);
        return new IntakeResult(IntakeOutcome.Created, await expenses.GetAsync(expense.Id), document.Id, "נוצרה הוצאה מהקבלה");
    }

    /// <summary>A receipt added to one particular expense (from its screen, or after the WhatsApp agent saved it).</summary>
    public async Task<IntakeResult> AttachUploadAsync(Guid expenseId, string fileName, long length, Stream content, DocumentSource source)
    {
        await expenses.FindAsync(expenseId);
        var stored = await documents.StoreAsync(fileName, length, content, source);
        var other = await LinkedExpenseIdAsync(stored.Document.Id);
        if (other is not null && other != expenseId)
            return new IntakeResult(IntakeOutcome.Duplicate, await expenses.GetAsync(other.Value), stored.Document.Id, "הקבלה הזו כבר מחוברת להוצאה אחרת");

        var updated = await expenses.LinkDocumentAsync(expenseId, stored.Document.Id, null);
        return new IntakeResult(IntakeOutcome.Attached, updated, stored.Document.Id, "הקבלה צורפה");
    }

    /// <summary>A receipt the reader could not read: she typed the details in the inbox.</summary>
    public async Task<IntakeResult> CompleteDocumentAsync(Guid documentId, SaveExpenseDto dto)
    {
        var document = await documents.FindAsync(documentId, tracking: true);
        if (await LinkedExpenseIdAsync(documentId) is { } linked)
            return new IntakeResult(IntakeOutcome.Duplicate, await expenses.GetAsync(linked), documentId, "הקבלה כבר מחוברת להוצאה");

        var result = await CreateManualAsync(dto with { Force = true });
        var expense = await expenses.LinkDocumentAsync(result.Expense!.Id, document.Id, dto.Amount);
        return result with { Expense = expense, DocumentId = documentId };
    }

    // ── Bank and card charges ─────────────────────────────────────────────────

    /// <summary>
    /// New charges from a statement or RiseUp. Each one finds the expense it pays (an expense waiting for its
    /// charge), or the recurring charge it is, or a supplier that needs no receipt. Anything else waits in
    /// the inbox. Returns how many were settled by themselves.
    /// </summary>
    public async Task<int> ProcessChargesAsync(IReadOnlyCollection<Guid> lineIds)
    {
        if (lineIds.Count == 0) return 0;
        var businessId = tenant.GetBusinessId();
        var lines = await db.StatementLines
            .Where(l => l.BusinessId == businessId && lineIds.Contains(l.Id) && l.Status == StatementLineStatus.Pending && l.Amount > 0)
            .OrderBy(l => l.Date).ToListAsync();
        var charges = await db.ExpectedCharges.Where(c => c.BusinessId == businessId && c.IsActive).ToListAsync();

        var settled = 0;
        foreach (var line in lines)
        {
            var supplier = await suppliers.MatchPayeeAsync(line.Description);
            if (supplier is { IgnoreCharges: true })
            {
                line.Status = StatementLineStatus.Ignored;
                await db.SaveChangesAsync();
                settled++;
                continue;
            }

            if (await LinkToWaitingExpenseAsync(line, supplier)) { settled++; continue; }
            if (supplier is not null && await LinkAsPartOfAnExpenseAsync(line, supplier)) { settled++; continue; }
            if (await CreateFromExpectedChargeAsync(line, supplier, charges)) { settled++; continue; }

            if (supplier is { ReceiptExpected: false, IsProvisional: false })
            {
                await CreateFromChargeAsync(line, new SaveExpenseDto(line.Date, line.Amount, null, SupplierId: supplier.Id, NoReceiptNeeded: true));
                settled++;
            }
        }
        return settled;
    }

    /// <summary>She told the inbox what a charge is: an expense is made from it, and its payee is learned.</summary>
    public async Task<ExpenseResponse> CreateFromChargeAsync(StatementLine line, SaveExpenseDto dto)
    {
        var businessId = tenant.GetBusinessId();
        var expense = NewExpense(businessId);
        await expenses.ApplyAsync(expense, dto with { Date = dto.Date == default ? line.Date : dto.Date, Amount = line.Amount }, AliasSource.Bank);
        db.Expenses.Add(expense);
        await db.SaveChangesAsync();
        return await expenses.LinkChargeAsync(expense.Id, line.Id, line.Amount);
    }

    private async Task<bool> LinkToWaitingExpenseAsync(StatementLine line, Supplier? supplier)
    {
        var businessId = tenant.GetBusinessId();
        var from = line.Date.AddMonths(-1).AddDays(-BankMatching.MonthEdgeDays);
        var to = line.Date.AddMonths(1);

        var pool = await db.Expenses
            .Where(e => e.BusinessId == businessId && !e.PaidOutsideBank && e.Date >= from && e.Date <= to)
            .ToListAsync();
        if (pool.Count == 0) return false;

        var ids = pool.Select(e => e.Id).ToList();
        var charged = await db.ExpenseStatementLines.Where(l => ids.Contains(l.ExpenseId))
            .GroupBy(l => l.ExpenseId).Select(g => new { g.Key, Sum = g.Sum(l => l.Amount) })
            .ToDictionaryAsync(x => x.Key, x => x.Sum);
        var foreign = (await db.ExpenseDocuments.Where(l => ids.Contains(l.ExpenseId))
            .Join(db.Documents, l => l.DocumentId, d => d.Id, (l, d) => new { l.ExpenseId, d.Currency })
            .Where(x => x.Currency != "ILS").Select(x => x.ExpenseId).ToListAsync()).ToHashSet();

        var fits = pool
            .Where(e => charged.GetValueOrDefault(e.Id) == 0
                && BankMatching.DatesFit(e.Date, line.Date)
                && BankMatching.AmountsFit(e.Amount, line.Amount, foreign.Contains(e.Id) ? ForeignTolerancePercent : 0)
                && (supplier is null || e.SupplierId is null || e.SupplierId == supplier.Id))
            .ToList();
        var bySupplier = fits.Where(e => supplier is not null && e.SupplierId == supplier.Id).ToList();
        var target = bySupplier.Count == 1 ? bySupplier[0] : fits.Count == 1 ? fits[0] : null;
        if (target is null) return false;

        await expenses.LinkChargeAsync(target.Id, line.Id, line.Amount);
        return true;
    }

    /// <summary>
    /// A charge that pays only part of an expense: one installment of a purchase ("3 of 12"), or the balance
    /// after a deposit. Only for a known supplier, and only when exactly one of its expenses fits.
    /// </summary>
    private async Task<bool> LinkAsPartOfAnExpenseAsync(StatementLine line, Supplier supplier)
    {
        var businessId = tenant.GetBusinessId();
        var months = line.InstallmentTotal is { } total ? total + 1 : 3;
        var from = line.Date.AddMonths(-months);
        var pool = await db.Expenses
            .Where(e => e.BusinessId == businessId && e.SupplierId == supplier.Id && !e.PaidOutsideBank && e.Date >= from && e.Date <= line.Date.AddDays(BankMatching.MonthEdgeDays))
            .ToListAsync();
        if (pool.Count == 0) return false;

        var ids = pool.Select(e => e.Id).ToList();
        var charged = await db.ExpenseStatementLines.Where(l => ids.Contains(l.ExpenseId))
            .GroupBy(l => l.ExpenseId).Select(g => new { g.Key, Sum = g.Sum(l => l.Amount) })
            .ToDictionaryAsync(x => x.Key, x => x.Sum);
        decimal Remaining(Expense e) => e.Amount - charged.GetValueOrDefault(e.Id);

        var fits = line.InstallmentTotal is { } count
            // An installment: the purchase is about this many times the charge, and still has room for it.
            ? pool.Where(e => Remaining(e) >= line.Amount - 0.01m && BankMatching.AmountsFit(e.Amount, line.Amount * count, 2)).ToList()
            // A balance after a deposit: exactly what is left of an expense that was already paid in part.
            : pool.Where(e => charged.GetValueOrDefault(e.Id) > 0 && BankMatching.AmountsFit(Remaining(e), line.Amount)).ToList();
        if (fits.Count != 1) return false;

        await expenses.LinkChargeAsync(fits[0].Id, line.Id, line.Amount);
        return true;
    }

    // A receipt for a purchase in installments may come after its first charges: those join it now.
    private async Task LinkWaitingInstallmentsAsync(Expense expense)
    {
        if (expense.SupplierId is not { } supplierId || expense.PaidOutsideBank) return;
        var businessId = tenant.GetBusinessId();
        var lines = await db.StatementLines.AsNoTracking()
            .Where(l => l.BusinessId == businessId && l.Status == StatementLineStatus.Pending && l.InstallmentTotal != null
                && l.Date >= expense.Date.AddDays(-BankMatching.MonthEdgeDays) && l.Date <= expense.Date.AddMonths(13))
            .OrderBy(l => l.Date).ToListAsync();

        var linked = 0m;
        foreach (var line in lines.Where(l => BankMatching.AmountsFit(expense.Amount, l.Amount * l.InstallmentTotal!.Value, 2)))
        {
            if ((await suppliers.MatchPayeeAsync(line.Description))?.Id != supplierId) continue;
            if (linked + line.Amount > expense.Amount + 0.01m) break;
            await expenses.LinkChargeAsync(expense.Id, line.Id, line.Amount);
            linked += line.Amount;
        }
    }

    private async Task<bool> CreateFromExpectedChargeAsync(StatementLine line, Supplier? supplier, List<ExpectedCharge> charges)
    {
        if (SupplierNames.IsGenericPayee(line.Description)) return false;
        var lineKey = SupplierNames.Key(line.Description);
        var byName = charges
            .Where(c => !c.PaidOutsideBank
                && ((supplier is not null && c.SupplierId == supplier.Id) || SupplierNames.Overlap(lineKey, SupplierNames.Key(c.Description)))
                && ExpectedChargeSchedule.OccurrenceNear(c, line.Date) is not null)
            .ToList();
        var byAmount = byName.Where(c => BankMatching.AmountsFit(c.Amount, line.Amount, c.TolerancePercent)).ToList();
        // The name is the proof (national insurance, tax advances): an amount that changed still is the same
        // recurring payment, as long as only one of her recurring payments carries that name.
        var charge = byAmount.Count == 1 ? byAmount[0] : byAmount.Count == 0 && byName.Count == 1 ? byName[0] : null;
        if (charge is null) return false;

        var due = ExpectedChargeSchedule.OccurrenceNear(charge, line.Date)!.Value;
        var businessId = tenant.GetBusinessId();
        if (await db.Expenses.AnyAsync(e => e.BusinessId == businessId && e.ExpectedChargeId == charge.Id
                && e.Date.Year == due.Year && e.Date.Month == due.Month))
            return false;

        await CreateFromChargeAsync(line, new SaveExpenseDto(
            line.Date, line.Amount, charge.Description, SupplierId: charge.SupplierId ?? supplier?.Id, CategoryId: charge.CategoryId,
            NoReceiptNeeded: charge.NoReceiptNeeded, ExpectedChargeId: charge.Id));
        return true;
    }

    // After a new expense is saved: if exactly one open charge is its payment, link it.
    private async Task TryLinkOpenChargeAsync(Expense expense, decimal tolerancePercent = 0)
    {
        var businessId = tenant.GetBusinessId();
        var from = expense.Date.AddMonths(-1);
        var to = expense.Date.AddMonths(1).AddDays(BankMatching.MonthEdgeDays);
        var open = await db.StatementLines.AsNoTracking()
            .Where(l => l.BusinessId == businessId && l.Status == StatementLineStatus.Pending && l.Amount > 0 && l.Date >= from && l.Date <= to)
            .ToListAsync();

        var fits = open.Where(l => BankMatching.DatesFit(expense.Date, l.Date) && BankMatching.AmountsFit(expense.Amount, l.Amount, tolerancePercent)).ToList();
        if (fits.Count > 1 && expense.SupplierId is { } supplierId)
        {
            var named = new List<StatementLine>();
            foreach (var line in fits)
                if ((await suppliers.MatchPayeeAsync(line.Description))?.Id == supplierId) named.Add(line);
            fits = named;
        }
        if (fits.Count == 1) await expenses.LinkChargeAsync(expense.Id, fits[0].Id, fits[0].Amount);
    }

    // ── helpers ──

    private async Task<Expense?> SamePaymentAsync(Guid supplierId, decimal amount, DateOnly date, Guid? except)
    {
        var businessId = tenant.GetBusinessId();
        var from = date.AddDays(-DuplicateDays);
        var to = date.AddDays(DuplicateDays);
        return await db.Expenses.AsNoTracking()
            .Where(e => e.BusinessId == businessId && e.SupplierId == supplierId && e.Amount == amount
                && e.Date >= from && e.Date <= to && e.Id != except)
            .FirstOrDefaultAsync();
    }

    private async Task<List<Expense>> ExpensesWithoutReceiptAsync(DateOnly around)
    {
        var businessId = tenant.GetBusinessId();
        var from = around.AddMonths(-1).AddDays(-BankMatching.MonthEdgeDays);
        var to = around.AddMonths(1).AddDays(BankMatching.MonthEdgeDays);
        var withReceipt = db.ExpenseDocuments.Select(l => l.ExpenseId);
        return await db.Expenses
            .Where(e => e.BusinessId == businessId && e.Date >= from && e.Date <= to && !withReceipt.Contains(e.Id))
            .ToListAsync();
    }

    private async Task<Guid?> LinkedExpenseIdAsync(Guid documentId) =>
        await db.ExpenseDocuments.Where(l => l.DocumentId == documentId).Select(l => (Guid?)l.ExpenseId).FirstOrDefaultAsync();

    private static Expense NewExpense(Guid businessId)
    {
        var now = DateTime.UtcNow;
        return new Expense { Id = Guid.NewGuid(), BusinessId = businessId, CreatedAt = now, UpdatedAt = now };
    }

}
