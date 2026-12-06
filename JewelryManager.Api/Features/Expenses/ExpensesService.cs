using JewelryManager.Api.Auth;
using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books;
using JewelryManager.Api.Features.Expenses.Dtos;
using JewelryManager.Api.Features.Suppliers;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Expenses;

/// <summary>
/// Reading and editing expenses, and linking their evidence (receipts and charges). New expenses come in
/// through <see cref="ExpenseIntakeService"/>, so every way in follows the same duplicate and matching rules.
/// </summary>
public class ExpensesService(AppDbContext db, CurrentUserAccessor tenant, SuppliersService suppliers)
{
    public async Task<ExpenseListResponse> ListAsync(
        DateOnly? from, DateOnly? to, ExpenseStatus? status, CostBucket? bucket, Guid? supplierId, Guid? categoryId, string? search)
    {
        var businessId = tenant.GetBusinessId();
        var query = db.Expenses.AsNoTracking().Where(e => e.BusinessId == businessId);
        if (from is { } f) query = query.Where(e => e.Date >= f);
        if (to is { } t) query = query.Where(e => e.Date <= t);
        if (supplierId is { } s) query = query.Where(e => e.SupplierId == s);
        if (categoryId is { } c) query = query.Where(e => e.CategoryId == c);
        if (bucket is { } b)
        {
            var ids = db.CostCategories.Where(x => x.BusinessId == businessId && x.Bucket == b).Select(x => x.Id);
            query = query.Where(e => e.CategoryId != null && ids.Contains(e.CategoryId.Value));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var like = $"%{search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
            var supplierIds = db.Suppliers.Where(x => x.BusinessId == businessId && EF.Functions.ILike(x.Name, like)).Select(x => x.Id);
            query = query.Where(e => EF.Functions.ILike(e.Description, like)
                || (e.Notes != null && EF.Functions.ILike(e.Notes, like))
                || (e.SupplierId != null && supplierIds.Contains(e.SupplierId.Value)));
        }

        var rows = await query.OrderByDescending(e => e.Date).ThenByDescending(e => e.CreatedAt).ToListAsync();
        var items = await ToResponsesAsync(rows);
        if (status is { } wanted) items = items.Where(i => i.Status == wanted).ToList();
        return new ExpenseListResponse(items, items.Sum(i => i.Amount), items.Count);
    }

    public async Task<ExpenseResponse> GetAsync(Guid id) =>
        (await ToResponsesAsync([await FindAsync(id)]))[0];

    public async Task<ExpenseResponse> UpdateAsync(Guid id, SaveExpenseDto dto)
    {
        var expense = await FindAsync(id, tracking: true);
        await ApplyAsync(expense, dto, AliasSource.Manual);
        expense.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return await GetAsync(id);
    }

    /// <summary>
    /// Removes the expense. Its receipts are kept (they only lose the link and show in the inbox), and its
    /// charges go back to waiting for a decision. Nothing else is touched.
    /// </summary>
    public async Task DeleteAsync(Guid id)
    {
        var businessId = tenant.GetBusinessId();
        var expense = await FindAsync(id, tracking: true);
        var lineIds = await db.ExpenseStatementLines.Where(l => l.ExpenseId == id).Select(l => l.StatementLineId).ToListAsync();

        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Expenses.Where(e => e.BusinessId == businessId && e.PossibleDuplicateOfId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.PossibleDuplicateOfId, (Guid?)null));
        db.Expenses.Remove(expense);
        await db.SaveChangesAsync();
        await ReopenLinesWithoutLinksAsync(lineIds);
        await tx.CommitAsync();
    }

    // ── Evidence links ────────────────────────────────────────────────────────

    public async Task<ExpenseResponse> LinkDocumentAsync(Guid expenseId, Guid documentId, decimal? amount)
    {
        var businessId = tenant.GetBusinessId();
        var expense = await FindAsync(expenseId, tracking: true);
        var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == documentId && d.BusinessId == businessId)
            ?? throw new NotFoundException("Receipt not found");

        if (!await db.ExpenseDocuments.AnyAsync(l => l.ExpenseId == expenseId && l.DocumentId == documentId))
        {
            db.ExpenseDocuments.Add(new ExpenseDocument
            {
                ExpenseId = expenseId, DocumentId = documentId, BusinessId = businessId,
                Amount = Math.Round(amount ?? document.Total ?? expense.Amount, 2),
            });
        }

        // The receipt knows the VAT and often the supplier; an expense that lacked them takes them.
        expense.VatAmount ??= document.Currency == "ILS" ? document.VatAmount : null;
        if (expense.SupplierId is null && document.SupplierName is not null)
            expense.SupplierId = (await suppliers.ResolveAsync(document.SupplierName, document.SupplierTaxId, AliasSource.Document)).Supplier?.Id;
        document.Dismissed = false;
        expense.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return await GetAsync(expenseId);
    }

    public async Task<ExpenseResponse> UnlinkDocumentAsync(Guid expenseId, Guid documentId)
    {
        await FindAsync(expenseId);
        await db.ExpenseDocuments.Where(l => l.ExpenseId == expenseId && l.DocumentId == documentId).ExecuteDeleteAsync();
        return await GetAsync(expenseId);
    }

    /// <summary>
    /// Links a bank or card charge. The payee text is remembered for the supplier, so its next charge is
    /// recognised by itself. With a single charge the expense takes the charged shekel amount.
    /// </summary>
    public async Task<ExpenseResponse> LinkChargeAsync(Guid expenseId, Guid lineId, decimal? amount)
    {
        var businessId = tenant.GetBusinessId();
        var expense = await FindAsync(expenseId, tracking: true);
        var line = await db.StatementLines.FirstOrDefaultAsync(l => l.Id == lineId && l.BusinessId == businessId)
            ?? throw new NotFoundException("Charge not found");
        if (line.Amount <= 0) throw new BadRequestException("זו לא הוצאה: הכסף נכנס לחשבון");

        var linkedElsewhere = await db.ExpenseStatementLines.Where(l => l.StatementLineId == lineId && l.ExpenseId != expenseId).SumAsync(l => (decimal?)l.Amount) ?? 0;
        var share = Math.Round(amount ?? line.Amount - linkedElsewhere, 2);
        if (share <= 0) throw new BadRequestException("החיוב הזה כבר מחובר במלואו להוצאות אחרות");

        if (!await db.ExpenseStatementLines.AnyAsync(l => l.ExpenseId == expenseId && l.StatementLineId == lineId))
            db.ExpenseStatementLines.Add(new ExpenseStatementLine { ExpenseId = expenseId, StatementLineId = lineId, BusinessId = businessId, Amount = share });

        line.Status = StatementLineStatus.Matched;
        await db.SaveChangesAsync();

        var links = await db.ExpenseStatementLines.Where(l => l.ExpenseId == expenseId).ToListAsync();
        if (links.Count == 1 && BankMatching.AmountsFit(expense.Amount, share, 5)) expense.Amount = share;

        if (expense.SupplierId is { } supplierId)
        {
            var supplier = await db.Suppliers.FirstAsync(s => s.Id == supplierId);
            await suppliers.LearnPayeeAsync(supplier, line.Description);
        }
        expense.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return await GetAsync(expenseId);
    }

    public async Task<ExpenseResponse> UnlinkChargeAsync(Guid expenseId, Guid lineId)
    {
        await FindAsync(expenseId);
        await db.ExpenseStatementLines.Where(l => l.ExpenseId == expenseId && l.StatementLineId == lineId).ExecuteDeleteAsync();
        await ReopenLinesWithoutLinksAsync([lineId]);
        return await GetAsync(expenseId);
    }

    // ── Duplicates ────────────────────────────────────────────────────────────

    public async Task<ExpenseResponse> NotDuplicateAsync(Guid id)
    {
        var expense = await FindAsync(id, tracking: true);
        expense.PossibleDuplicateOfId = null;
        await db.SaveChangesAsync();
        return await GetAsync(id);
    }

    /// <summary>The two are one payment: everything of this one moves to the kept one, and this one goes.</summary>
    public async Task<ExpenseResponse> MergeIntoAsync(Guid id, Guid keepId)
    {
        if (id == keepId) throw new BadRequestException("Choose another expense to keep");
        var businessId = tenant.GetBusinessId();
        var gone = await FindAsync(id, tracking: true);
        var keep = await FindAsync(keepId, tracking: true);

        await using var tx = await db.Database.BeginTransactionAsync();
        var keptDocs = await db.ExpenseDocuments.Where(l => l.ExpenseId == keepId).Select(l => l.DocumentId).ToListAsync();
        foreach (var link in await db.ExpenseDocuments.Where(l => l.ExpenseId == id && !keptDocs.Contains(l.DocumentId)).ToListAsync())
            db.ExpenseDocuments.Add(new ExpenseDocument { ExpenseId = keepId, DocumentId = link.DocumentId, BusinessId = businessId, Amount = link.Amount });

        var keptLines = await db.ExpenseStatementLines.Where(l => l.ExpenseId == keepId).Select(l => l.StatementLineId).ToListAsync();
        foreach (var link in await db.ExpenseStatementLines.Where(l => l.ExpenseId == id && !keptLines.Contains(l.StatementLineId)).ToListAsync())
            db.ExpenseStatementLines.Add(new ExpenseStatementLine { ExpenseId = keepId, StatementLineId = link.StatementLineId, BusinessId = businessId, Amount = link.Amount });

        keep.VatAmount ??= gone.VatAmount;
        keep.SupplierId ??= gone.SupplierId;
        keep.CategoryId ??= gone.CategoryId;
        keep.OrderId ??= gone.OrderId;
        if (keep.PossibleDuplicateOfId == id) keep.PossibleDuplicateOfId = null;
        await db.SaveChangesAsync();

        await db.Expenses.Where(e => e.BusinessId == businessId && e.PossibleDuplicateOfId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.PossibleDuplicateOfId, (Guid?)null));
        db.Expenses.Remove(gone);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return await GetAsync(keepId);
    }

    // ── Shared with the intake ───────────────────────────────────────────────

    /// <summary>Copies the form onto the expense: supplier and category by id or by name, the rest as typed. Not saved.</summary>
    public async Task ApplyAsync(Expense expense, SaveExpenseDto dto, AliasSource source)
    {
        var businessId = tenant.GetBusinessId();

        Supplier? supplier = null;
        if (dto.SupplierId is { } supplierId)
            supplier = await db.Suppliers.FirstOrDefaultAsync(s => s.Id == supplierId && s.BusinessId == businessId)
                ?? throw new BadRequestException("Unknown supplier");
        else if (!string.IsNullOrWhiteSpace(dto.SupplierName))
            supplier = (await suppliers.ResolveAsync(dto.SupplierName, null, source)).Supplier;

        Guid? categoryId = null;
        if (dto.CategoryId is { } wanted)
            categoryId = await db.CostCategories.AnyAsync(c => c.Id == wanted && c.BusinessId == businessId)
                ? wanted : throw new BadRequestException("Unknown category");
        else if (!string.IsNullOrWhiteSpace(dto.CategoryName))
            categoryId = await db.CostCategories.Where(c => c.BusinessId == businessId && c.Name == dto.CategoryName.Trim()).Select(c => (Guid?)c.Id).FirstOrDefaultAsync();
        categoryId ??= supplier?.DefaultCategoryId;

        if (dto.OrderId is { } orderId && !await db.Orders.AnyAsync(o => o.Id == orderId && o.BusinessId == businessId))
            throw new BadRequestException("Unknown order");
        if (dto.ExpectedChargeId is { } chargeId && !await db.ExpectedCharges.AnyAsync(c => c.Id == chargeId && c.BusinessId == businessId))
            throw new BadRequestException("Unknown recurring charge");
        if (dto.VatAmount is { } vat && vat > dto.Amount) throw new BadRequestException("המע\"מ גדול מהסכום");

        var isVatPayment = categoryId is { } cid && await db.CostCategories.AnyAsync(c => c.Id == cid && c.IsVatPayment);
        var settings = await BooksSettings.ScalarsAsync(db, businessId);

        expense.Date = dto.Date;
        expense.Amount = Math.Round(dto.Amount, 2);
        expense.VatAmount = dto.VatAmount is { } v ? Math.Round(v, 2) : null;
        expense.Description = Clean(dto.Description) ?? supplier?.Name ?? "הוצאה";
        expense.Notes = Clean(dto.Notes);
        expense.SupplierId = supplier?.Id;
        expense.CategoryId = categoryId;
        expense.OrderId = dto.OrderId;
        expense.ExpectedChargeId = dto.ExpectedChargeId;
        expense.NoReceiptNeeded = dto.NoReceiptNeeded;
        expense.PaidOutsideBank = dto.PaidOutsideBank;

        // A VAT payment settles a period; without one given, the period that ended last before the payment.
        expense.VatPeriod = !isVatPayment ? null
            : dto.VatPeriod is { Length: 7 } p ? Months.VatPeriodOf(Months.Range(p).From, settings.VatReportingMonths)
            : Months.VatPeriodOf(dto.Date.AddMonths(-settings.VatReportingMonths), settings.VatReportingMonths);
        if (isVatPayment) expense.NoReceiptNeeded = true;

        // The supplier learns its usual category from the first expense that has one.
        if (supplier is not null && supplier.DefaultCategoryId is null && categoryId is not null) supplier.DefaultCategoryId = categoryId;
    }

    public async Task<List<ExpenseResponse>> ToResponsesAsync(List<Expense> rows)
    {
        if (rows.Count == 0) return [];
        var businessId = tenant.GetBusinessId();
        var ids = rows.Select(r => r.Id).ToList();

        var supplierIds = rows.Where(r => r.SupplierId != null).Select(r => r.SupplierId!.Value).Distinct().ToList();
        var supplierRows = await db.Suppliers.AsNoTracking().Where(s => supplierIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id);
        var categories = await db.CostCategories.AsNoTracking().Where(c => c.BusinessId == businessId).ToDictionaryAsync(c => c.Id);
        var orderIds = rows.Where(r => r.OrderId != null).Select(r => r.OrderId!.Value).Distinct().ToList();
        var orders = await db.Orders.AsNoTracking().Where(o => orderIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Number);

        var docLinks = await db.ExpenseDocuments.AsNoTracking().Where(l => ids.Contains(l.ExpenseId))
            .Join(db.Documents.AsNoTracking(), l => l.DocumentId, d => d.Id, (l, d) => new { l.ExpenseId, l.Amount, d.Id, d.FileName, d.ContentType, d.DocumentNumber })
            .ToListAsync();
        var lineLinks = await db.ExpenseStatementLines.AsNoTracking().Where(l => ids.Contains(l.ExpenseId))
            .Join(db.StatementLines.AsNoTracking(), l => l.StatementLineId, s => s.Id, (l, s) => new { l.ExpenseId, l.Amount, s.Id, s.Date, LineAmount = s.Amount, s.Description, s.Source, s.InstallmentNumber, s.InstallmentTotal })
            .ToListAsync();

        return rows.Select(e =>
        {
            var docs = docLinks.Where(d => d.ExpenseId == e.Id)
                .Select(d => new ExpenseDocumentResponse(d.Id, d.FileName, d.ContentType, d.Amount, d.DocumentNumber)).ToList();
            var charges = lineLinks.Where(l => l.ExpenseId == e.Id)
                .OrderBy(l => l.Date)
                .Select(l => new ExpenseChargeResponse(l.Id, l.Date, l.LineAmount, l.Amount, l.Description, l.Source, l.InstallmentNumber, l.InstallmentTotal)).ToList();
            var supplier = e.SupplierId is { } s ? supplierRows.GetValueOrDefault(s) : null;
            var category = e.CategoryId is { } c ? categories.GetValueOrDefault(c) : null;

            return new ExpenseResponse(
                e.Id, e.Date, e.Amount, e.VatAmount, e.Description, e.Notes,
                e.SupplierId, supplier?.Name, supplier?.IsProvisional ?? false,
                e.CategoryId, category?.Name, category?.Bucket, category?.IsVatPayment ?? false, e.VatPeriod,
                e.OrderId, e.OrderId is { } o ? orders.GetValueOrDefault(o) : null,
                e.ExpectedChargeId, e.NoReceiptNeeded, e.PaidOutsideBank, e.PossibleDuplicateOfId,
                StatusOf(e, supplier, docs.Count > 0, charges.Sum(x => x.LinkedAmount)),
                charges.Sum(x => x.LinkedAmount), docs, charges, e.CreatedAt);
        }).ToList();
    }

    /// <summary>Complete once it has a receipt (or needs none) and its charges cover it (or it was paid outside the bank).</summary>
    public static ExpenseStatus StatusOf(Expense e, Supplier? supplier, bool hasReceipt, decimal charged)
    {
        if (e.PossibleDuplicateOfId is not null) return ExpenseStatus.NeedsReview;
        var receiptOk = hasReceipt || e.NoReceiptNeeded || supplier is { ReceiptExpected: false };
        var chargeOk = e.PaidOutsideBank || charged >= e.Amount - 0.01m;
        return (receiptOk, chargeOk) switch
        {
            (true, true) => ExpenseStatus.Complete,
            (false, true) => ExpenseStatus.MissingReceipt,
            (true, false) => ExpenseStatus.AwaitingCharge,
            _ => ExpenseStatus.MissingBoth,
        };
    }

    public async Task<Expense> FindAsync(Guid id, bool tracking = false)
    {
        var businessId = tenant.GetBusinessId();
        var query = tracking ? db.Expenses : db.Expenses.AsNoTracking();
        return await query.FirstOrDefaultAsync(e => e.Id == id && e.BusinessId == businessId)
            ?? throw new NotFoundException("Expense not found");
    }

    // A charge with no expense left on it waits for a decision again.
    private async Task ReopenLinesWithoutLinksAsync(List<Guid> lineIds)
    {
        if (lineIds.Count == 0) return;
        var stillLinked = await db.ExpenseStatementLines.Where(l => lineIds.Contains(l.StatementLineId)).Select(l => l.StatementLineId).ToListAsync();
        var open = lineIds.Except(stillLinked).ToList();
        await db.StatementLines.Where(l => open.Contains(l.Id) && l.Status == StatementLineStatus.Matched)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Status, StatementLineStatus.Pending));
    }

    private static string? Clean(string? text)
    {
        var value = text?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }
}
