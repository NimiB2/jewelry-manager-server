using JewelryManager.Api.Features.Suppliers.Dtos;
using Microsoft.AspNetCore.Mvc;

namespace JewelryManager.Api.Features.Suppliers;

[ApiController]
[Route("suppliers")]
public class SuppliersController(SuppliersService service) : ControllerBase
{
    [HttpGet]
    public Task<List<SupplierResponse>> List() => service.ListAsync();

    [HttpGet("similar")]
    public Task<List<List<SupplierResponse>>> Similar() => service.SimilarAsync();

    [HttpGet("{id:guid}")]
    public Task<SupplierResponse> Get(Guid id) => service.GetAsync(id);

    [HttpPost]
    public Task<SupplierResponse> Create(SaveSupplierDto dto) => service.CreateAsync(dto);

    [HttpPut("{id:guid}")]
    public Task<SupplierResponse> Update(Guid id, SaveSupplierDto dto) => service.UpdateAsync(id, dto);

    [HttpPost("{id:guid}/archive")]
    public async Task<IActionResult> Archive(Guid id, ArchiveSupplierDto dto)
    {
        await service.ArchiveAsync(id, dto.Archived);
        return NoContent();
    }

    [HttpPost("{id:guid}/confirm")]
    public async Task<IActionResult> Confirm(Guid id)
    {
        await service.ConfirmAsync(id);
        return NoContent();
    }

    [HttpPost("{id:guid}/aliases")]
    public Task<SupplierResponse> AddAlias(Guid id, AddAliasDto dto) => service.AddAliasAsync(id, dto.Text);

    [HttpPost("merge")]
    public Task<SupplierResponse> Merge(MergeSuppliersDto dto) => service.MergeAsync(dto);

    /// <summary>These suppliers are different ones: stop suggesting to merge them.</summary>
    [HttpPost("different")]
    public async Task<IActionResult> Different(MarkDifferentDto dto)
    {
        await service.MarkDifferentAsync(dto.Ids);
        return NoContent();
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        await service.DeleteAsync(id);
        return NoContent();
    }
}
