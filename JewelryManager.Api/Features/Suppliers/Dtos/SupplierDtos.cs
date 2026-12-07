using System.ComponentModel.DataAnnotations;

namespace JewelryManager.Api.Features.Suppliers.Dtos;

public record SaveSupplierDto(
    [Required, MaxLength(100)] string Name,
    [MaxLength(20)] string? TaxId,
    Guid? DefaultCategoryId,
    bool ReceiptExpected = true,
    bool IgnoreCharges = false);

public record MergeSuppliersDto([Required] Guid TargetId, [Required, MinLength(1)] List<Guid> SourceIds);

public record ArchiveSupplierDto(bool Archived);

public record MarkDifferentDto([Required, MinLength(2)] List<Guid> Ids);

public record AddAliasDto([Required, MaxLength(300)] string Text);

public record SupplierResponse(
    Guid Id,
    string Name,
    string? TaxId,
    Guid? DefaultCategoryId,
    string? DefaultCategoryName,
    bool ReceiptExpected,
    bool IgnoreCharges,
    bool IsProvisional,
    bool IsArchived,
    int ExpenseCount,
    decimal ExpenseTotal,
    DateOnly? LastExpenseDate,
    List<string> Aliases);
