using JewelryManager.Api.Auth;
using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Payments.Dtos;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Payments;

/// <summary>
/// What actually came in for each order: deposits, partial and full payments, and refunds. The order says
/// what was sold; payments say when the money arrived, which is what "how much can I draw" needs.
/// </summary>
public class OrderPaymentsService(AppDbContext db, CurrentUserAccessor tenant)
{
    public async Task<OrderPaymentsResponse> ForOrderAsync(Guid orderId)
    {
        var order = await FindOrderAsync(orderId);
        var payments = await db.OrderPayments.AsNoTracking()
            .Where(p => p.BusinessId == order.BusinessId && p.OrderId == orderId)
            .OrderBy(p => p.Date).ThenBy(p => p.CreatedAt).ToListAsync();
        return Summarize(order.Id, order.FinalAmount, payments);
    }

    public async Task<List<PaymentResponse>> ListAsync(DateOnly from, DateOnly to)
    {
        var businessId = tenant.GetBusinessId();
        return (await db.OrderPayments.AsNoTracking()
                .Where(p => p.BusinessId == businessId && p.Date >= from && p.Date <= to)
                .OrderByDescending(p => p.Date).ToListAsync())
            .Select(ToResponse).ToList();
    }

    public async Task<OrderPaymentsResponse> AddAsync(Guid orderId, SavePaymentDto dto)
    {
        var order = await FindOrderAsync(orderId);
        var current = await ForOrderAsync(orderId);
        if (dto.Kind == PaymentKind.Refund && dto.Amount > current.Received - current.Refunded + 0.01m)
            throw new BadRequestException("ההחזר גדול ממה שהתקבל על ההזמנה");

        db.OrderPayments.Add(new OrderPayment
        {
            Id = Guid.NewGuid(), BusinessId = order.BusinessId, OrderId = order.Id, OrderLabel = LabelOf(order),
            Date = dto.Date, Amount = Math.Round(dto.Amount, 2), Kind = dto.Kind, Method = dto.Method,
            Note = string.IsNullOrWhiteSpace(dto.Note) ? null : dto.Note.Trim(), CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return await ForOrderAsync(orderId);
    }

    /// <summary>One tap: the rest of the order was paid.</summary>
    public async Task<OrderPaymentsResponse> PayRestAsync(Guid orderId, PayRestDto dto)
    {
        var current = await ForOrderAsync(orderId);
        if (current.Balance <= 0) throw new BadRequestException("ההזמנה כבר שולמה במלואה");
        var kind = current.Payments.Any(p => p.Kind != PaymentKind.Refund) ? PaymentKind.Partial : PaymentKind.Full;
        return await AddAsync(orderId, new SavePaymentDto(dto.Date, current.Balance, kind, dto.Method));
    }

    public async Task DeleteAsync(Guid id)
    {
        var businessId = tenant.GetBusinessId();
        var payment = await db.OrderPayments.FirstOrDefaultAsync(p => p.Id == id && p.BusinessId == businessId)
            ?? throw new NotFoundException("Payment not found");
        db.OrderPayments.Remove(payment);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// A paid store order was received through the store: its full payment is recorded by itself, once.
    /// Not saved here (it is part of the order's own unit of work).
    /// </summary>
    public static void RecordStorePayment(AppDbContext db, Order order, bool alreadyPaid)
    {
        if (alreadyPaid || order.FinalAmount <= 0) return;
        db.OrderPayments.Add(new OrderPayment
        {
            Id = Guid.NewGuid(), BusinessId = order.BusinessId, OrderId = order.Id, OrderLabel = LabelOf(order),
            Date = order.Date, Amount = order.FinalAmount, Kind = PaymentKind.Full, Method = PaymentMethod.Store,
            IsAutomatic = true, CreatedAt = DateTime.UtcNow,
        });
    }

    public static string LabelOf(Order order) =>
        string.IsNullOrWhiteSpace(order.Customer) ? $"הזמנה {order.Number}" : $"הזמנה {order.Number} · {order.Customer}";

    public static decimal Net(IEnumerable<OrderPayment> payments) =>
        payments.Sum(p => p.Kind == PaymentKind.Refund ? -p.Amount : p.Amount);

    private static OrderPaymentsResponse Summarize(Guid orderId, decimal finalAmount, List<OrderPayment> payments)
    {
        var received = payments.Where(p => p.Kind != PaymentKind.Refund).Sum(p => p.Amount);
        var refunded = payments.Where(p => p.Kind == PaymentKind.Refund).Sum(p => p.Amount);
        return new OrderPaymentsResponse(orderId, finalAmount, received, refunded,
            Math.Max(0, Math.Round(finalAmount - (received - refunded), 2)), payments.Select(ToResponse).ToList());
    }

    private static PaymentResponse ToResponse(OrderPayment p) =>
        new(p.Id, p.OrderId, p.OrderLabel, p.Date, p.Amount, p.Kind, p.Method, p.Note, p.IsAutomatic);

    // A deleted order still shows its payments, so a refund can be recorded against it.
    private async Task<Order> FindOrderAsync(Guid id)
    {
        var businessId = tenant.GetBusinessId();
        return await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id && o.BusinessId == businessId)
            ?? throw new NotFoundException("Order not found");
    }
}
