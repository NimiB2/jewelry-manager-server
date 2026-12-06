using System.ComponentModel.DataAnnotations;
using JewelryManager.Api.Data.Entities;

namespace JewelryManager.Api.Features.Categories.Dtos;

public record SaveCategoryDto([Required, MaxLength(100)] string Name, CostBucket Bucket, bool IsVatPayment = false);

public record ReorderCategoriesDto([Required] List<Guid> Ids);

public record CategoryResponse(Guid Id, string Name, CostBucket Bucket, bool IsVatPayment, int SortOrder, int ExpenseCount);
