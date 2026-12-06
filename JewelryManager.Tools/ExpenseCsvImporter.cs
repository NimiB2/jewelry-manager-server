using System.Globalization;
using System.Text;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books;
using JewelryManager.Api.Features.Categories;
using JewelryManager.Api.Features.Documents;
using JewelryManager.Api.Features.Expenses;
using JewelryManager.Api.Features.Expenses.Dtos;
using JewelryManager.Api.Features.Invoices;
using JewelryManager.Api.Features.Suppliers;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Tools;

public record ExpenseImportResult(
    int Created,
    int AlreadyThere,
    int WithoutAmount,
    decimal Total,
    List<string> NewTypes,
    List<string> NewSuppliers,
    List<string> Lines,
    List<string> Failed);

/// <summary>
/// Brings reviewed expenses from a CSV (one row per receipt) into the expenses table.
/// Every row goes through the same intake as the app, so re-running is safe (a row already in the books is
/// skipped) and a new supplier name becomes a provisional supplier to confirm, like a typed one would.
/// </summary>
public class ExpenseCsvImporter(AppDbContext db, Guid businessId)
{
    private record Row(int Line, DateOnly Date, string Supplier, string Description, decimal? Amount,
        string Type, ExpenseCategory Category, string Doc, string Note, string Currency, string Original, string Rate);

    public async Task<ExpenseImportResult> ImportAsync(string csvPath, bool dryRun)
    {
        var rows = Read(csvPath, out var failed);
        var tenant = ProductImporter.TenantFor(businessId);
        var suppliers = new SuppliersService(db, tenant);
        var expenses = new ExpensesService(db, tenant, suppliers);
        var reading = new InvoiceReadingService(db, tenant, new NullInvoiceReader());
        var documents = new DocumentsService(db, tenant, new LocalInvoiceStorage(Path.GetTempPath()), reading);
        var intake = new ExpenseIntakeService(db, tenant, expenses, suppliers, documents);

        await CategoryDefaults.EnsureAsync(db, businessId);
        if (!dryRun) await db.SaveChangesAsync();
        var categories = await db.CostCategories.Where(c => c.BusinessId == businessId).ToListAsync();
        var knownSuppliers = (await db.SupplierAliases.AsNoTracking().Where(a => a.BusinessId == businessId).Select(a => a.Key).ToListAsync()).ToHashSet();

        var newTypes = new List<string>();
        var newSuppliers = new List<string>();
        var lines = new List<string>();
        int created = 0, already = 0, noAmount = 0;
        decimal total = 0;

        foreach (var row in rows)
        {
            if (row.Amount is not > 0)
            {
                noAmount++;
                lines.Add($"SKIP (no amount)  {row.Date:yyyy-MM-dd}  {row.Supplier}  |  {row.Description}");
                continue;
            }
            var amount = Math.Round(row.Amount.Value, 2);

            // Her category, in the bucket its name suggests when it is new.
            if (row.Type.Length > 0 && !categories.Any(c => string.Equals(c.Name, row.Type, StringComparison.OrdinalIgnoreCase)))
            {
                newTypes.Add(row.Type);
                var category = new CostCategory
                {
                    Id = Guid.NewGuid(), BusinessId = businessId, Name = row.Type.Length > 100 ? row.Type[..100] : row.Type,
                    Bucket = CategoryDefaults.BucketForGroup(null, row.Type), SortOrder = categories.Count,
                };
                categories.Add(category);
                if (!dryRun)
                {
                    db.CostCategories.Add(category);
                    await db.SaveChangesAsync();
                }
            }

            if (row.Supplier.Length > 0 && knownSuppliers.Add(SupplierNames.Key(row.Supplier))) newSuppliers.Add(row.Supplier);

            if (dryRun)
            {
                created++;
                total += amount;
                lines.Add($"WOULD ADD  {row.Date:yyyy-MM-dd}  {amount,10:0.00}  {row.Supplier}  |  {row.Description}");
                continue;
            }

            // The same gate as the app: a row already in the books (same supplier, amount and days) is skipped.
            var result = await intake.CreateManualAsync(new SaveExpenseDto(
                row.Date, amount, row.Description.Length > 0 ? row.Description : null,
                SupplierName: row.Supplier.Length > 0 ? row.Supplier : null,
                CategoryName: row.Type.Length > 0 ? row.Type : null,
                Notes: BuildNote(row, amount)));
            db.ChangeTracker.Clear();

            if (result.Outcome == IntakeOutcome.Duplicate)
            {
                already++;
                lines.Add($"SKIP (already there)  {row.Date:yyyy-MM-dd}  {row.Supplier}  {amount:0.00}");
                continue;
            }
            created++;
            total += amount;
            lines.Add($"ADDED  {row.Date:yyyy-MM-dd}  {amount,10:0.00}  {row.Supplier}  |  {row.Description}");
        }

        return new ExpenseImportResult(created, already, noAmount, total, newTypes, newSuppliers, lines, failed);
    }

    private static string BuildNote(Row row, decimal amount)
    {
        var parts = new List<string>();
        if (row.Doc.Length > 0) parts.Add(row.Doc);
        if (row.Currency.Length > 0 && row.Original.Length > 0)
            parts.Add($"סכום מקורי {row.Original} {row.Currency}, שער {row.Rate}");
        if (row.Amount is null) parts.Add("חסר סכום – להשלים ידנית");
        if (row.Note.Length > 0) parts.Add(row.Note);
        var text = string.Join(" · ", parts);
        return text.Length > 1000 ? text[..1000] : text;
    }

    private static string Key(DateOnly date, string supplier, decimal amount) =>
        $"{date:yyyy-MM-dd}|{supplier.Trim().ToLowerInvariant()}|{amount:0.00}";

    private static List<Row> Read(string path, out List<string> failed)
    {
        failed = [];
        var table = ParseCsv(File.ReadAllText(path, Encoding.UTF8));
        var rows = new List<Row>();
        if (table.Count == 0) return rows;

        var header = table[0].Select(h => h.Trim().TrimStart('﻿').ToLowerInvariant()).ToList();
        int Col(string name) => header.IndexOf(name);
        string Cell(List<string> r, string name) => Col(name) is var i and >= 0 && i < r.Count ? r[i].Trim() : "";

        for (var i = 1; i < table.Count; i++)
        {
            var r = table[i];
            if (r.All(string.IsNullOrWhiteSpace)) continue;
            var line = i + 1;

            if (!DateOnly.TryParseExact(Cell(r, "date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                failed.Add($"line {line}: bad date '{Cell(r, "date")}'");
                continue;
            }

            decimal? amount = null;
            var amountText = Cell(r, "amount_ils");
            if (amountText.Length > 0)
            {
                if (!decimal.TryParse(amountText, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
                {
                    failed.Add($"line {line}: bad amount '{amountText}'");
                    continue;
                }
                amount = parsed;
            }

            var description = Cell(r, "description");
            if (description.Length == 0)
            {
                failed.Add($"line {line}: no description");
                continue;
            }

            var category = Cell(r, "category").Equals("Fixed", StringComparison.OrdinalIgnoreCase) ? ExpenseCategory.Fixed : ExpenseCategory.Variable;
            var currency = Cell(r, "orig_currency");
            var original = Cell(r, "orig_amount");
            rows.Add(new Row(line, date, Cell(r, "supplier"), description, amount, Cell(r, "type"), category,
                Cell(r, "doc"), Cell(r, "note"), currency, original, Cell(r, "rate")));
        }

        return rows;
    }

    // Minimal CSV reader: quoted fields, doubled quotes, commas and line breaks inside quotes.
    private static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (c == '\n' || c == '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                rows.Add(row); row = [];
            }
            else field.Append(c);
        }

        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row); }
        return rows;
    }
}
