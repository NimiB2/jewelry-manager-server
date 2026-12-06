namespace JewelryManager.Api.Data.Entities;

public enum DocumentSource
{
    App,
    WhatsApp,
    Import,
    // Copied from the first expenses model, where the file hung on the expense itself.
    Legacy,
}

public enum DocumentReadStatus
{
    NotRead,
    Read,
    Failed,
}

/// <summary>
/// A receipt or invoice file. It belongs to no expense: an expense only links to it, so deleting or
/// changing an expense can never remove a receipt.
/// </summary>
public class Document
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }

    // The generated name inside private storage, and the original name for display and download.
    public string StoredName { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";

    // SHA-256 of the file: the same file uploaded twice is found by it. Null until computed.
    public string? FileHash { get; set; }

    // What was read off the document (by the reader or typed by hand). All optional.
    public string? DocumentNumber { get; set; }
    public string? SupplierTaxId { get; set; }
    public string? SupplierName { get; set; }
    public decimal? Total { get; set; }
    public decimal? VatAmount { get; set; }
    public string Currency { get; set; } = "ILS";
    public DateOnly? DocumentDate { get; set; }
    public string? Description { get; set; }

    public DocumentSource Source { get; set; }
    public DocumentReadStatus ReadStatus { get; set; }

    // She said this file is not needed in the books (a second copy, a private receipt). It is kept, only hidden.
    public bool Dismissed { get; set; }

    // The first-model expense this file was copied from, so the copy can be checked and never repeated.
    public Guid? LegacyExpenseId { get; set; }

    public DateTime UploadedAt { get; set; }
}
