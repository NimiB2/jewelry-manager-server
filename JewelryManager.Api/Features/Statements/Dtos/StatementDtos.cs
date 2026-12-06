using System.ComponentModel.DataAnnotations;
using JewelryManager.Api.Data.Entities;

namespace JewelryManager.Api.Features.Statements.Dtos;

/// <summary>Body of PUT /statements/settlement-keywords.</summary>
public record SaveKeywordsDto([Required] List<string> Keywords);

public record UploadResultResponse(
    Guid FileId,
    bool FileWasAlreadyUploaded,
    int Added,
    int AlreadyKnown,
    int CardSettlements,
    int AutoIgnored,
    int Pending,
    int AutoMatched);

public record StatementFileResponse(
    Guid Id, StatementSource Source, string FileName, DateOnly? PeriodFrom, DateOnly? PeriodTo,
    decimal TotalOut, int LineCount, int PendingCount, DateTime UploadedAt);

/// <summary>One bank or card charge (or income), and the expenses it is linked to.</summary>
public record StatementLineResponse(
    Guid Id,
    StatementSource Source,
    DateOnly Date,
    decimal Amount,
    string Description,
    string? Reference,
    StatementLineStatus Status,
    List<Guid> ExpenseIds,
    bool CoveredByCardStatement);
