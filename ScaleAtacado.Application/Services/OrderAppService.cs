using ScaleAtacado.Application.DTOs;
using ScaleAtacado.Application.Interfaces;
using ScaleAtacado.Domain.Entities;
using ScaleAtacado.Domain.Enums;
using ScaleAtacado.Shared.Common;

namespace ScaleAtacado.Application.Services;

public class OrderAppService
{
    private readonly IOrderRepository _orderRepository;
    private readonly ICustomerRepository _customerRepository;
    private readonly IPaymentMethodRepository _paymentMethodRepository;
    private readonly IProductRepository _productRepository;
    private readonly IPrintJobRepository _printJobRepository;
    private readonly AuditLogAppService _auditLog;

    public OrderAppService(
        IOrderRepository orderRepository,
        ICustomerRepository customerRepository,
        IPaymentMethodRepository paymentMethodRepository,
        IProductRepository productRepository,
        IPrintJobRepository printJobRepository,
        AuditLogAppService auditLog)
    {
        _orderRepository = orderRepository;
        _customerRepository = customerRepository;
        _paymentMethodRepository = paymentMethodRepository;
        _productRepository = productRepository;
        _printJobRepository = printJobRepository;
        _auditLog = auditLog;
    }

    public async Task<ApiResponse<OrderResponseDto>> CreateAsync(
        CreateOrderDto dto, Guid companyId, Guid userId, string userName)
    {
        var customer = await _customerRepository.GetByIdAsync(dto.CustomerId, companyId);
        if (customer == null || !customer.IsActive)
            return ApiResponse<OrderResponseDto>.Fail("Cliente não encontrado ou inativo.");

        if (dto.Payments == null || dto.Payments.Count == 0)
            return ApiResponse<OrderResponseDto>.Fail("Selecione ao menos uma forma de pagamento.");

        if (dto.IsInstallment && dto.Payments.Count > 1)
            return ApiResponse<OrderResponseDto>.Fail("Pedidos a prazo permitem apenas uma forma de pagamento.");

        var paymentMethods = new List<PaymentMethod>();
        foreach (var p in dto.Payments)
        {
            var pm = await _paymentMethodRepository.GetByIdAsync(p.PaymentMethodId, companyId);
            if (pm == null || !pm.IsActive)
                return ApiResponse<OrderResponseDto>.Fail("Forma de pagamento não encontrada ou inativa.");
            if (pm.IsInstallment != dto.IsInstallment)
                return ApiResponse<OrderResponseDto>.Fail(
                    $"A forma de pagamento '{pm.Name}' não é compatível com a modalidade selecionada.");
            paymentMethods.Add(pm);
        }

        var items = new List<OrderItem>();
        foreach (var itemDto in dto.Items)
        {
            var product = await _productRepository.GetProductByIdAsync(itemDto.ProductId, companyId);
            if (product == null || !product.IsActive)
                return ApiResponse<OrderResponseDto>.Fail($"Produto '{itemDto.ProductId}' não encontrado ou inativo.");

            items.Add(new OrderItem
            {
                Id          = Guid.NewGuid(),
                ProductId   = product.Id,
                ProductName = product.Name,
                ProductCode = product.Code,
                Quantity    = itemDto.Quantity,
                UnitPrice   = product.BaseSalePrice,
                TotalPrice  = product.BaseSalePrice * itemDto.Quantity
            });
        }

        var adjustmentsError = ValidateExtraCharge(dto.ExtraChargeAmount, dto.ExtraChargeDescription)
            ?? ValidateDiscountDescription(dto.DiscountDescription);
        if (adjustmentsError != null)
            return ApiResponse<OrderResponseDto>.Fail(adjustmentsError);

        var subtotal = items.Sum(i => i.TotalPrice);
        var surchargePercentage = paymentMethods.Count == 1
            ? paymentMethods[0].SurchargePercentage
            : 0m;
        var discount = Math.Max(0m, dto.DiscountAmount);
        var fixedFee = dto.IsInstallment && paymentMethods.Count == 1 ? paymentMethods[0].FixedFee : 0m;
        var extraCharge = dto.ExtraChargeAmount;
        var totalFinal = CalculateTotal(subtotal, surchargePercentage, discount, fixedFee, extraCharge);

        if (dto.Payments.Count > 1)
        {
            var sumAmounts = dto.Payments.Sum(p => p.Amount);
            if (Math.Abs(sumAmounts - totalFinal) > 0.01m)
                return ApiResponse<OrderResponseDto>.Fail(
                    $"A soma dos valores de pagamento (R$ {sumAmounts:N2}) não corresponde ao total do pedido (R$ {totalFinal:N2}).");
        }

        var orderNumber = await _orderRepository.GetNextOrderNumberAsync(companyId);

        var order = new Order
        {
            Id = Guid.NewGuid(),
            OrderNumber = orderNumber,
            CompanyId = companyId,
            CustomerId = dto.CustomerId,
            IsInstallment = dto.IsInstallment,
            SurchargePercentage = surchargePercentage,
            UserId = userId,
            OrderDate = DateTime.UtcNow,
            AmountTotal = subtotal,
            DiscountAmount = discount,
            DiscountDescription = NormalizeDiscountDescription(discount, dto.DiscountDescription),
            AmountWithSurchargeTotal = totalFinal,
            OrderStatus = OrderStatus.Pending,
            FinancialStatus = FinancialStatus.Open,
            IsLocked = false,
            FixedFeeAmount = fixedFee,
            Notes = string.IsNullOrWhiteSpace(dto.Notes) ? null : dto.Notes.Trim(),
            CashReceived = dto.CashReceived > 0 ? dto.CashReceived : null,
            ExtraChargeAmount = extraCharge,
            ExtraChargeDescription = extraCharge > 0 ? dto.ExtraChargeDescription!.Trim() : null
        };

        foreach (var item in items)
            item.OrderId = order.Id;
        order.Items = items;

        var amountsMap = dto.Payments.Count == 1
            ? new Dictionary<Guid, decimal> { { dto.Payments[0].PaymentMethodId, totalFinal } }
            : dto.Payments.ToDictionary(p => p.PaymentMethodId, p => p.Amount);

        order.PaymentMethods = paymentMethods.Select(pm => new OrderPaymentMethod
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            PaymentMethodId = pm.Id,
            Amount = amountsMap.GetValueOrDefault(pm.Id, totalFinal),
            PaymentMethod = pm
        }).ToList();

        await _orderRepository.AddAsync(order);
        await _orderRepository.SaveChangesAsync();

        var paymentNames = string.Join(" + ", paymentMethods.Select(m => m.Name));
        await _auditLog.RecordAsync(
            companyId, userId,
            operation: "CriarPedido",
            entityName: "Pedido",
            entityId: order.Id.ToString(),
            userName: userName,
            description: $"Pedido #{order.OrderNumber} criado para {customer.LegalName} — {paymentNames} — R$ {totalFinal:N2}"
        );

        return ApiResponse<OrderResponseDto>.Ok(ToDto(order, customer.LegalName, order.PaymentMethods));
    }

    public async Task<ApiResponse<OrderResponseDto>> GetByIdAsync(Guid id, Guid companyId)
    {
        var order = await _orderRepository.GetByIdAsync(id, companyId);
        if (order == null)
            return ApiResponse<OrderResponseDto>.Fail("Pedido não encontrado.");

        return ApiResponse<OrderResponseDto>.Ok(
            ToDto(order, order.Customer.LegalName, order.PaymentMethods));
    }

    public async Task<ApiResponse<PagedResult<OrderListItemDto>>> GetAllAsync(
        Guid companyId, int page, int pageSize,
        Guid? customerId, OrderStatus? orderStatus, FinancialStatus? financialStatus,
        DateTime? from, DateTime? to)
    {
        var (items, totalCount) = await _orderRepository.GetAllAsync(
            companyId, page, pageSize, customerId, orderStatus, financialStatus, from, to);

        var dtos = items.Select(o => new OrderListItemDto(
            o.Id, o.OrderNumber,
            o.Customer.LegalName,
            o.IsInstallment,
            string.Join(" + ", o.PaymentMethods.Select(opm => opm.PaymentMethod.Name)),
            o.OrderDate,
            o.AmountTotal,
            o.AmountWithSurchargeTotal,
            o.OrderStatus,
            o.FinancialStatus,
            o.IsLocked
        ));

        return ApiResponse<PagedResult<OrderListItemDto>>.Ok(
            new PagedResult<OrderListItemDto>(dtos, totalCount, page, pageSize));
    }

    public async Task<ApiResponse> FinalizeAsync(Guid id, Guid companyId, Guid userId, string userName)
    {
        var order = await _orderRepository.GetByIdAsync(id, companyId);
        if (order == null)
            return ApiResponse.Fail("Pedido não encontrado.");

        if (order.IsLocked)
            return ApiResponse.Fail("Pedido já está finalizado.");

        if (!order.Items.Any())
            return ApiResponse.Fail("Não é possível finalizar um pedido sem itens.");

        order.IsLocked = true;
        await _orderRepository.UpdateAsync(order);
        await _orderRepository.SaveChangesAsync();

        await _auditLog.RecordAsync(
            companyId, userId,
            operation: "FinalizarPedido",
            entityName: "Pedido",
            entityId: order.Id.ToString(),
            userName: userName,
            description: $"Pedido #{order.OrderNumber} finalizado"
        );

        return ApiResponse.Ok();
    }

    public async Task<ApiResponse<Guid>> CreatePrintJobAsync(Guid orderId, Guid companyId, Guid userId, string userName, int copies = 1)
    {
        var order = await _orderRepository.GetByIdAsync(orderId, companyId);
        if (order == null)
            return ApiResponse<Guid>.Fail("Pedido não encontrado.");

        var printJob = new Domain.Entities.PrintJobs
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            Status = Domain.Enums.PrintStatus.OnHoldem,
            TryCount = 0,
            Copies = copies < 1 ? 1 : copies,
            OrderVersion = order.Version,
            OnCreated = DateTime.UtcNow
        };

        order.LastPrintedVersion = order.Version;

        await _printJobRepository.AddAsync(printJob);
        await _orderRepository.SaveChangesAsync();

        await _auditLog.RecordAsync(
            companyId, userId,
            operation: "ImprimirPedido",
            entityName: "Pedido",
            entityId: order.Id.ToString(),
            userName: userName,
            description: $"Pedido #{order.OrderNumber} enviado para impressão"
        );

        return ApiResponse<Guid>.Ok(printJob.Id);
    }

    public async Task<ApiResponse> UnlockAsync(Guid id, Guid companyId, Guid userId, string userName)
    {
        var order = await _orderRepository.GetByIdAsync(id, companyId);
        if (order == null)
            return ApiResponse.Fail("Pedido não encontrado.");

        order.IsLocked = false;
        await _orderRepository.UpdateAsync(order);
        await _orderRepository.SaveChangesAsync();

        await _auditLog.RecordAsync(
            companyId, userId,
            operation: "DesbloquearPedido",
            entityName: "Pedido",
            entityId: order.Id.ToString(),
            userName: userName,
            description: $"Pedido #{order.OrderNumber} desbloqueado para correção"
        );

        return ApiResponse.Ok();
    }

    public async Task<ApiResponse> UpdateOrderStatusAsync(
        Guid id, OrderStatus status, Guid companyId, Guid userId, string userName)
    {
        if (status == OrderStatus.Baixado)
            return ApiResponse.Fail("Use a ação específica para baixar o pedido.");

        var order = await _orderRepository.GetByIdAsync(id, companyId);
        if (order == null)
            return ApiResponse.Fail("Pedido não encontrado.");

        var previousStatus = order.OrderStatus;
        order.OrderStatus = status;
        await _orderRepository.UpdateAsync(order);
        await _orderRepository.SaveChangesAsync();

        await _auditLog.RecordAsync(
            companyId, userId,
            operation: "AlterarStatusPedido",
            entityName: "Pedido",
            entityId: order.Id.ToString(),
            userName: userName,
            previousValue: previousStatus.ToString(),
            newValue: status.ToString(),
            description: $"Pedido #{order.OrderNumber}: {OrderStatusLabel(previousStatus)} → {OrderStatusLabel(status)}"
        );

        return ApiResponse.Ok();
    }

    public async Task<ApiResponse> BaixarPedidoAsync(
        Guid id, Guid companyId, Guid userId, string userName)
    {
        var order = await _orderRepository.GetByIdAsync(id, companyId);
        if (order == null)
            return ApiResponse.Fail("Pedido não encontrado.");

        var previousStatus = order.OrderStatus;
        order.OrderStatus = OrderStatus.Baixado;
        await _orderRepository.UpdateAsync(order);
        await _orderRepository.SaveChangesAsync();

        await _auditLog.RecordAsync(
            companyId, userId,
            operation: "BaixarPedido",
            entityName: "Pedido",
            entityId: order.Id.ToString(),
            userName: userName,
            previousValue: previousStatus.ToString(),
            newValue: OrderStatus.Baixado.ToString(),
            description: $"Pedido #{order.OrderNumber} baixado (conferência): {OrderStatusLabel(previousStatus)} → Baixado"
        );

        return ApiResponse.Ok();
    }

    public async Task<ApiResponse> UpdateFinancialStatusAsync(
        Guid id, FinancialStatus status, Guid companyId, Guid userId, string userName)
    {
        var order = await _orderRepository.GetByIdAsync(id, companyId);
        if (order == null)
            return ApiResponse.Fail("Pedido não encontrado.");

        var previousStatus = order.FinancialStatus;
        order.FinancialStatus = status;
        await _orderRepository.UpdateAsync(order);
        await _orderRepository.SaveChangesAsync();

        await _auditLog.RecordAsync(
            companyId, userId,
            operation: status == FinancialStatus.Cancelled ? "CancelarPedido" : "AlterarFinanceiro",
            entityName: "Pedido",
            entityId: order.Id.ToString(),
            userName: userName,
            previousValue: previousStatus.ToString(),
            newValue: status.ToString(),
            description: $"Pedido #{order.OrderNumber}: financeiro {FinancialLabel(previousStatus)} → {FinancialLabel(status)}"
        );

        return ApiResponse.Ok();
    }

    public async Task<ApiResponse> UpdatePaymentMethodAsync(
        Guid id, UpdateOrderPaymentMethodDto dto, Guid companyId, Guid userId, string userName)
    {
        var order = await _orderRepository.GetByIdAsync(id, companyId);
        if (order == null)
            return ApiResponse.Fail("Pedido não encontrado.");

        if (dto.Payments == null || dto.Payments.Count == 0)
            return ApiResponse.Fail("Selecione ao menos uma forma de pagamento.");

        if (dto.IsInstallment && dto.Payments.Count > 1)
            return ApiResponse.Fail("Pedidos a prazo permitem apenas uma forma de pagamento.");

        var newMethods = new List<PaymentMethod>();
        foreach (var p in dto.Payments)
        {
            var pm = await _paymentMethodRepository.GetByIdAsync(p.PaymentMethodId, companyId);
            if (pm == null || !pm.IsActive)
                return ApiResponse.Fail("Forma de pagamento não encontrada ou inativa.");
            if (pm.IsInstallment != dto.IsInstallment)
                return ApiResponse.Fail($"A forma de pagamento '{pm.Name}' não é compatível com a modalidade selecionada.");
            newMethods.Add(pm);
        }

        var newSurchargePercentage = newMethods.Count == 1 ? newMethods[0].SurchargePercentage : 0m;
        var newFixedFee = dto.IsInstallment && newMethods.Count == 1 ? newMethods[0].FixedFee : 0m;
        var newTotal = CalculateTotal(order.AmountTotal, newSurchargePercentage, order.DiscountAmount,
            newFixedFee, order.ExtraChargeAmount);

        if (dto.Payments.Count > 1)
        {
            var sumAmounts = dto.Payments.Sum(p => p.Amount);
            if (Math.Abs(sumAmounts - newTotal) > 0.01m)
                return ApiResponse.Fail(
                    $"A soma dos valores de pagamento (R$ {sumAmounts:N2}) não corresponde ao total do pedido (R$ {newTotal:N2}).");
        }

        var amountsMapUpd = dto.Payments.Count == 1
            ? new Dictionary<Guid, decimal> { { dto.Payments[0].PaymentMethodId, newTotal } }
            : dto.Payments.ToDictionary(p => p.PaymentMethodId, p => p.Amount);

        var previousNames = string.Join(" + ", order.PaymentMethods.Select(opm => opm.PaymentMethod?.Name ?? "?"));
        var newNames = string.Join(" + ", newMethods.Select(m => m.Name));

        order.IsInstallment = dto.IsInstallment;
        order.SurchargePercentage = newSurchargePercentage;
        order.FixedFeeAmount = newFixedFee;
        order.AmountWithSurchargeTotal = newTotal;

        var newPaymentMethods = newMethods.Select(pm => new OrderPaymentMethod
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            PaymentMethodId = pm.Id,
            Amount = amountsMapUpd.GetValueOrDefault(pm.Id, newTotal)
        }).ToList();

        await _orderRepository.ReplacePaymentMethodsAsync(order, newPaymentMethods);
        await _orderRepository.SaveChangesAsync();

        await _auditLog.RecordAsync(
            companyId, userId,
            operation: "AlterarPagamento",
            entityName: "Pedido",
            entityId: order.Id.ToString(),
            userName: userName,
            previousValue: previousNames,
            newValue: newNames,
            description: $"Pedido #{order.OrderNumber}: pagamento '{previousNames}' → '{newNames}'"
        );

        return ApiResponse.Ok();
    }

    public async Task<ApiResponse> UpdateDiscountAsync(
        Guid id, decimal discountAmount, string? discountDescription, Guid companyId, Guid userId, string userName)
    {
        var descriptionError = ValidateDiscountDescription(discountDescription);
        if (descriptionError != null)
            return ApiResponse.Fail(descriptionError);

        var order = await _orderRepository.GetByIdAsync(id, companyId);
        if (order == null)
            return ApiResponse.Fail("Pedido não encontrado.");

        var previousDiscount = order.DiscountAmount;
        var previousLabel = DiscountLabel(order.DiscountDescription);
        var discount = Math.Max(0m, discountAmount);
        order.DiscountAmount = discount;
        order.DiscountDescription = NormalizeDiscountDescription(discount, discountDescription);
        order.AmountWithSurchargeTotal = CalculateTotal(order.AmountTotal, order.SurchargePercentage,
            discount, order.FixedFeeAmount, order.ExtraChargeAmount);

        await _orderRepository.UpdateAsync(order);
        await _orderRepository.SaveChangesAsync();

        await _auditLog.RecordAsync(
            companyId, userId,
            operation: "AplicarDesconto",
            entityName: "Pedido",
            entityId: order.Id.ToString(),
            userName: userName,
            previousValue: $"{previousLabel} R$ {previousDiscount:N2}",
            newValue: $"{DiscountLabel(order.DiscountDescription)} R$ {discount:N2}",
            description: $"Pedido #{order.OrderNumber}: desconto {previousLabel} R$ {previousDiscount:N2} → {DiscountLabel(order.DiscountDescription)} R$ {discount:N2}"
        );

        return ApiResponse.Ok();
    }

    public async Task<ApiResponse> UpdateItemsAsync(
        Guid id, UpdateOrderItemsDto dto, Guid companyId, Guid userId, string userName)
    {
        var order = await _orderRepository.GetByIdAsync(id, companyId);
        if (order == null)
            return ApiResponse.Fail("Pedido não encontrado.");

        if (dto.Items == null || dto.Items.Count == 0)
            return ApiResponse.Fail("O pedido deve ter ao menos um item.");

        var newItems = new List<OrderItem>();
        foreach (var itemDto in dto.Items)
        {
            var product = await _productRepository.GetProductByIdAsync(itemDto.ProductId, companyId);
            if (product == null || !product.IsActive)
                return ApiResponse.Fail($"Produto '{itemDto.ProductId}' não encontrado ou inativo.");

            newItems.Add(new OrderItem
            {
                Id          = Guid.NewGuid(),
                OrderId     = order.Id,
                ProductId   = product.Id,
                ProductName = product.Name,
                ProductCode = product.Code,
                Quantity    = itemDto.Quantity,
                UnitPrice   = product.BaseSalePrice,
                TotalPrice  = product.BaseSalePrice * itemDto.Quantity
            });
        }

        var subtotal  = newItems.Sum(i => i.TotalPrice);
        var newTotal  = CalculateTotal(subtotal, order.SurchargePercentage, order.DiscountAmount,
            order.FixedFeeAmount, order.ExtraChargeAmount);

        order.AmountTotal = subtotal;
        order.AmountWithSurchargeTotal = newTotal;
        order.Version++;

        if (order.PaymentMethods.Count == 1)
            order.PaymentMethods.First().Amount = newTotal;

        await _orderRepository.ReplaceItemsAsync(order, newItems);
        await _orderRepository.SaveChangesAsync();

        await _auditLog.RecordAsync(
            companyId, userId,
            operation: "AlterarItens",
            entityName: "Pedido",
            entityId: order.Id.ToString(),
            userName: userName,
            description: $"Pedido #{order.OrderNumber}: itens alterados, novo total R$ {newTotal:N2}"
        );

        return ApiResponse.Ok();
    }

    public async Task<ApiResponse> UpdateExtraChargeAsync(
        Guid id, UpdateExtraChargeDto dto, Guid companyId, Guid userId, string userName)
    {
        var error = ValidateExtraCharge(dto.Amount, dto.Description);
        if (error != null)
            return ApiResponse.Fail(error);

        var order = await _orderRepository.GetByIdAsync(id, companyId);
        if (order == null)
            return ApiResponse.Fail("Pedido não encontrado.");

        var previous = FormatExtraCharge(order.ExtraChargeAmount, order.ExtraChargeDescription);

        order.ExtraChargeAmount = dto.Amount;
        order.ExtraChargeDescription = dto.Amount > 0 ? dto.Description!.Trim() : null;
        order.AmountWithSurchargeTotal = CalculateTotal(order.AmountTotal, order.SurchargePercentage,
            order.DiscountAmount, order.FixedFeeAmount, order.ExtraChargeAmount);

        if (order.PaymentMethods.Count == 1)
            order.PaymentMethods.First().Amount = order.AmountWithSurchargeTotal;

        await _orderRepository.UpdateAsync(order);
        await _orderRepository.SaveChangesAsync();

        var current = FormatExtraCharge(order.ExtraChargeAmount, order.ExtraChargeDescription);
        await _auditLog.RecordAsync(
            companyId, userId,
            operation: "AlterarAcrescimo",
            entityName: "Pedido",
            entityId: order.Id.ToString(),
            userName: userName,
            previousValue: previous,
            newValue: current,
            description: $"Pedido #{order.OrderNumber}: acréscimo {previous} → {current}"
        );

        return ApiResponse.Ok();
    }

    public async Task<ApiResponse> UpdateNotesAsync(Guid id, string? notes, Guid companyId)
    {
        var order = await _orderRepository.GetByIdAsync(id, companyId);
        if (order == null)
            return ApiResponse.Fail("Pedido não encontrado.");

        order.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        await _orderRepository.UpdateAsync(order);
        await _orderRepository.SaveChangesAsync();

        return ApiResponse.Ok();
    }

    private const int ExtraChargeDescriptionMaxLength = 100;
    private const int DiscountDescriptionMaxLength = 100;

    private static string? ValidateDiscountDescription(string? description)
        => description?.Trim().Length > DiscountDescriptionMaxLength
            ? $"A descrição do desconto deve ter no máximo {DiscountDescriptionMaxLength} caracteres."
            : null;

    private static string? NormalizeDiscountDescription(decimal discount, string? description)
        => discount > 0 && !string.IsNullOrWhiteSpace(description) ? description.Trim() : null;

    private static string DiscountLabel(string? description)
        => string.IsNullOrWhiteSpace(description) ? "Desconto" : description;

    private static decimal CalculateTotal(
        decimal subtotal, decimal surchargePercentage, decimal discount, decimal fixedFee, decimal extraCharge)
        => subtotal + subtotal * (surchargePercentage / 100m) - discount + fixedFee + extraCharge;

    private static string? ValidateExtraCharge(decimal amount, string? description)
    {
        if (amount < 0)
            return "O valor do acréscimo não pode ser negativo.";
        if (amount > 0 && string.IsNullOrWhiteSpace(description))
            return "Informe a descrição do acréscimo.";
        if (description?.Trim().Length > ExtraChargeDescriptionMaxLength)
            return $"A descrição do acréscimo deve ter no máximo {ExtraChargeDescriptionMaxLength} caracteres.";
        return null;
    }

    private static string FormatExtraCharge(decimal amount, string? description)
        => amount > 0 ? $"{description} R$ {amount:N2}" : "nenhum";

    internal static string OrderStatusLabel(OrderStatus s) => s switch
    {
        OrderStatus.Pending        => "Pendente",
        OrderStatus.OutForDelivery => "Saiu p/ Entrega",
        OrderStatus.Delivered      => "Entregue",
        OrderStatus.Cancelled      => "Cancelado",
        OrderStatus.Baixado        => "Baixado",
        _ => s.ToString()
    };

    private static string FinancialLabel(FinancialStatus s) => s switch
    {
        FinancialStatus.Open => "Em Aberto",
        FinancialStatus.Paid => "Pago",
        FinancialStatus.PartiallyPaid => "Parcialmente Pago",
        FinancialStatus.Cancelled => "Cancelado",
        _ => s.ToString()
    };

    private static OrderResponseDto ToDto(Order o, string customerName, IEnumerable<OrderPaymentMethod> opms) => new(
        o.Id, o.OrderNumber, o.CompanyId,
        o.CustomerId, customerName,
        o.IsInstallment,
        o.SurchargePercentage,
        opms.Select(opm => new OrderPaymentMethodDto(opm.PaymentMethodId, opm.PaymentMethod?.Name ?? string.Empty, opm.Amount)).ToList(),
        o.UserId, o.OrderDate,
        o.AmountTotal, o.DiscountAmount, o.AmountWithSurchargeTotal,
        o.OrderStatus, o.FinancialStatus, o.IsLocked,
        o.Items.Select(i => new OrderItemResponseDto(
            i.Id, i.ProductId,
            i.ProductName,
            i.ProductCode,
            i.Quantity, i.UnitPrice, i.TotalPrice
        )).ToList(),
        Version:             o.Version,
        LastPrintedVersion:  o.LastPrintedVersion,
        Notes:               o.Notes,
        FixedFeeAmount:      o.FixedFeeAmount,
        CashReceived:        o.CashReceived,
        ExtraChargeAmount:      o.ExtraChargeAmount,
        ExtraChargeDescription: o.ExtraChargeDescription,
        DiscountDescription:    o.DiscountDescription
    );
}
