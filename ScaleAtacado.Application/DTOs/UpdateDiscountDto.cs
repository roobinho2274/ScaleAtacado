namespace ScaleAtacado.Application.DTOs;

public record UpdateDiscountDto(decimal DiscountAmount, string? DiscountDescription = null);
