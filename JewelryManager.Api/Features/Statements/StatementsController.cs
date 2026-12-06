using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Statements.Dtos;
using Microsoft.AspNetCore.Mvc;

namespace JewelryManager.Api.Features.Statements;

[ApiController]
[Route("statements")]
public class StatementsController(StatementsService service) : ControllerBase
{
    /// <param name="source">Bank or Card.</param>
    [HttpPost("upload")]
    [RequestSizeLimit(StatementsService.MaxFileBytes + 1024 * 1024)]
    public async Task<UploadResultResponse> Upload(IFormFile file, [FromForm] StatementSource source)
    {
        if (file is null) throw new BadRequestException("No file was sent");

        await using var stream = file.OpenReadStream();
        return await service.UploadAsync(source, file.FileName, file.Length, stream);
    }

    [HttpGet("files")]
    public Task<List<StatementFileResponse>> GetFiles() => service.GetFilesAsync();

    [HttpDelete("files/{id:guid}")]
    public async Task<IActionResult> DeleteFile(Guid id)
    {
        await service.DeleteFileAsync(id);
        return NoContent();
    }

    /// <param name="month">Like 2026-09. Omit for every month.</param>
    [HttpGet("lines")]
    public Task<List<StatementLineResponse>> GetLines(string? month, StatementLineStatus? status) =>
        service.GetLinesAsync(month, status);

    [HttpGet("settlement-keywords")]
    public Task<List<string>> GetKeywords() => service.GetKeywordsAsync();

    [HttpPut("settlement-keywords")]
    public Task<List<string>> SaveKeywords(SaveKeywordsDto dto) => service.SaveKeywordsAsync(dto.Keywords);
}
