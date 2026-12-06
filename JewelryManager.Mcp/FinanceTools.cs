using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace JewelryManager.Mcp;

/// <summary>
/// Money tools. Income is never added by hand (it follows from orders), and nothing here deletes an
/// expense, empties a list of them or merges suppliers.
/// </summary>
[McpServerToolType]
public class FinanceTools(IBackendApi api)
{
    private const string SummaryHint = "One short Hebrew sentence saying exactly what will be done, with the exact values.";

    private static readonly IReadOnlySet<string> SummaryKeys = ResultShaper.Keys(
        "summary", "totalIncome", "totalExpenses", "netProfit", "expensesWithoutReceipt");

    // Salary, work hours and the hourly rate are left out on purpose.
    private static readonly IReadOnlySet<string> AnalysisKeys = ResultShaper.Keys(
        "year", "month", "totals", "income", "expenses", "orders", "averageOrder", "fixedExpenses", "variableExpenses",
        "orderCosts", "businessExpenses", "previous", "byGroup", "byCategory", "name", "amount", "percent", "count",
        "topProducts", "topMaterials", "revenue", "quantity");

    private static readonly IReadOnlySet<string> ExpenseKeys = ResultShaper.Keys(
        "count", "total", "items", "id", "date", "description", "supplier", "supplierName", "typeName", "categoryName", "amount",
        "vatAmount", "hasReceipt", "status", "notes", "outcome", "expense", "message");

    [McpServerTool(Name = "finance_summary", ReadOnly = true)]
    [Description("Income, expenses, net profit and the number of expenses without a receipt, for a month (yyyy-MM) or a date range.")]
    public Task<string> FinanceSummary(string? month = null, CancellationToken ct = default) =>
        ToolGuard.RunAsync(async () =>
        {
            var (from, to) = ToolSupport.MonthRange(month);
            var data = await api.GetAsync("/finances" + ToolSupport.Query(
                ("from", from is null ? null : ToolSupport.Iso(from.Value)),
                ("to", to is null ? null : ToolSupport.Iso(to.Value))), ct);
            return ToolEnvelope.Ok(ResultShaper.Shape(data, SummaryKeys));
        });

    [McpServerTool(Name = "finance_analysis", ReadOnly = true)]
    [Description("Yearly or monthly analysis: totals, comparison to the previous period, expense breakdown, best-selling products.")]
    public Task<string> FinanceAnalysis(int year, int? month = null, CancellationToken ct = default) =>
        ToolGuard.RunAsync(async () =>
        {
            var data = await api.GetAsync("/finances/analysis" + ToolSupport.Query(
                ("year", year.ToString()), ("month", month?.ToString())), ct);
            return ToolEnvelope.Ok(ResultShaper.Shape(data, AnalysisKeys, 5));
        });

    [McpServerTool(Name = "list_expenses", ReadOnly = true)]
    [Description("Expenses of a month (yyyy-MM), optionally only one supplier or a word in the description. Shows at most 20.")]
    public Task<string> ListExpenses(string? month = null, string? supplier = null, string? search = null, CancellationToken ct = default) =>
        ToolGuard.RunAsync(async () =>
        {
            var (from, to) = ToolSupport.MonthRange(month);
            var data = await api.GetAsync("/finances" + ToolSupport.Query(
                ("type", "expense"),
                ("from", from is null ? null : ToolSupport.Iso(from.Value)),
                ("to", to is null ? null : ToolSupport.Iso(to.Value))), ct);

            var rows = data.GetProperty("items").EnumerateArray()
                .Where(i => Matches(ToolSupport.Str(i, "supplier"), supplier) && Matches(ToolSupport.Str(i, "description"), search))
                .ToList();

            var shaped = JsonSerializer.SerializeToElement(new
            {
                count = rows.Count,
                total = rows.Sum(r => ToolSupport.Dec(r, "amount")),
                items = rows,
            });
            return ToolEnvelope.Ok(ResultShaper.Shape(shaped, ExpenseKeys));
        });

    [McpServerTool(Name = "list_suppliers", ReadOnly = true)]
    [Description("Names of the suppliers used so far.")]
    public Task<string> ListSuppliers(CancellationToken ct = default) =>
        ToolGuard.RunAsync(async () =>
        {
            var data = await api.GetAsync("/suppliers", ct);
            var names = data.ValueKind == JsonValueKind.Array
                ? data.EnumerateArray().Select(n => ToolSupport.Str(n, "name")).Where(n => n is not null).Take(40).ToList()
                : [];
            return ToolEnvelope.Ok(JsonSerializer.SerializeToNode(new { suppliers = names }));
        });

    [McpServerTool(Name = "expenses_without_receipt", ReadOnly = true)]
    [Description("Expenses that have no invoice attached, for a month (yyyy-MM) or all time.")]
    public Task<string> ExpensesWithoutReceipt(string? month = null, CancellationToken ct = default) =>
        ToolGuard.RunAsync(async () =>
        {
            var (from, to) = ToolSupport.MonthRange(month);
            var data = await api.GetAsync("/finances" + ToolSupport.Query(
                ("type", "expense"), ("receipt", "missing"),
                ("from", from is null ? null : ToolSupport.Iso(from.Value)),
                ("to", to is null ? null : ToolSupport.Iso(to.Value))), ct);
            return ToolEnvelope.Ok(ResultShaper.Shape(data, ExpenseKeys));
        });

    [McpServerTool(Name = "get_expense", ReadOnly = true)]
    [Description("Details of one expense by its id (from a list).")]
    public Task<string> GetExpense(Guid id, CancellationToken ct = default) =>
        ToolGuard.RunAsync(async () =>
        {
            var data = await api.GetAsync($"/expenses/{id}", ct);
            return ToolEnvelope.Ok(ResultShaper.Shape(data, ExpenseKeys));
        });

    [McpServerTool(Name = "add_expense")]
    [Description("Add an expense. date defaults to today. supplier is the name of the supplier; typeName must be one of the owner's expense categories. vatAmount is the VAT inside the amount, when known.")]
    public Task<string> AddExpense(string description, decimal amount, string? supplier = null, string? date = null,
        string? typeName = null, string? notes = null, decimal? vatAmount = null,
        [Description(SummaryHint)] string summary = "", CancellationToken ct = default) =>
        ToolGuard.RunAsync(async () =>
        {
            if (amount <= 0) throw new ArgumentException("amount must be above zero");

            var body = new
            {
                date = date ?? ToolSupport.Iso(ToolSupport.Today()),
                amount,
                description,
                vatAmount,
                supplierName = supplier,
                categoryName = typeName,
                notes,
            };

            var result = await api.SendAsync(HttpMethod.Post, "/expenses", body, ct);
            var expense = result.TryGetProperty("expense", out var e) && e.ValueKind == JsonValueKind.Object ? e : default;

            // A likely double is not added; the existing one is shown instead, with nothing to undo.
            if (ToolSupport.Str(result, "outcome") != "CREATED" || expense.ValueKind != JsonValueKind.Object)
                return ToolEnvelope.Ok(ResultShaper.Shape(result, ExpenseKeys));
            return ToolEnvelope.Ok(ResultShaper.Shape(expense, ExpenseKeys),
                new UndoCall("DELETE", $"/expenses/{ToolSupport.IdOf(expense)}", null));
        });

    [McpServerTool(Name = "update_expense")]
    [Description("Change fields of one expense (by id). Only the fields you give are changed.")]
    public Task<string> UpdateExpense(Guid id, string? description = null, decimal? amount = null, string? supplier = null,
        string? date = null, string? typeName = null, string? notes = null, decimal? vatAmount = null,
        [Description(SummaryHint)] string summary = "", CancellationToken ct = default) =>
        ToolGuard.RunAsync(async () =>
        {
            var current = await api.GetAsync($"/expenses/{id}", ct);
            Guid? IdOrNull(string name) => Guid.TryParse(ToolSupport.Str(current, name), out var g) ? g : null;
            bool Flag(string name) => current.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

            var body = new
            {
                date = date ?? ToolSupport.Str(current, "date"),
                amount = amount ?? ToolSupport.Dec(current, "amount"),
                description = description ?? ToolSupport.Str(current, "description"),
                vatAmount = vatAmount ?? (current.TryGetProperty("vatAmount", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : (decimal?)null),
                supplierId = supplier is null ? IdOrNull("supplierId") : null,
                supplierName = supplier,
                categoryId = typeName is null ? IdOrNull("categoryId") : null,
                categoryName = typeName,
                orderId = IdOrNull("orderId"),
                notes = notes ?? ToolSupport.Str(current, "notes"),
                noReceiptNeeded = Flag("noReceiptNeeded"),
                paidOutsideBank = Flag("paidOutsideBank"),
                vatPeriod = ToolSupport.Str(current, "vatPeriod"),
                expectedChargeId = IdOrNull("expectedChargeId"),
            };

            var updated = await api.SendAsync(HttpMethod.Put, $"/expenses/{id}", body, ct);
            return ToolEnvelope.Ok(ResultShaper.Shape(updated, ExpenseKeys));
        });

    private static bool Matches(string? value, string? wanted) =>
        string.IsNullOrWhiteSpace(wanted) ||
        (value is not null && value.Contains(wanted.Trim(), StringComparison.OrdinalIgnoreCase));
}
