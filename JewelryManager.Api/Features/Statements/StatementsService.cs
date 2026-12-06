using System.Security.Cryptography;
using System.Text;
using JewelryManager.Api.Auth;
using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books;
using JewelryManager.Api.Features.Expenses;
using JewelryManager.Api.Features.Statements.Dtos;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Statements;

/// <summary>
/// Reads bank and card statements (files, or RiseUp) into charge lines. A line is never an expense by
/// itself: each new one goes through the expense intake, which links it to its expense, makes one from a
/// recurring charge or a no-receipt supplier, or leaves it in the inbox for her to decide.
/// </summary>
public partial class StatementsService(
    AppDbContext db, CurrentUserAccessor tenant, IStatementFileParser parser, ExpenseIntakeService intake)
{
    public const long MaxFileBytes = 5 * 1024 * 1024;

    private static readonly string[] DefaultKeywords =
        ["ויזה", "מקס", "כאל", "ישראכרט", "אמריקן אקספרס", "דיינרס", "לאומי קארד", "visa", "max", "cal", "isracard"];

    // ── Upload ────────────────────────────────────────────────────────────────

    public async Task<UploadResultResponse> UploadAsync(StatementSource source, string fileName, long length, Stream content)
    {
        if (length <= 0) throw new BadRequestException("הקובץ ריק");
        if (length > MaxFileBytes) throw new BadRequestException("הקובץ גדול מדי (עד 5MB)");

        var businessId = tenant.GetBusinessId();

        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer);
        var bytes = buffer.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));

        buffer.Position = 0;
        var parsed = parser.Parse(fileName, buffer, source);
        var keywords = await GetKeywordsAsync();

        // The same file again is read again: rows already known are skipped.
        var file = await db.StatementFiles.FirstOrDefaultAsync(f => f.BusinessId == businessId && f.FileHash == hash);
        var reuploaded = file is not null;
        if (file is null)
        {
            file = new StatementFile
            {
                Id = Guid.NewGuid(), BusinessId = businessId, Source = source, FileName = Truncate(Path.GetFileName(fileName), 260),
                FileHash = hash, PeriodFrom = parsed.Min(l => l.Date), PeriodTo = parsed.Max(l => l.Date),
                TotalOut = parsed.Sum(l => l.Amount), UploadedAt = DateTime.UtcNow,
            };
            db.StatementFiles.Add(file);
        }

        var candidates = BuildLines(file, parsed, keywords);
        var (fresh, waiting, settled) = await AddFreshLinesAsync(businessId, candidates, "ההעלאה לא הסתיימה, אפשר לנסות שוב");

        return new UploadResultResponse(
            file.Id, reuploaded, fresh.Count, candidates.Count - fresh.Count,
            fresh.Count(l => l.Status == StatementLineStatus.CardSettlement),
            fresh.Count(l => l.Status == StatementLineStatus.Ignored),
            waiting,
            settled);
    }

    // A row already read from an overlapping statement is skipped; the new ones go through the intake.
    private async Task<(List<StatementLine> Fresh, int Waiting, int Settled)> AddFreshLinesAsync(Guid businessId, List<StatementLine> candidates, string failure)
    {
        var known = await KnownFingerprintsAsync(businessId, candidates.Select(l => l.Fingerprint).ToList());
        var fresh = candidates.Where(l => !known.Contains(l.Fingerprint)).ToList();
        db.StatementLines.AddRange(fresh);

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            throw new BadRequestException(failure);
        }

        await LinkSettlementsAsync(businessId);
        var pending = fresh.Where(l => l.Status == StatementLineStatus.Pending).Select(l => l.Id).ToList();
        var settled = await intake.ProcessChargesAsync(pending);
        return (fresh, pending.Count - settled, settled);
    }

    private static List<StatementLine> BuildLines(StatementFile file, List<ParsedStatementLine> parsed, List<string> keywords)
    {
        var now = DateTime.UtcNow;
        var seen = new Dictionary<string, int>();
        var lines = new List<StatementLine>();

        foreach (var p in parsed)
        {
            // Two identical rows in one statement (two coffees on one day) are both real: the count tells them apart.
            var basis = $"{file.Source}|{p.Date:yyyy-MM-dd}|{p.Amount}|{p.Description.Trim().ToLowerInvariant()}|{p.Reference}";
            var occurrence = seen.GetValueOrDefault(basis) + 1;
            seen[basis] = occurrence;

            lines.Add(new StatementLine
            {
                Id = Guid.NewGuid(), BusinessId = file.BusinessId, FileId = file.Id, Source = file.Source,
                Date = p.Date, Amount = p.Amount, Description = p.Description, Reference = p.Reference,
                Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{basis}|{occurrence}"))),
                Status = InitialStatus(file.Source, p, keywords), CreatedAt = now,
                InstallmentNumber = Installment.Of(p.Description)?.Number, InstallmentTotal = Installment.Of(p.Description)?.Total,
            });
        }

        return lines;
    }

    // Money coming in is not an expense, and the bank's lump-sum card charge is covered by the card statement.
    private static StatementLineStatus InitialStatus(StatementSource source, ParsedStatementLine line, List<string> keywords)
    {
        if (line.Amount < 0) return StatementLineStatus.Ignored;
        if (source == StatementSource.Bank && IsSettlement(line.Description, keywords)) return StatementLineStatus.CardSettlement;
        return StatementLineStatus.Pending;
    }

    private static bool IsSettlement(string description, List<string> keywords) =>
        keywords.Any(k => description.Contains(k, StringComparison.OrdinalIgnoreCase));

    private async Task<HashSet<string>> KnownFingerprintsAsync(Guid businessId, List<string> fingerprints)
    {
        var known = new HashSet<string>();
        foreach (var batch in fingerprints.Chunk(500))
        {
            var found = await db.StatementLines.AsNoTracking()
                .Where(l => l.BusinessId == businessId && batch.Contains(l.Fingerprint))
                .Select(l => l.Fingerprint)
                .ToListAsync();
            known.UnionWith(found);
        }
        return known;
    }

    // A bank settlement is covered when a card statement was uploaded whose total is the same amount.
    private async Task LinkSettlementsAsync(Guid businessId)
    {
        var open = await db.StatementLines
            .Where(l => l.BusinessId == businessId && l.Status == StatementLineStatus.CardSettlement && l.CoveredByFileId == null)
            .ToListAsync();
        if (open.Count == 0) return;

        var cards = await db.StatementFiles.AsNoTracking()
            .Where(f => f.BusinessId == businessId && f.Source == StatementSource.Card)
            .ToListAsync();
        var used = await db.StatementLines.AsNoTracking()
            .Where(l => l.BusinessId == businessId && l.CoveredByFileId != null)
            .Select(l => l.CoveredByFileId!.Value)
            .ToListAsync();
        var taken = used.ToHashSet();

        foreach (var line in open.OrderBy(l => l.Date))
        {
            var card = cards.FirstOrDefault(c => !taken.Contains(c.Id) && Math.Abs(c.TotalOut - line.Amount) < 0.01m);
            if (card is null) continue;
            line.CoveredByFileId = card.Id;
            taken.Add(card.Id);
        }

        await db.SaveChangesAsync();
    }

    // ── Files ─────────────────────────────────────────────────────────────────

    public async Task<List<StatementFileResponse>> GetFilesAsync()
    {
        var businessId = tenant.GetBusinessId();
        var files = await db.StatementFiles.AsNoTracking()
            .Where(f => f.BusinessId == businessId)
            .OrderByDescending(f => f.UploadedAt)
            .ToListAsync();

        var counts = await db.StatementLines.AsNoTracking()
            .Where(l => l.BusinessId == businessId)
            .GroupBy(l => l.FileId)
            .Select(g => new { FileId = g.Key, Lines = g.Count(), Pending = g.Count(l => l.Status == StatementLineStatus.Pending) })
            .ToDictionaryAsync(x => x.FileId);

        return files.Select(f =>
        {
            counts.TryGetValue(f.Id, out var c);
            return new StatementFileResponse(f.Id, f.Source, f.FileName, f.PeriodFrom, f.PeriodTo, f.TotalOut, c?.Lines ?? 0, c?.Pending ?? 0, f.UploadedAt);
        }).ToList();
    }

    /// <summary>Removes a file and its lines, as long as none of its charges is part of an expense.</summary>
    public async Task DeleteFileAsync(Guid id)
    {
        var businessId = tenant.GetBusinessId();
        var file = await db.StatementFiles.FirstOrDefaultAsync(f => f.Id == id && f.BusinessId == businessId)
            ?? throw new NotFoundException("Statement not found");

        var lineIds = db.StatementLines.Where(l => l.FileId == id).Select(l => l.Id);
        if (await db.ExpenseStatementLines.AnyAsync(l => lineIds.Contains(l.StatementLineId))
            || await db.OwnerDraws.AnyAsync(d => d.StatementLineId != null && lineIds.Contains(d.StatementLineId.Value)))
            throw new BadRequestException("יש בקובץ חיובים שכבר מחוברים להוצאות, ולכן אי אפשר למחוק אותו");

        db.StatementFiles.Remove(file);
        await db.SaveChangesAsync();
    }

    // ── Lines ─────────────────────────────────────────────────────────────────

    public async Task<List<StatementLineResponse>> GetLinesAsync(string? month, StatementLineStatus? status)
    {
        var businessId = tenant.GetBusinessId();
        var query = db.StatementLines.AsNoTracking().Where(l => l.BusinessId == businessId);

        if (month is not null)
        {
            var (from, to) = Months.Range(month);
            query = query.Where(l => l.Date >= from && l.Date <= to);
        }
        if (status is { } s) query = query.Where(l => l.Status == s);

        var lines = await query.OrderByDescending(l => l.Date).ThenBy(l => l.Description).ToListAsync();
        var ids = lines.Select(l => l.Id).ToList();
        var links = await db.ExpenseStatementLines.AsNoTracking().Where(l => ids.Contains(l.StatementLineId))
            .Select(l => new { l.StatementLineId, l.ExpenseId }).ToListAsync();

        return lines.Select(l => new StatementLineResponse(
            l.Id, l.Source, l.Date, l.Amount, l.Description, l.Reference, l.Status,
            links.Where(x => x.StatementLineId == l.Id).Select(x => x.ExpenseId).ToList(),
            l.CoveredByFileId != null)).ToList();
    }

    // ── Keywords ──────────────────────────────────────────────────────────────

    public async Task<List<string>> GetKeywordsAsync()
    {
        var businessId = tenant.GetBusinessId();
        var keywords = await db.CardSettlementKeywords.AsNoTracking()
            .Where(k => k.BusinessId == businessId)
            .OrderBy(k => k.Keyword)
            .Select(k => k.Keyword)
            .ToListAsync();
        if (keywords.Count > 0) return keywords;

        // The first time, the usual card companies are her starting list.
        db.CardSettlementKeywords.AddRange(DefaultKeywords.Select(k => new CardSettlementKeyword
        {
            Id = Guid.NewGuid(), BusinessId = businessId, Keyword = k,
        }));
        await db.SaveChangesAsync();
        return DefaultKeywords.Order().ToList();
    }

    public async Task<List<string>> SaveKeywordsAsync(List<string> keywords)
    {
        var businessId = tenant.GetBusinessId();
        var clean = keywords.Select(k => k.Trim()).Where(k => k.Length > 0).Select(k => Truncate(k, 60))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (clean.Count == 0) throw new BadRequestException("צריכה להישאר לפחות מילה אחת");

        await using var tx = await db.Database.BeginTransactionAsync();
        await db.CardSettlementKeywords.Where(k => k.BusinessId == businessId).ExecuteDeleteAsync();
        db.CardSettlementKeywords.AddRange(clean.Select(k => new CardSettlementKeyword
        {
            Id = Guid.NewGuid(), BusinessId = businessId, Keyword = k,
        }));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return clean.Order().ToList();
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}
