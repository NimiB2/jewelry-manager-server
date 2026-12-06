using JewelryManager.Api.Features.Expenses.Dtos;
using JewelryManager.Api.Features.RecurringCharges.Dtos;
using Microsoft.AspNetCore.Mvc;

namespace JewelryManager.Api.Features.RecurringCharges;

[ApiController]
[Route("recurring")]
public class RecurringChargesController(RecurringChargesService service) : ControllerBase
{
    [HttpGet]
    public Task<List<RecurringChargeResponse>> List() => service.ListAsync();

    /// <param name="month">Like 2026-12.</param>
    [HttpGet("month/{month}")]
    public Task<List<OccurrenceResponse>> Month(string month) => service.MonthAsync(month);

    [HttpPost]
    public Task<RecurringChargeResponse> Create(SaveRecurringChargeDto dto) => service.CreateAsync(dto);

    [HttpPut("{id:guid}")]
    public Task<RecurringChargeResponse> Update(Guid id, SaveRecurringChargeDto dto) => service.UpdateAsync(id, dto);

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        await service.DeleteAsync(id);
        return NoContent();
    }

    [HttpPost("{id:guid}/paid")]
    public Task<IntakeResult> MarkPaid(Guid id, MarkPaidDto dto) => service.MarkPaidAsync(id, dto);
}
