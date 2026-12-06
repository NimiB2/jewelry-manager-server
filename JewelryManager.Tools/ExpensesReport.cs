using System.Text;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Tools;

/// <summary>
/// Read-only look at the first expenses model (before the books): similar supplier names, expenses that look counted twice, and
/// statement lines that may be the same as an expense she typed. It changes nothing.
/// </summary>
public class ExpensesReport(AppDbContext db, Guid businessId)
{
    private const int CloseDays = 3;
    private const int MaxRows = 150;

    public async Task<string> BuildAsync()
    {
        var expenses = await db.LegacyExpenses.AsNoTracking().Where(e => e.BusinessId == businessId).OrderBy(e => e.Date).ToListAsync();
        var listed = await db.ExpenseSuppliers.AsNoTracking().Where(s => s.BusinessId == businessId).Select(s => s.Name).ToListAsync();
        var lines = await db.StatementLines.AsNoTracking().Where(l => l.BusinessId == businessId).ToListAsync();
        var series = await db.LegacyRecurringExpenses.AsNoTracking().Where(r => r.BusinessId == businessId && r.IsActive).ToListAsync();

        var linked = lines.Where(l => l.ExpenseId != null).Select(l => l.ExpenseId!.Value).ToHashSet();

        var report = new StringBuilder();
        report.AppendLine($"Expenses report — {DateTime.Now:yyyy-MM-dd HH:mm}   (read only, nothing was changed)");
        report.AppendLine($"Expenses: {expenses.Count}   Without a supplier: {expenses.Count(e => string.IsNullOrWhiteSpace(e.Supplier))}   Tied to a bank line: {linked.Count}   Active recurring series: {series.Count}");
        report.AppendLine();

        AddSuppliers(report, expenses, listed);
        AddDuplicateExpenses(report, expenses, linked);
        AddPendingLines(report, expenses, lines, linked);
        return report.ToString();
    }

    // ── 1. Supplier names that look like the same supplier ─────────────────────

    private static void AddSuppliers(StringBuilder report, List<LegacyExpense> expenses, List<string> listed)
    {
        var uses = expenses.Where(e => !string.IsNullOrWhiteSpace(e.Supplier))
            .GroupBy(e => e.Supplier!)
            .ToDictionary(g => g.Key, g => (Count: g.Count(), Total: g.Sum(e => e.Amount)));
        var names = uses.Keys.Concat(listed).Distinct().ToList();

        var groups = GroupSimilar(names).Where(g => g.Count > 1).ToList();
        report.AppendLine($"=== 1. Suppliers that may be the same one ({groups.Count} groups, out of {names.Count} names) ===");
        foreach (var group in groups.OrderByDescending(g => g.Count))
        {
            foreach (var name in group.OrderByDescending(n => uses.GetValueOrDefault(n).Count))
            {
                var use = uses.GetValueOrDefault(name);
                report.AppendLine($"  {name}   ({use.Count} expenses, {use.Total:0.##})");
            }
            report.AppendLine();
        }
        if (groups.Count == 0) report.AppendLine("  none found\n");
    }

    private static List<List<string>> GroupSimilar(List<string> names)
    {
        var keys = names.Select(SupplierNames.Key).ToList();
        var parent = Enumerable.Range(0, names.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);

        for (var i = 0; i < names.Count; i++)
            for (var j = i + 1; j < names.Count; j++)
                if (LooksSame(keys[i], keys[j])) parent[Find(i)] = Find(j);

        return Enumerable.Range(0, names.Count).GroupBy(Find).Select(g => g.Select(i => names[i]).ToList()).ToList();
    }

    // Same after cleanup, one inside the other, or a typo apart (only for longer names).
    private static bool LooksSame(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return false;
        if (a == b) return true;
        if (Math.Min(a.Length, b.Length) >= 3 && (a.Contains(b) || b.Contains(a))) return true;
        return Math.Min(a.Length, b.Length) >= 5 && Distance(a, b) <= 1;
    }

    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[b.Length];
    }

    // ── 2. Expenses that look counted twice ────────────────────────────────────

    private static void AddDuplicateExpenses(StringBuilder report, List<LegacyExpense> expenses, HashSet<Guid> linked)
    {
        var pairs = new List<(LegacyExpense First, LegacyExpense Second)>();
        foreach (var byAmount in expenses.Where(e => e.Amount > 0).GroupBy(e => e.Amount).Where(g => g.Count() > 1))
        {
            var sorted = byAmount.OrderBy(e => e.Date).ToList();
            for (var i = 0; i < sorted.Count; i++)
                for (var j = i + 1; j < sorted.Count && sorted[j].Date.DayNumber - sorted[i].Date.DayNumber <= CloseDays; j++)
                    if (sorted[i].SeriesId is null || sorted[i].SeriesId != sorted[j].SeriesId)
                        pairs.Add((sorted[i], sorted[j]));
        }

        report.AppendLine($"=== 2. Expenses with the same amount within {CloseDays} days ({pairs.Count} pairs) ===");
        report.AppendLine("  [bank] = tied to a bank line   [series] = made by a recurring expense   [receipt] = has an invoice");
        foreach (var (first, second) in pairs.OrderByDescending(p => p.First.Date).Take(MaxRows))
        {
            report.AppendLine($"  {first.Amount:0.##}");
            report.AppendLine("     " + Describe(first, linked));
            report.AppendLine("     " + Describe(second, linked));
        }
        if (pairs.Count > MaxRows) report.AppendLine($"  ... and {pairs.Count - MaxRows} older pairs");
        report.AppendLine();
    }

    private static string Describe(LegacyExpense e, HashSet<Guid> linked) =>
        $"{e.Date:yyyy-MM-dd}  {(string.IsNullOrWhiteSpace(e.Supplier) ? "(no supplier)" : e.Supplier)} — {e.Description}"
        + (linked.Contains(e.Id) ? " [bank]" : "") + (e.SeriesId != null ? " [series]" : "") + (e.HasReceipt ? " [receipt]" : "");

    // ── 3. Bank lines still waiting, that an expense of hers may already cover ─

    private static void AddPendingLines(StringBuilder report, List<LegacyExpense> expenses, List<StatementLine> lines, HashSet<Guid> linked)
    {
        var pending = lines.Where(l => l.Status == StatementLineStatus.Pending && l.Amount > 0).ToList();
        var free = expenses.Where(e => !linked.Contains(e.Id)).ToList();

        var withPartner = pending
            .Select(l => (Line: l, Partners: free.Where(e => e.Amount == l.Amount && Math.Abs(e.Date.DayNumber - l.Date.DayNumber) <= CloseDays * 3).ToList()))
            .Where(x => x.Partners.Count > 0)
            .ToList();

        report.AppendLine($"=== 3. Bank lines waiting for a decision: {pending.Count}; of them {withPartner.Count} have an untied expense with the same amount ===");
        foreach (var (line, partners) in withPartner.OrderByDescending(x => x.Line.Date).Take(MaxRows))
        {
            report.AppendLine($"  {line.Date:yyyy-MM-dd}  {line.Amount:0.##}  {line.Description}");
            foreach (var p in partners) report.AppendLine($"     maybe: {p.Date:yyyy-MM-dd}  {(string.IsNullOrWhiteSpace(p.Supplier) ? "(no supplier)" : p.Supplier)} — {p.Description}");
        }
        report.AppendLine();
    }
}
