using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Expenses;
using JewelryManager.Api.Features.Expenses.Dtos;
using Microsoft.AspNetCore.Mvc;

namespace JewelryManager.Api.Features.Documents;

[ApiController]
[Route("documents")]
public class DocumentsController(DocumentsService documents, ExpenseIntakeService intake) : ControllerBase
{
    /// <summary>"New receipt": one or more files, each read and placed in the books by itself.</summary>
    [HttpPost]
    [RequestSizeLimit(20 * (DocumentFiles.MaxFileBytes + 1024 * 1024))]
    public async Task<List<IntakeResult>> Upload(List<IFormFile> files)
    {
        if (files is null || files.Count == 0) throw new BadRequestException("No file was sent");
        if (files.Count > 20) throw new BadRequestException("אפשר עד 20 קבלות בפעם אחת");

        var results = new List<IntakeResult>();
        foreach (var file in files)
        {
            await using var stream = file.OpenReadStream();
            results.Add(await intake.FromUploadAsync(file.FileName, file.Length, stream, DocumentSource.App));
        }
        return results;
    }

    /// <summary>The file, only for a signed-in user of the same business.</summary>
    [HttpGet("{id:guid}/file")]
    public async Task<IActionResult> Download(Guid id)
    {
        var file = await documents.OpenAsync(id);
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(file.Content, file.ContentType, file.FileName);
    }

    /// <summary>A receipt that could not be read: the details she typed make it an expense.</summary>
    [HttpPost("{id:guid}/expense")]
    public Task<IntakeResult> Complete(Guid id, SaveExpenseDto dto) => intake.CompleteDocumentAsync(id, dto);

    /// <summary>Not needed in the books. The file is kept; it only stops asking for attention.</summary>
    [HttpPost("{id:guid}/dismiss")]
    public async Task<IActionResult> Dismiss(Guid id)
    {
        await documents.DismissAsync(id);
        return NoContent();
    }
}
