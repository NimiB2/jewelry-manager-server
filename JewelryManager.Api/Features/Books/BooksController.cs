using JewelryManager.Api.Features.Books.Dtos;
using JewelryManager.Api.Features.Expenses.Dtos;
using Microsoft.AspNetCore.Mvc;

namespace JewelryManager.Api.Features.Books;

[ApiController]
[Route("books")]
public class BooksController(
    BooksService books, InboxService inbox, AccountantExportService export, BooksMaintenanceService maintenance, TidyService tidy, FreshStartService fresh) : ControllerBase
{
    /// <param name="month">Like 2026-12.</param>
    [HttpGet("month/{month}")]
    public Task<MonthResponse> Month(string month) => books.MonthAsync(month);

    /// <summary>Salary and profit of a month, or of the whole year without month.</summary>
    [HttpGet("earnings/{year:int}")]
    public Task<EarningsResponse> Earnings(int year, int? month) => books.EarningsAsync(year, month);

    [HttpGet("vat/{year:int}")]
    public Task<List<VatPeriodResponse>> Vat(int year) => books.VatPeriodsAsync(year);

    [HttpPut("budget/{month}")]
    public async Task<IActionResult> SetBudget(string month, SaveBudgetDto dto)
    {
        await books.SetBudgetAsync(month, dto.Amount);
        return NoContent();
    }

    [HttpGet("settings")]
    public Task<BooksSettingsResponse> Settings() => books.GetSettingsAsync();

    [HttpPut("settings")]
    public Task<BooksSettingsResponse> SaveSettings(SaveBooksSettingsDto dto) => books.SaveSettingsAsync(dto);

    // ── Owner draws ──

    [HttpGet("draws")]
    public Task<List<DrawResponse>> Draws(DateOnly from, DateOnly to) => books.DrawsAsync(from, to);

    [HttpPost("draws")]
    public Task<DrawResponse> AddDraw(SaveDrawDto dto) => books.AddDrawAsync(dto);

    [HttpDelete("draws/{id:guid}")]
    public async Task<IActionResult> DeleteDraw(Guid id)
    {
        await books.DeleteDrawAsync(id);
        return NoContent();
    }

    // ── Inbox ──

    [HttpGet("inbox")]
    public Task<InboxResponse> Inbox() => inbox.ListAsync();

    [HttpPost("charges/{lineId:guid}/expense")]
    public Task<ExpenseResponse> ChargeAsExpense(Guid lineId, ChargeAsExpenseDto dto) => inbox.ChargeAsExpenseAsync(lineId, dto);

    [HttpPost("charges/{lineId:guid}/link/{expenseId:guid}")]
    public Task<ExpenseResponse> LinkCharge(Guid lineId, Guid expenseId) => inbox.LinkChargeAsync(lineId, expenseId);

    [HttpPost("charges/{lineId:guid}/ignore")]
    public async Task<IActionResult> IgnoreCharge(Guid lineId, IgnoreChargeDto dto)
    {
        await inbox.IgnoreChargeAsync(lineId, dto.AlwaysForThisPayee);
        return NoContent();
    }

    [HttpPost("charges/{lineId:guid}/draw")]
    public async Task<IActionResult> ChargeAsDraw(Guid lineId)
    {
        await inbox.ChargeAsDrawAsync(lineId, books);
        return NoContent();
    }

    [HttpPost("charges/group/expense")]
    public async Task<object> ChargesAsExpenses(ChargesAsExpensesDto dto) => new { done = await inbox.ChargesAsExpensesAsync(dto.LineIds, dto.Expense) };

    [HttpPost("charges/group/ignore")]
    public async Task<IActionResult> IgnoreCharges(IgnoreChargesDto dto)
    {
        await inbox.IgnoreChargesAsync(dto.LineIds, dto.AlwaysForThisPayee);
        return NoContent();
    }

    [HttpPost("expenses/{expenseId:guid}/no-receipt")]
    public async Task<IActionResult> NoReceipt(Guid expenseId, IgnoreChargeDto dto)
    {
        await inbox.NoReceiptAsync(expenseId, dto.AlwaysForThisPayee);
        return NoContent();
    }

    [HttpPost("expenses/{expenseId:guid}/not-business")]
    public async Task<IActionResult> NotBusiness(Guid expenseId, IgnoreChargeDto dto)
    {
        await inbox.NotBusinessAsync(expenseId, dto.AlwaysForThisPayee);
        return NoContent();
    }

    [HttpPost("charges/ignore-older")]
    public async Task<object> IgnoreOlder(IgnoreOlderDto dto) => new { ignored = await inbox.IgnoreOlderAsync(dto.Before) };

    // ── Accountant ──

    /// <summary>Receipts and sheets of a period (a VAT period or a year) in one ZIP.</summary>
    [HttpGet("export")]
    public async Task<FileContentResult> Export(DateOnly from, DateOnly to) =>
        File(await export.BuildAsync(from, to), "application/zip", $"books_{from:yyyy-MM-dd}_{to:yyyy-MM-dd}.zip");

    // ── The move from the first expenses model ──

    /// <summary>What the tidy-up of all the books would do. Changes nothing.</summary>
    [HttpGet("tidy")]
    public Task<TidyPreviewResponse> Tidy() => tidy.PreviewAsync();

    /// <summary>What a clean start of the expenses would keep and remove. Changes nothing.</summary>
    [HttpGet("fresh-start")]
    public Task<FreshStartPreviewResponse> FreshStart() => fresh.PreviewAsync();

    [HttpPost("fresh-start/apply")]
    public Task<FreshStartPreviewResponse> ApplyFreshStart() => fresh.ApplyAsync();

    [HttpPost("tidy/apply")]
    public Task<TidyResultResponse> ApplyTidy() => tidy.ApplyAsync();

    [HttpGet("migration")]
    public Task<MigrationStatusResponse> Migration() => maintenance.StatusAsync();

    [HttpPost("migration/run")]
    public Task<MigrationStatusResponse> RunMigration() => maintenance.RunAsync();

    [HttpPost("migration/adopt-files")]
    public Task<MigrationStatusResponse> AdoptFiles() => maintenance.AdoptLooseFilesAsync();

    [HttpPost("migration/reread")]
    public async Task<object> ReRead(int max = 10) => new { read = await maintenance.ReReadAsync(max) };
}
