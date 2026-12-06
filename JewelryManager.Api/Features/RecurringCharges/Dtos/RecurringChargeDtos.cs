using System.ComponentModel.DataAnnotations;

namespace JewelryManager.Api.Features.RecurringCharges.Dtos;

public record SaveRecurringChargeDto(
    [Required, MaxLength(300)] string Description,
    [Range(0.01, 100_000_000)] decimal Amount,
    [Range(1, 12)] int EveryMonths,
    [Range(1, 31)] int DayOfMonth,
    DateOnly StartDate,
    Guid? SupplierId = null,
    [MaxLength(100)] string? SupplierName = null,
    Guid? CategoryId = null,
    [Range(0, 100)] decimal TolerancePercent = 10,
    bool NoReceiptNeeded = false,
    bool PaidOutsideBank = false,
    bool IsActive = true);

public enum OccurrenceState
{
    // Its charge arrived (an expense is linked to it).
    Arrived,
    // Not yet: the due date has not passed by much.
    Upcoming,
    // The due date passed and nothing came.
    Missing,
}

public record RecurringChargeResponse(
    Guid Id,
    string Description,
    decimal Amount,
    int EveryMonths,
    int DayOfMonth,
    DateOnly StartDate,
    Guid? SupplierId,
    string? SupplierName,
    Guid? CategoryId,
    string? CategoryName,
    decimal TolerancePercent,
    bool NoReceiptNeeded,
    bool PaidOutsideBank,
    bool IsActive,
    DateOnly? NextDue);

/// <summary>One recurring charge in one month: when it is due and whether it came.</summary>
public record OccurrenceResponse(
    Guid ChargeId, string Description, decimal ExpectedAmount, DateOnly DueDate, OccurrenceState State,
    Guid? ExpenseId, decimal? ActualAmount, bool PaidOutsideBank);

/// <summary>Body of POST /recurring/{id}/paid: she confirms a charge that never shows in the bank.</summary>
public record MarkPaidDto(DateOnly DueDate, [Range(0.01, 100_000_000)] decimal? Amount = null);
