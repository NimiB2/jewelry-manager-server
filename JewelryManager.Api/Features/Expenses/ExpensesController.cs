using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books;
using JewelryManager.Api.Features.Documents;
using JewelryManager.Api.Features.Expenses.Dtos;
using Microsoft.AspNetCore.Mvc;

namespace JewelryManager.Api.Features.Expenses;

[ApiController]
[Route("expenses")]
public class ExpensesController(ExpensesService service, ExpenseIntakeService intake) : ControllerBase
{
    [HttpGet]
    public Task<ExpenseListResponse> List(
        DateOnly? from, DateOnly? to, string? status, string? bucket, Guid? supplierId, Guid? categoryId, string? q) =>
        service.ListAsync(from, to, EnumText.Parse<ExpenseStatus>(status), EnumText.Parse<CostBucket>(bucket), supplierId, categoryId, q);

    [HttpGet("{id:guid}")]
    public Task<ExpenseResponse> Get(Guid id) => service.GetAsync(id);

    /// <summary>A typed expense. A likely double of an existing one comes back as Duplicate unless Force is set.</summary>
    [HttpPost]
    public Task<IntakeResult> Create(SaveExpenseDto dto) => intake.CreateManualAsync(dto);

    [HttpPut("{id:guid}")]
    public Task<ExpenseResponse> Update(Guid id, SaveExpenseDto dto) => service.UpdateAsync(id, dto);

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        await service.DeleteAsync(id);
        return NoContent();
    }

    [HttpPost("{id:guid}/receipt")]
    [RequestSizeLimit(DocumentFiles.MaxFileBytes + 1024 * 1024)]
    public async Task<IntakeResult> UploadReceipt(Guid id, IFormFile file)
    {
        if (file is null) throw new BadRequestException("No file was sent");
        await using var stream = file.OpenReadStream();
        return await intake.AttachUploadAsync(id, file.FileName, file.Length, stream, DocumentSource.App);
    }

    [HttpPost("{id:guid}/documents")]
    public Task<ExpenseResponse> LinkDocument(Guid id, LinkDocumentDto dto) => service.LinkDocumentAsync(id, dto.DocumentId, dto.Amount);

    [HttpDelete("{id:guid}/documents/{documentId:guid}")]
    public Task<ExpenseResponse> UnlinkDocument(Guid id, Guid documentId) => service.UnlinkDocumentAsync(id, documentId);

    [HttpPost("{id:guid}/charges")]
    public Task<ExpenseResponse> LinkCharge(Guid id, LinkChargeDto dto) => service.LinkChargeAsync(id, dto.LineId, dto.Amount);

    [HttpDelete("{id:guid}/charges/{lineId:guid}")]
    public Task<ExpenseResponse> UnlinkCharge(Guid id, Guid lineId) => service.UnlinkChargeAsync(id, lineId);

    [HttpPost("{id:guid}/not-duplicate")]
    public Task<ExpenseResponse> NotDuplicate(Guid id) => service.NotDuplicateAsync(id);

    /// <summary>This expense and KeepId are one payment: this one is folded into the kept one.</summary>
    [HttpPost("{id:guid}/merge")]
    public Task<ExpenseResponse> Merge(Guid id, MergeDuplicateDto dto) => service.MergeIntoAsync(id, dto.KeepId);
}
