using System.ComponentModel.DataAnnotations;
using JewelryManager.Api.Data.Entities;

namespace JewelryManager.Api.Features.Expenses.Dtos;

/// <summary>
/// Body of POST /expenses and PUT /expenses/{id}. The supplier is given by id (picked from her list) or by
/// name (typed): an unknown name becomes a provisional supplier, never a silent new spelling.
/// </summary>
public record SaveExpenseDto(
    DateOnly Date,
    [Range(0.01, 100_000_000)] decimal Amount,
    [MaxLength(300)] string? Description,
    [Range(0, 100_000_000)] decimal? VatAmount = null,
    Guid? SupplierId = null,
    [MaxLength(100)] string? SupplierName = null,
    Guid? CategoryId = null,
    [MaxLength(100)] string? CategoryName = null,
    Guid? OrderId = null,
    [MaxLength(1000)] string? Notes = null,
    bool NoReceiptNeeded = false,
    bool PaidOutsideBank = false,
    [MaxLength(7)] string? VatPeriod = null,
    Guid? ExpectedChargeId = null,
    // Create it even though the same supplier, amount and date already exist.
    bool Force = false);

public enum ExpenseStatus
{
    Complete,
    MissingReceipt,
    AwaitingCharge,
    MissingBoth,
    NeedsReview,
}

public enum IntakeOutcome
{
    // A new expense was made.
    Created,
    // The receipt or charge was added to an expense that was already there.
    Attached,
    // This exact receipt (or the same payment) is already in the books; nothing was added.
    Duplicate,
    // The receipt is saved, but its amount could not be read: it waits in the inbox for details.
    NeedsDetails,
}

public record ExpenseDocumentResponse(Guid Id, string FileName, string ContentType, decimal Amount, string? DocumentNumber);

public record ExpenseChargeResponse(
    Guid LineId, DateOnly Date, decimal Amount, decimal LinkedAmount, string Description, StatementSource Source,
    int? InstallmentNumber = null, int? InstallmentTotal = null);

public record ExpenseResponse(
    Guid Id,
    DateOnly Date,
    decimal Amount,
    decimal? VatAmount,
    string Description,
    string? Notes,
    Guid? SupplierId,
    string? SupplierName,
    bool SupplierIsProvisional,
    Guid? CategoryId,
    string? CategoryName,
    CostBucket? Bucket,
    bool IsVatPayment,
    string? VatPeriod,
    Guid? OrderId,
    int? OrderNumber,
    Guid? ExpectedChargeId,
    bool NoReceiptNeeded,
    bool PaidOutsideBank,
    Guid? PossibleDuplicateOfId,
    ExpenseStatus Status,
    // How much of the amount the linked charges paid so far (installments, a deposit).
    decimal Charged,
    List<ExpenseDocumentResponse> Documents,
    List<ExpenseChargeResponse> Charges,
    DateTime CreatedAt);

public record IntakeResult(IntakeOutcome Outcome, ExpenseResponse? Expense, Guid? DocumentId, string Message);

public record ExpenseListResponse(List<ExpenseResponse> Items, decimal Total, int Count);

public record LinkDocumentDto([Required] Guid DocumentId, decimal? Amount = null);

public record LinkChargeDto([Required] Guid LineId, decimal? Amount = null);

public record MergeDuplicateDto([Required] Guid KeepId);
