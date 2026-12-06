using System.Globalization;
using System.Text;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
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
/// Re-running is safe: a row whose date, supplier and amount already exist is skipped.
/// Types and suppliers that are not on her lists yet are added to them, like a hand-typed one would be.
/// </summary>
public class ExpenseCsvImporter(AppDbContext db, Guid businessId)
{
    private record Row(int Line, DateOnly Date, string Supplier, string Description, decimal? Amount,
        string Type, ExpenseCategory Category, string Doc, string Note, string Currency, string Original, string Rate);

    public async Task<ExpenseImportResult> ImportAsync(string csvPath, bool dryRun)
    {
        var rows = Read(csvPath, out var failed);

        var types = await db.ExpenseTypes.Where(t => t.BusinessId == businessId).ToListAsync();
        var suppliers = await db.ExpenseSuppliers.Where(s => s.BusinessId == businessId).ToListAsync();
        var existing = await db.Expenses.AsNoTracking().Where(e => e.BusinessId == businessId)
            .Select(e => new { e.Date, e.Supplier, e.Amount }).ToListAsync();
        var seen = existing.Select(e => Key(e.Date, e.Supplier ?? "", e.Amount)).ToHashSet();

        var newTypes = new List<string>();
        var newSuppliers = new List<string>();
        var lines = new List<string>();
        int created = 0, already = 0, noAmount = 0;
        decimal total = 0;
        var now = DateTime.UtcNow;

        foreach (var row in rows)
        {
            var amount = Math.Round(row.Amount ?? 0, 2);
            var key = Key(row.Date, row.Supplier, amount);
            if (!seen.Add(key))
            {
                already++;
                lines.Add($"SKIP (already there)  {row.Date:yyyy-MM-dd}  {row.Supplier}  {amount:0.00}");
                continue;
            }

            if (row.Type.Length > 0 && !types.Any(t => string.Equals(t.Name, row.Type, StringComparison.OrdinalIgnoreCase))
                && !newTypes.Contains(row.Type))
            {
                newTypes.Add(row.Type);
                var next = types.Count == 0 ? 0 : types.Max(t => t.SortOrder) + 1;
                var type = new ExpenseType { Id = Guid.NewGuid(), BusinessId = businessId, Name = row.Type, SortOrder = next };
                types.Add(type);
                if (!dryRun) db.ExpenseTypes.Add(type);
            }

            if (row.Supplier.Length > 0 && !suppliers.Any(s => string.Equals(s.Name, row.Supplier, StringComparison.OrdinalIgnoreCase))
                && !newSuppliers.Contains(row.Supplier))
            {
                newSuppliers.Add(row.Supplier);
                var order = suppliers.Count == 0 ? 0 : suppliers.Min(s => s.SortOrder) - 1;
                var supplier = new ExpenseSupplier { Id = Guid.NewGuid(), BusinessId = businessId, Name = row.Supplier, SortOrder = order };
                suppliers.Add(supplier);
                if (!dryRun) db.ExpenseSuppliers.Add(supplier);
            }

            if (row.Amount is null) noAmount++;
            total += amount;
            created++;
            lines.Add($"{(dryRun ? "WOULD ADD" : "ADDED")}  {row.Date:yyyy-MM-dd}  {amount,10:0.00}  {row.Supplier}  |  {row.Description}"
                + (row.Amount is null ? "  [NO AMOUNT]" : ""));

            if (dryRun) continue;

            db.Expenses.Add(new Expense
            {
                Id = Guid.NewGuid(), BusinessId = businessId, Date = row.Date, Category = row.Category,
                Description = row.Description, Amount = amount,
                TypeName = row.Type.Length > 0 ? row.Type : null,
                Supplier = row.Supplier.Length > 0 ? row.Supplier : null,
                Notes = BuildNote(row, amount),
                HasReceipt = true, CreatedAt = now, UpdatedAt = now,
            });
        }

        if (!dryRun) await db.SaveChangesAsync();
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
