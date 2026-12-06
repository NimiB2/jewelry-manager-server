using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Features.Documents;
using Microsoft.AspNetCore.Mvc;

namespace JewelryManager.Api.Features.Invoices;

/// <summary>The invoice reader on its own (nothing is saved). Receipts are stored through /documents.</summary>
[ApiController]
public class InvoicesController(InvoiceReadingService reading) : ControllerBase
{
    /// <summary>Whether invoices can be read automatically, so the screen knows what to promise.</summary>
    [HttpGet("invoices/reader")]
    public object ReaderStatus() => new { available = reading.IsAvailable };

    /// <summary>Reads the details off an invoice. Empty when no reader is connected.</summary>
    [HttpPost("invoices/read")]
    [RequestSizeLimit(DocumentFiles.MaxFileBytes + 1024 * 1024)]
    public async Task<InvoiceReadResponse> Read(IFormFile file)
    {
        if (file is null) throw new BadRequestException("No file was sent");

        await using var stream = file.OpenReadStream();
        return await reading.ReadAsync(file.FileName, file.Length, stream);
    }
}
