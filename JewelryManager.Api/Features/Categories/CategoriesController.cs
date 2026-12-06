using JewelryManager.Api.Features.Categories.Dtos;
using Microsoft.AspNetCore.Mvc;

namespace JewelryManager.Api.Features.Categories;

[ApiController]
[Route("categories")]
public class CategoriesController(CategoriesService service) : ControllerBase
{
    [HttpGet]
    public Task<List<CategoryResponse>> List() => service.ListAsync();

    [HttpPost]
    public Task<CategoryResponse> Create(SaveCategoryDto dto) => service.CreateAsync(dto);

    [HttpPut("{id:guid}")]
    public Task<CategoryResponse> Update(Guid id, SaveCategoryDto dto) => service.UpdateAsync(id, dto);

    [HttpPut("order")]
    public async Task<IActionResult> Reorder(ReorderCategoriesDto dto)
    {
        await service.ReorderAsync(dto.Ids);
        return NoContent();
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        await service.DeleteAsync(id);
        return NoContent();
    }
}
