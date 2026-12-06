using JewelryManager.Api.Auth;
using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Categories.Dtos;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Categories;

public class CategoriesService(AppDbContext db, CurrentUserAccessor tenant)
{
    public async Task<List<CategoryResponse>> ListAsync()
    {
        var businessId = tenant.GetBusinessId();
        if (!await db.CostCategories.AnyAsync(c => c.BusinessId == businessId))
        {
            await CategoryDefaults.EnsureAsync(db, businessId);
            await db.SaveChangesAsync();
        }

        var counts = await db.Expenses.AsNoTracking()
            .Where(e => e.BusinessId == businessId && e.CategoryId != null)
            .GroupBy(e => e.CategoryId!.Value)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count);

        return (await db.CostCategories.AsNoTracking().Where(c => c.BusinessId == businessId).OrderBy(c => c.SortOrder).ToListAsync())
            .Select(c => new CategoryResponse(c.Id, c.Name, c.Bucket, c.IsVatPayment, c.SortOrder, counts.GetValueOrDefault(c.Id)))
            .ToList();
    }

    public async Task<CategoryResponse> CreateAsync(SaveCategoryDto dto)
    {
        var businessId = tenant.GetBusinessId();
        var name = Clean(dto.Name);
        await EnsureFreeAsync(name, null);
        if (dto.IsVatPayment) await ClearVatFlagAsync();

        var last = await db.CostCategories.Where(c => c.BusinessId == businessId).MaxAsync(c => (int?)c.SortOrder) ?? -1;
        var category = new CostCategory
        {
            Id = Guid.NewGuid(), BusinessId = businessId, Name = name, Bucket = dto.Bucket, IsVatPayment = dto.IsVatPayment, SortOrder = last + 1,
        };
        db.CostCategories.Add(category);
        await db.SaveChangesAsync();
        return (await ListAsync()).First(c => c.Id == category.Id);
    }

    public async Task<CategoryResponse> UpdateAsync(Guid id, SaveCategoryDto dto)
    {
        var category = await FindAsync(id);
        var name = Clean(dto.Name);
        await EnsureFreeAsync(name, id);
        if (dto.IsVatPayment && !category.IsVatPayment) await ClearVatFlagAsync();

        category.Name = name;
        category.Bucket = dto.Bucket;
        category.IsVatPayment = dto.IsVatPayment;
        await db.SaveChangesAsync();
        return (await ListAsync()).First(c => c.Id == id);
    }

    public async Task ReorderAsync(List<Guid> ids)
    {
        var businessId = tenant.GetBusinessId();
        var categories = await db.CostCategories.Where(c => c.BusinessId == businessId).ToListAsync();
        for (var i = 0; i < ids.Count; i++)
        {
            var category = categories.FirstOrDefault(c => c.Id == ids[i]);
            if (category is not null) category.SortOrder = i;
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Removes a category. Its expenses keep existing without a category (they show in the inbox list as such).</summary>
    public async Task DeleteAsync(Guid id)
    {
        var category = await FindAsync(id);
        db.CostCategories.Remove(category);
        await db.SaveChangesAsync();
    }

    private async Task ClearVatFlagAsync()
    {
        var businessId = tenant.GetBusinessId();
        await db.CostCategories.Where(c => c.BusinessId == businessId && c.IsVatPayment)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.IsVatPayment, false));
    }

    private async Task EnsureFreeAsync(string name, Guid? self)
    {
        var businessId = tenant.GetBusinessId();
        var taken = await db.CostCategories.AnyAsync(c => c.BusinessId == businessId && c.Name == name && c.Id != self);
        if (taken) throw new BadRequestException("כבר יש קטגוריה בשם הזה");
    }

    private async Task<CostCategory> FindAsync(Guid id)
    {
        var businessId = tenant.GetBusinessId();
        return await db.CostCategories.FirstOrDefaultAsync(c => c.Id == id && c.BusinessId == businessId)
            ?? throw new NotFoundException("Category not found");
    }

    private static string Clean(string name)
    {
        var text = (name ?? "").Trim();
        if (text.Length == 0) throw new BadRequestException("A category needs a name");
        return text.Length > 100 ? text[..100] : text;
    }
}
