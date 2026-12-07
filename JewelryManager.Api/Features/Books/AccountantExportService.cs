using System.Globalization;
using System.IO.Compression;
using System.Text;
using JewelryManager.Api.Auth;
using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Documents;
using JewelryManager.Api.Features.Invoices;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Books;

/// <summary>
/// One ZIP for the accountant, for a VAT period or a year: every receipt of the period, named so it can be
/// found, and sheets (CSV, opens in Excel) of the expenses with their VAT, the sales, the money received,
/// what is missing, and a VAT summary. Invoices to customers are issued elsewhere (iCount); the sales sheet
/// is for checking against them.
/// </summary>
public class AccountantExportService(AppDbContext db, CurrentUserAccessor tenant, IInvoiceStorage storage)
{
    public async Task<byte[]> BuildAsync(DateOnly from, DateOnly to)
    {
        if (to < from) throw new BadRequestException("The period ends before it starts");
        if (to.DayNumber - from.DayNumber > 400) throw new BadRequestException("Up to one year at a time");

        var businessId = tenant.GetBusinessId();
        var rate = await BooksSettings.VatRateAsync(db, businessId);
        var expenses = await db.Expenses.AsNoTracking().Where(e => e.BusinessId == businessId && e.Date >= from && e.Date <= to)
            .OrderBy(e => e.Date).ToListAsync();
        var ids = expenses.Select(e => e.Id).ToList();
        var suppliers = await db.Suppliers.AsNoTracking().Where(s => s.BusinessId == businessId).ToDictionaryAsync(s => s.Id);
        var categories = await db.CostCategories.AsNoTracking().Where(c => c.BusinessId == businessId).ToDictionaryAsync(c => c.Id);
        var links = await db.ExpenseDocuments.AsNoTracking().Where(l => ids.Contains(l.ExpenseId)).ToListAsync();
        var docIds = links.Select(l => l.DocumentId).Distinct().ToList();
        var docs = await db.Documents.AsNoTracking().Where(d => docIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id);
        var incomes = await db.Incomes.AsNoTracking().Where(i => i.BusinessId == businessId && i.Date >= from && i.Date <= to).OrderBy(i => i.Date).ToListAsync();
        var payments = await db.OrderPayments.AsNoTracking().Where(p => p.BusinessId == businessId && p.Date >= from && p.Date <= to).OrderBy(p => p.Date).ToListAsync();

        string SupplierOf(Expense e) => e.SupplierId is { } s && suppliers.TryGetValue(s, out var x) ? x.Name : "";
        string TaxIdOf(Expense e) => e.SupplierId is { } s && suppliers.TryGetValue(s, out var x) ? x.TaxId ?? "" : "";
        CostCategory? CategoryOf(Expense e) => e.CategoryId is { } c && categories.TryGetValue(c, out var x) ? x : null;

        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
        {
            // Receipts, each file once even when it serves two expenses.
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var written = new HashSet<Guid>();
            foreach (var expense in expenses)
            {
                foreach (var link in links.Where(l => l.ExpenseId == expense.Id))
                {
                    if (!written.Add(link.DocumentId) || !docs.TryGetValue(link.DocumentId, out var doc)) continue;
                    await using var source = await storage.OpenReadAsync(businessId, doc.StoredName);
                    if (source is null) continue;

                    var baseName = $"{expense.Date:yyyy-MM-dd}_{DocumentFiles.Sanitize(SupplierOf(expense).Length > 0 ? SupplierOf(expense) : expense.Description, 40)}"
                        + (doc.DocumentNumber is null ? "" : $"_{DocumentFiles.Sanitize(doc.DocumentNumber, 20)}") + $"_{expense.Amount:0.##}";
                    var extension = Path.GetExtension(doc.StoredName);
                    var name = baseName + extension;
                    for (var i = 2; !used.Add(name); i++) name = $"{baseName} ({i}){extension}";

                    var entry = zip.CreateEntry("קבלות/" + name, CompressionLevel.NoCompression);
                    await using var target = entry.Open();
                    await source.CopyToAsync(target);
                }
            }

            await WriteCsvAsync(zip, "הוצאות.csv",
                ["תאריך", "ספק", "ח.פ.", "מספר מסמך", "קטגוריה", "סעיף", "סכום כולל מע\"מ", "מע\"מ", "לפני מע\"מ", "קבלה", "הזמנה", "הערות"],
                expenses.Select(e =>
                {
                    var docNumbers = string.Join(" ", links.Where(l => l.ExpenseId == e.Id).Select(l => docs.GetValueOrDefault(l.DocumentId)?.DocumentNumber).Where(n => n is not null));
                    var category = CategoryOf(e);
                    return new[]
                    {
                        Date(e.Date), SupplierOf(e), TaxIdOf(e), docNumbers, category?.Name ?? "", BucketName(category?.Bucket),
                        Money(e.Amount), e.VatAmount is { } v ? Money(v) : "", e.VatAmount is { } v2 ? Money(e.Amount - v2) : "",
                        links.Any(l => l.ExpenseId == e.Id) ? "יש" : e.NoReceiptNeeded ? "לא נדרשת" : "חסרה", "", e.Notes ?? "",
                    };
                }));

            await WriteCsvAsync(zip, "חסרות קבלות.csv", ["תאריך", "ספק", "תיאור", "סכום"],
                expenses.Where(e => !e.NoReceiptNeeded && !links.Any(l => l.ExpenseId == e.Id) && !(CategoryOf(e)?.IsVatPayment ?? false))
                    .Select(e => new[] { Date(e.Date), SupplierOf(e), e.Description, Money(e.Amount) }));

            await WriteCsvAsync(zip, "מכירות.csv", ["תאריך", "תיאור", "סכום כולל מע\"מ", "מע\"מ (הערכה)", "לפני מע\"מ"],
                incomes.Select(i => new[] { Date(i.Date), i.Description, Money(i.Amount), Money(VatMath.Inside(i.Amount, rate)), Money(i.Amount - VatMath.Inside(i.Amount, rate)) }));

            await WriteCsvAsync(zip, "תקבולים.csv", ["תאריך", "הזמנה", "סוג", "אמצעי", "סכום"],
                payments.Select(p => new[] { Date(p.Date), p.OrderLabel, KindName(p.Kind), MethodName(p.Method), Money(p.Kind == PaymentKind.Refund ? -p.Amount : p.Amount) }));

            var costs = expenses.Where(e => !(CategoryOf(e)?.IsVatPayment ?? false)).ToList();
            var sales = incomes.Sum(i => i.Amount);
            var vatOnSales = VatMath.Inside(sales, rate);
            var vatOnPurchases = costs.Sum(e => e.VatAmount ?? 0);
            var vatPaid = expenses.Where(e => CategoryOf(e)?.IsVatPayment ?? false).Sum(e => e.Amount);
            await WriteCsvAsync(zip, "סיכום.csv", ["נושא", "סכום"],
            [
                ["תקופה", $"{Date(from)} - {Date(to)}"],
                ["מכירות כולל מע\"מ", Money(sales)],
                ["מע\"מ עסקאות (הערכה)", Money(vatOnSales)],
                ["הוצאות כולל מע\"מ", Money(costs.Sum(e => e.Amount))],
                ["מע\"מ תשומות (מהקבלות)", Money(vatOnPurchases)],
                ["מע\"מ לתשלום (הערכה)", Money(vatOnSales - vatOnPurchases)],
                ["שולם למע\"מ בתקופה", Money(vatPaid)],
                ["הוצאות בלי מע\"מ ידוע", costs.Count(e => e.VatAmount is null).ToString(CultureInfo.InvariantCulture)],
                ["הוצאות בלי קבלה", costs.Count(e => !e.NoReceiptNeeded && !links.Any(l => l.ExpenseId == e.Id)).ToString(CultureInfo.InvariantCulture)],
                ["התקבל מלקוחות", Money(payments.Sum(p => p.Kind == PaymentKind.Refund ? -p.Amount : p.Amount))],
            ]);
        }

        return output.ToArray();
    }

    // A byte-order mark so Excel opens Hebrew correctly.
    private static async Task WriteCsvAsync(ZipArchive zip, string name, string[] header, IEnumerable<string[]> rows)
    {
        var text = new StringBuilder();
        text.Append('﻿');
        text.AppendLine(string.Join(',', header.Select(Quote)));
        foreach (var row in rows) text.AppendLine(string.Join(',', row.Select(Quote)));

        var entry = zip.CreateEntry(name);
        await using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(text.ToString());
        await stream.WriteAsync(bytes);
    }

    // Cells starting with = + - @ are written as text, so a supplier name can never run as a spreadsheet formula.
    private static string Quote(string value)
    {
        var text = value ?? "";
        if (text.Length > 0 && "=+-@".Contains(text[0]) && !decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out _)) text = "'" + text;
        return text.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
    }

    private static string Date(DateOnly d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    private static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    public static string BucketName(CostBucket? bucket) => bucket switch
    {
        CostBucket.OrderCosts => "עלות הזמנות",
        CostBucket.Operations => "ניהול העסק",
        CostBucket.Marketing => "שיווק וקידום",
        CostBucket.Authorities => "רשויות",
        CostBucket.Equipment => "ציוד והשקעות",
        _ => "",
    };

    private static string KindName(PaymentKind kind) => kind switch
    {
        PaymentKind.Deposit => "מקדמה",
        PaymentKind.Partial => "תשלום חלקי",
        PaymentKind.Full => "תשלום מלא",
        PaymentKind.Refund => "החזר",
        _ => "",
    };

    private static string MethodName(PaymentMethod method) => method switch
    {
        PaymentMethod.Card => "אשראי",
        PaymentMethod.Bit => "ביט",
        PaymentMethod.Transfer => "העברה",
        PaymentMethod.Cash => "מזומן",
        PaymentMethod.Store => "חנות אונליין",
        _ => "אחר",
    };
}
