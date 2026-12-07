using System.ComponentModel.DataAnnotations;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Expenses.Dtos;
using JewelryManager.Api.Features.RecurringCharges.Dtos;

namespace JewelryManager.Api.Features.Books.Dtos;

public record BucketTotal(CostBucket Bucket, decimal Total, decimal Vat, int Count, List<CategoryTotal> Categories);

public record CategoryTotal(Guid? CategoryId, string Name, decimal Total, int Count);

/// <summary>
/// Each line of "can the business pay my salary this month", in order: in, out, VAT, recurring and marketing
/// still to come, buffer = free for the salary; then the salary, what of it the month can pay, what she took.
/// </summary>
public record DrawBreakdown(
    decimal Received, decimal Refunded, decimal Paid, decimal VatToSetAside, decimal RecurringStillDue,
    decimal MarketingPlanned, decimal SafetyBuffer, decimal FreeForSalary,
    decimal Salary, decimal CanPay, decimal AlreadyDrawn, decimal LeftToDraw);

public record VatSummary(decimal Rate, decimal OnSales, decimal OnExpenses, decimal Owed, int ExpensesWithUnknownVat);

/// <summary>
/// The month's marketing, and next month's: each with the budget she set and a suggestion (a percent of the
/// sales expected that month). FromLastYear says the expectation is the same month a year earlier.
/// </summary>
public record MarketingSummary(
    decimal? Budget, decimal Spent, decimal? Remaining, decimal? SuggestedBudget,
    string NextMonth, decimal? NextBudget, decimal? NextSuggested, decimal Percent, bool FromLastYear);

public record MaterialSummary(decimal Expected, decimal Actual, int OrdersWithoutExpectation);

/// <summary>Her salary by the hours the month's orders took, at the hourly rate each order was priced with.</summary>
public record HoursSalary(decimal Amount, decimal Hours, decimal Rate);

/// <summary>What the business earned in a month or a year: the salary by hours and the profit before and after it.</summary>
public record EarningsResponse(
    string Period,
    DateOnly From,
    DateOnly To,
    decimal Salary,
    decimal Hours,
    decimal Rate,
    List<SalaryOrder> Orders,
    decimal Sales,
    decimal VatOnSales,
    decimal OrderCosts,
    decimal OperationsCosts,
    decimal MarketingCosts,
    decimal EquipmentCosts,
    // Sales without VAT, less order, operations, marketing and equipment costs.
    decimal ProfitBeforeSalary,
    // Income tax and national insurance advances: paid from the profit, not costs of it.
    decimal TaxAdvances,
    // What stays in the business after the tax advances and her salary.
    decimal ProfitAfterSalary,
    decimal? SalesPerHour,
    EarningsCompare? Previous);

public record SalaryOrder(Guid OrderId, int Number, string? Customer, decimal Hours, decimal Rate, decimal Salary);

public record EarningsCompare(decimal Sales, decimal Salary, decimal ProfitBeforeSalary);

public record SoldOrder(Guid IncomeId, Guid? OrderId, int? OrderNumber, string? Customer, string Description, DateOnly Date, decimal Amount, decimal Received);

public record MonthResponse(
    string Month,
    decimal Sold,
    int OrdersSold,
    decimal Received,
    decimal Refunded,
    decimal Expenses,
    List<BucketTotal> Buckets,
    decimal VatPaymentsThisMonth,
    decimal Profit,
    VatSummary Vat,
    List<OccurrenceResponse> Recurring,
    decimal Drawn,
    DrawBreakdown Draw,
    MarketingSummary Marketing,
    MaterialSummary Material,
    List<SoldOrder> SoldOrders,
    int StoreOrderAlerts,
    HoursSalary Salary,
    AccountMonth Account);

/// <summary>The month as the bank account saw it, for the screen that answers "what happened in my account".</summary>
public record AccountMonth(
    decimal RecurringPaid, decimal RecurringTotal, int MissingReceipts, int OrdersNotFullyPaid, DateOnly VatDueDate, string VatPeriod);

public record VatPeriodResponse(
    string Period, DateOnly From, DateOnly To, decimal Sales, decimal VatOnSales, decimal Purchases, decimal VatOnPurchases,
    decimal Owed, decimal Paid, decimal Balance, int ExpensesWithUnknownVat, bool IsOpen);

public record SaveDrawDto(DateOnly Date, [Range(0.01, 100_000_000)] decimal Amount, [MaxLength(300)] string? Note = null);

public record DrawResponse(Guid Id, DateOnly Date, decimal Amount, string? Note, bool FromBank);

public record SaveBudgetDto([Range(0, 100_000_000)] decimal Amount);

// ── Inbox ──

public enum InboxKind
{
    // A bank or card charge that is not part of any expense yet.
    Charge,
    // A receipt whose details could not be read.
    ReceiptNeedsDetails,
    // An expense with its charge but without the receipt.
    MissingReceipt,
    // An expense with a receipt whose charge did not show up.
    AwaitingCharge,
    NewSupplier,
    PossibleDuplicate,
    RecurringMissing,
    MarketingBudget,
    VatPeriodDue,
    DeletedOrderWithPayment,
    OlderCharges,
    // Several charges of one name with nothing to match: one question for all of them.
    ChargeGroup,
}

public record InboxItem(
    InboxKind Kind,
    string Key,
    string Title,
    string? Detail,
    decimal? Amount,
    DateOnly? Date,
    Guid? LineId,
    Guid? ExpenseId,
    Guid? DocumentId,
    Guid? SupplierId,
    Guid? ChargeId,
    Guid? OrderId,
    string? Period,
    List<ExpenseResponse>? Candidates,
    List<Guid>? LineIds = null);

public record InboxResponse(List<InboxItem> Items, int Count);

/// <summary>Body of POST /books/charges/{id}/expense: what a charge is, as she told the inbox.</summary>
public record ChargeAsExpenseDto(
    Guid? SupplierId,
    [MaxLength(100)] string? SupplierName,
    Guid? CategoryId,
    [MaxLength(300)] string? Description,
    bool NoReceiptNeeded = false,
    // From now on, charges of this payee need no receipt (bank fees, tax advances).
    bool SupplierNeedsNoReceipt = false,
    Guid? OrderId = null);

public record IgnoreChargeDto(bool AlwaysForThisPayee = false);

public record ChargesAsExpensesDto([Required, MinLength(1), MaxLength(500)] List<Guid> LineIds, [Required] ChargeAsExpenseDto Expense);

public record IgnoreChargesDto([Required, MinLength(1), MaxLength(500)] List<Guid> LineIds, bool AlwaysForThisPayee = false);

public record IgnoreOlderDto(DateOnly Before);

// ── Migration check ──

public record MigrationStatusResponse(
    bool Ran,
    DateTime? RanAt,
    string? Summary,
    int LegacyExpenses,
    int LegacyExpensesWithFile,
    int DocumentsFromLegacy,
    int ExpensesFromLegacy,
    int DocumentsTotal,
    int DocumentsWithoutHash,
    int DocumentsNotRead,
    int FilesOnDisk,
    int FilesMissing,
    int FilesNotInBooks,
    List<string> MissingFiles);

// ── Tidy-up of all the books ──

/// <summary>How messy the books are, year by year, and what the tidy-up would do. Read only.</summary>
public record TidyPreviewResponse(List<TidyYear> Years, int ProvisionalSuppliers, int FlaggedDuplicates, TidyActions Actions);

public record TidyYear(int Year, int Expenses, int NoCategory, int NoSupplier, int MissingReceipt, int NoCharge, int OpenCharges);

public record TidyActions(
    int CategoryFills, int SupplierDefaults, int ChargeLinks, int TransferLinks, int Merges, int ExpensesFromCharges, int IgnoredCharges,
    int ChargesUnknownPayee, int ChargesAmbiguous);

/// <summary>What the tidy-up did, and how many charges are left as questions.</summary>
public record TidyResultResponse(
    int CategoriesFilled, int SuppliersLearned, int ChargesLinked, int Merged, int ExpensesFromCharges, int ChargesIgnored, int Skipped,
    int LeftAsQuestions);

/// <summary>What a clean start keeps and removes. LastRun: when it was last done, if ever.</summary>
public record FreshStartPreviewResponse(int ExpensesKept, int ExpensesRemoved, int ChargesRemoved, int Receipts, DateTime? LastRun);

// ── Settings of the books ──

/// <summary>The VAT rate is shown for reference only: it is the "vat" fee of the pricing settings.</summary>
public record BooksSettingsResponse(decimal VatRatePercent, int VatReportingMonths, decimal SafetyBuffer, decimal MarketingPercent);

public record SaveBooksSettingsDto(
    [Range(1, 2)] int VatReportingMonths, [Range(0, 100_000_000)] decimal SafetyBuffer, [Range(0, 100)] decimal? MarketingPercent = null);
