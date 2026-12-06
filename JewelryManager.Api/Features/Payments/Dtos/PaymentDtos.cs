using System.ComponentModel.DataAnnotations;
using JewelryManager.Api.Data.Entities;

namespace JewelryManager.Api.Features.Payments.Dtos;

public record SavePaymentDto(
    DateOnly Date,
    [Range(0.01, 100_000_000)] decimal Amount,
    PaymentKind Kind,
    PaymentMethod Method,
    [MaxLength(300)] string? Note = null);

/// <summary>Body of POST /orders/{id}/payments/rest: whatever is still owed came in now.</summary>
public record PayRestDto(DateOnly Date, PaymentMethod Method);

public record PaymentResponse(
    Guid Id, Guid? OrderId, string OrderLabel, DateOnly Date, decimal Amount, PaymentKind Kind, PaymentMethod Method,
    string? Note, bool IsAutomatic);

/// <summary>What was sold on an order, and what was received for it so far.</summary>
public record OrderPaymentsResponse(
    Guid OrderId, decimal FinalAmount, decimal Received, decimal Refunded, decimal Balance, List<PaymentResponse> Payments);
