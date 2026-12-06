using System.Security.Cryptography;
using JewelryManager.Api.Auth;
using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Invoices;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Documents;

/// <summary>The file rules every receipt follows, wherever it comes from.</summary>
public static class DocumentFiles
{
    public const long MaxFileBytes = 10 * 1024 * 1024;

    // The type served back is decided here from the extension, never taken from the upload.
    public static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".webp"] = "image/webp",
        [".heic"] = "image/heic",
    };

    public static string Sanitize(string value, int max = 60)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string(value.Select(c => bad.Contains(c) ? '-' : c).ToArray()).Trim();
        return clean.Length > max ? clean[..max] : clean;
    }

    public static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content));
}

public record InvoiceFile(Stream Content, string ContentType, string FileName);

/// <summary>A stored upload, and the document that already had the very same file (if any).</summary>
public record StoredDocument(Document Document, Document? SameFile, InvoiceSuggestion? Read);

/// <summary>
/// Receipt files: stored privately, never deleted, found again by their hash, and read by the invoice reader.
/// Nothing here creates an expense; that is the intake's job.
/// </summary>
public class DocumentsService(AppDbContext db, CurrentUserAccessor tenant, IInvoiceStorage storage, InvoiceReadingService reading)
{
    /// <summary>
    /// Stores the file, unless the very same file is already stored: then that document is returned as
    /// SameFile and nothing new is saved. A new file is read by the reader when one is connected. Saved here.
    /// </summary>
    public async Task<StoredDocument> StoreAsync(string fileName, long length, Stream content, DocumentSource source)
    {
        var extension = Path.GetExtension(fileName);
        if (!DocumentFiles.ContentTypes.TryGetValue(extension, out var contentType))
            throw new BadRequestException("אפשר לצרף תמונה (JPG, PNG, WEBP, HEIC) או קובץ PDF");
        if (length is <= 0 or > DocumentFiles.MaxFileBytes)
            throw new BadRequestException("הקובץ ריק או גדול מ-10MB");

        var businessId = tenant.GetBusinessId();
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer);
        var bytes = buffer.ToArray();
        var hash = DocumentFiles.Hash(bytes);

        var same = await db.Documents.FirstOrDefaultAsync(d => d.BusinessId == businessId && d.FileHash == hash);
        if (same is not null) return new StoredDocument(same, same, null);

        var storedName = $"{Guid.NewGuid():N}{extension.ToLowerInvariant()}";
        using (var file = new MemoryStream(bytes)) await storage.SaveAsync(businessId, storedName, file);

        var document = new Document
        {
            Id = Guid.NewGuid(), BusinessId = businessId, StoredName = storedName,
            FileName = DocumentFiles.Sanitize(Path.GetFileName(fileName), 260), ContentType = contentType,
            FileHash = hash, Source = source, ReadStatus = DocumentReadStatus.NotRead, UploadedAt = DateTime.UtcNow,
        };

        InvoiceSuggestion? read = null;
        if (reading.IsAvailable)
        {
            using var stream = new MemoryStream(bytes);
            read = (await reading.ReadAsync(fileName, bytes.Length, stream)).Suggestion;
            ApplyRead(document, read);
        }

        db.Documents.Add(document);
        await db.SaveChangesAsync();
        return new StoredDocument(document, null, read);
    }

    /// <summary>Reads a stored document again (e.g. one copied from the first model without details). Saved here.</summary>
    public async Task<InvoiceSuggestion?> ReReadAsync(Document document)
    {
        if (!reading.IsAvailable) return null;
        await using var source = await storage.OpenReadAsync(document.BusinessId, document.StoredName);
        if (source is null)
        {
            document.ReadStatus = DocumentReadStatus.Failed;
            await db.SaveChangesAsync();
            return null;
        }

        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer);
        buffer.Position = 0;
        var read = (await reading.ReadAsync(document.FileName.Length > 0 ? document.FileName : document.StoredName, buffer.Length, buffer)).Suggestion;
        ApplyRead(document, read, keepExisting: true);
        await db.SaveChangesAsync();
        return read;
    }

    public async Task<InvoiceFile> OpenAsync(Guid id)
    {
        var document = await FindAsync(id);
        var stream = await storage.OpenReadAsync(document.BusinessId, document.StoredName)
            ?? throw new NotFoundException("The receipt file is missing");
        return new InvoiceFile(stream, document.ContentType, document.FileName.Length > 0 ? document.FileName : document.StoredName);
    }

    public async Task<Document> FindAsync(Guid id, bool tracking = false)
    {
        var businessId = tenant.GetBusinessId();
        var query = tracking ? db.Documents : db.Documents.AsNoTracking();
        return await query.FirstOrDefaultAsync(d => d.Id == id && d.BusinessId == businessId)
            ?? throw new NotFoundException("Receipt not found");
    }

    public async Task DismissAsync(Guid id)
    {
        var document = await FindAsync(id, tracking: true);
        document.Dismissed = true;
        await db.SaveChangesAsync();
    }

    /// <summary>Fills a missing hash from the stored file. False when the file is gone.</summary>
    public static async Task<bool> FillHashAsync(Document document, IInvoiceStorage storage)
    {
        await using var source = await storage.OpenReadAsync(document.BusinessId, document.StoredName);
        if (source is null) return false;
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer);
        document.FileHash = DocumentFiles.Hash(buffer.ToArray());
        return true;
    }

    private static void ApplyRead(Document document, InvoiceSuggestion? read, bool keepExisting = false)
    {
        document.ReadStatus = read is null ? DocumentReadStatus.Failed : DocumentReadStatus.Read;
        if (read is null) return;

        T? Pick<T>(T? current, T? found) => keepExisting && current is not null ? current : found ?? current;

        document.Total = Pick(document.Total, read.Amount);
        document.VatAmount = Pick(document.VatAmount, read.VatAmount);
        document.DocumentDate = Pick(document.DocumentDate, read.Date);
        document.SupplierName = Pick(document.SupplierName, read.Supplier is null ? null : Cut(read.Supplier, 100));
        document.SupplierTaxId = Pick(document.SupplierTaxId, read.SupplierTaxId);
        document.DocumentNumber = Pick(document.DocumentNumber, read.DocumentNumber);
        document.Description = Pick(document.Description, read.Description is null ? null : Cut(read.Description, 300));
        if (read.Currency is not null && (!keepExisting || document.Currency == "ILS")) document.Currency = read.Currency;
    }

    private static string Cut(string text, int max) => text.Length > max ? text[..max] : text;
}
