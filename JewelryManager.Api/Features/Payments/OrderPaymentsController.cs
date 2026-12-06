using JewelryManager.Api.Features.Payments.Dtos;
using Microsoft.AspNetCore.Mvc;

namespace JewelryManager.Api.Features.Payments;

[ApiController]
public class OrderPaymentsController(OrderPaymentsService service) : ControllerBase
{
    [HttpGet("orders/{orderId:guid}/payments")]
    public Task<OrderPaymentsResponse> ForOrder(Guid orderId) => service.ForOrderAsync(orderId);

    [HttpPost("orders/{orderId:guid}/payments")]
    public Task<OrderPaymentsResponse> Add(Guid orderId, SavePaymentDto dto) => service.AddAsync(orderId, dto);

    [HttpPost("orders/{orderId:guid}/payments/rest")]
    public Task<OrderPaymentsResponse> PayRest(Guid orderId, PayRestDto dto) => service.PayRestAsync(orderId, dto);

    [HttpGet("payments")]
    public Task<List<PaymentResponse>> List(DateOnly from, DateOnly to) => service.ListAsync(from, to);

    [HttpDelete("payments/{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        await service.DeleteAsync(id);
        return NoContent();
    }
}
