using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Onion.Domain.Finance;
using Onion.BussinesLogic.Services.Abstract;
using Onion.DataAccess.Repositories.Concrete;
using Onion.Common.Exceptions;
using Onion.Domain;

namespace Onion.BussinesLogic.Services.Concrete
{
    public class SaleService : ISaleService
    {
        private readonly IUnitOfWork _uow;
        private readonly ILogger<SaleService> _logger;
        private readonly Onion.BussinesLogic.Services.Abstract.IPaginationService _paginationService;
        private readonly Onion.BussinesLogic.Services.Abstract.IFiscalSequenceService? _fiscalSequenceService;
        private readonly Onion.Common.Services.ICurrentUserService? _currentUserService;

        public SaleService(IUnitOfWork uow, ILogger<SaleService> logger, Onion.BussinesLogic.Services.Abstract.IPaginationService paginationService, Onion.BussinesLogic.Services.Abstract.IFiscalSequenceService fiscalSequenceService, Onion.Common.Services.ICurrentUserService currentUserService)
        {
            _uow = uow;
            _logger = logger;
            _paginationService = paginationService;
            _fiscalSequenceService = fiscalSequenceService;
            _currentUserService = currentUserService;
        }

        public SaleService(IUnitOfWork uow, ILogger<SaleService> logger, Onion.BussinesLogic.Services.Abstract.IPaginationService paginationService)
        {
            _uow = uow;
            _logger = logger;
            _paginationService = paginationService;
        }

        public async Task<IEnumerable<Sale>> GetAllAsync()
        {
            var repo = _uow.Sales as DataAccess.Repositories.Abstract.ISaleRepository;
            if (repo != null)
            {
                return await repo.ListWithDetailsAsync();
            }
            return await _uow.Sales.ListAsync();
        }

        public async Task<IEnumerable<Sale>> GetFilteredAsync(SaleOriginChannel? originChannel, DateTime? startDate, DateTime? endDate, int? customerId, int pageNumber = 1, int pageSize = 10, CancellationToken cancellationToken = default)
        {
            var pn = Math.Max(1, pageNumber);
            var ps = Math.Clamp(pageSize, 1, 100);
            var query = _uow.Sales.Query()
                .Include(x => x.Details)
                .AsNoTracking();
            if (originChannel.HasValue) query = query.Where(x => x.OriginChannel == originChannel.Value);
            if (startDate.HasValue)
            {
                var fromUtc = startDate.Value.Kind == DateTimeKind.Utc
                    ? startDate.Value
                    : startDate.Value.TimeOfDay == TimeSpan.Zero
                        ? DateTime.SpecifyKind(startDate.Value.Date, DateTimeKind.Utc)
                        : startDate.Value.Kind == DateTimeKind.Local
                            ? startDate.Value.ToUniversalTime()
                            : DateTime.SpecifyKind(startDate.Value, DateTimeKind.Utc);
                query = query.Where(x => x.Date >= fromUtc);
            }
            if (endDate.HasValue)
            {
                // Include full Dominican Republic day (UTC-4 -> up to 04:00 UTC next day) when date-only is supplied
                var toExclusiveUtc = endDate.Value.TimeOfDay == TimeSpan.Zero
                    ? DateTime.SpecifyKind(endDate.Value.Date.AddDays(1).AddHours(4), DateTimeKind.Utc)
                    : endDate.Value.Kind == DateTimeKind.Local
                        ? endDate.Value.ToUniversalTime()
                        : DateTime.SpecifyKind(endDate.Value, DateTimeKind.Utc);
                query = query.Where(x => x.Date < toExclusiveUtc);
            }
            if (customerId.HasValue) query = query.Where(x => x.CustomerId == customerId.Value);
            return await query
                .OrderByDescending(x => x.Date)
                .ThenByDescending(x => x.Id)
                .Skip((pn - 1) * ps)
                .Take(ps)
                .ToListAsync(cancellationToken);
        }

        public async Task<Onion.Common.Models.Pagination.PagedList<Sale>> GetPagedAsync(int pageNumber, int pageSize)
        {
            var pn = Math.Max(1, pageNumber);
            var ps = Math.Clamp(pageSize, 1, 100);
            var repo = _uow.Sales as DataAccess.Repositories.Abstract.ISaleRepository;
            if (repo != null)
            {
                return await repo.GetPagedWithDetailsAsync(pn, ps);
            }
            return await _uow.Sales.GetPagedAsync(pn, ps);
        }

        public async Task<Sale?> GetByIdAsync(int id)
        {
            var repo = _uow.Sales as DataAccess.Repositories.Abstract.ISaleRepository;
            if (repo != null)
            {
                return await repo.GetByIdWithDetailsAsync(id);
            }
            return await _uow.Sales.GetByIdAsync(id);
        }

        public async Task<Sale> CreateAsync(Sale sale, IReadOnlyCollection<Payment>? payments = null)
        {
            if (sale == null) throw new ArgumentNullException(nameof(sale));
            if (_currentUserService is not null)
            {
                if (_currentUserService.CompanyId is not > 0)
                    throw new CustomException(new Onion.Common.Models.Error { Code = "COMPANY_REQUIRED", Message = "A valid company is required.", Language = "ES" });
                if (sale.CompanyId <= 0) sale.CompanyId = _currentUserService.CompanyId.Value;
                if (sale.CompanyId != _currentUserService.CompanyId)
                    throw new CustomException(new Onion.Common.Models.Error { Code = "FORBIDDEN", Message = "The sale belongs to another company.", Language = "ES" });
            }

            if (!string.IsNullOrWhiteSpace(sale.IdempotencyKey))
            {
                var normalizedKey = sale.IdempotencyKey.Trim();
                sale.IdempotencyKey = normalizedKey;
                var existing = (await _uow.Sales.FindAsync(s =>
                    s.CompanyId == sale.CompanyId &&
                    s.IdempotencyKey == normalizedKey &&
                    !s.IsDeleted))?.FirstOrDefault();
                if (existing != null)
                {
                    var fullExisting = await _uow.Sales.GetByIdWithDetailsAsync(existing.Id);
                    return fullExisting ?? existing;
                }
            }

            var paymentLines = payments?.Where(p => p is not null).ToList() ?? new List<Payment>();
            if (paymentLines.Count == 0 && sale.PaidAmount > 0)
            {
                paymentLines.Add(new Payment
                {
                    Amount = sale.PaidAmount,
                    PaymentMethod = sale.PaymentType == PaymentType.CREDIT ? PaymentMethod.OTHER : PaymentMethod.CASH
                });
            }

            if (sale.OriginChannel == SaleOriginChannel.CREDITO)
                sale.PaymentType = PaymentType.CREDIT;

            var isNonFiscalSale = sale.VoucherType == Onion.Domain.Invoices.VoucherType.NONE;

            if (_currentUserService?.UserId is > 0)
            {
                var currentUser = await _uow.Users.GetByIdUnscopedAsync(_currentUserService.UserId.Value);
                if (currentUser is not null && !currentUser.CanConfigureFiscalReceipt && !isNonFiscalSale)
                {
                    sale.VoucherType = Onion.Domain.Invoices.VoucherType.B02;
                    sale.FiscalRnc = null;
                    sale.FiscalBusinessName = null;
                }
            }

            if (sale.VoucherType == 0)
                sale.VoucherType = Onion.Domain.Invoices.VoucherType.B02;

            if (isNonFiscalSale)
            {
                sale.FiscalRnc = null;
            }

            if (!isNonFiscalSale && sale.VoucherType == Onion.Domain.Invoices.VoucherType.B01 && string.IsNullOrWhiteSpace(sale.FiscalRnc))
            {
                if (sale.CustomerId.HasValue && sale.CustomerId.Value > 0)
                {
                    var cust = await _uow.Customers.GetByIdAsync(sale.CustomerId.Value);
                    var resolvedRnc = !string.IsNullOrWhiteSpace(cust?.Rnc) ? cust!.Rnc : cust?.Identification;
                    if (!string.IsNullOrWhiteSpace(resolvedRnc))
                    {
                        sale.FiscalRnc = resolvedRnc.Trim();
                        if (string.IsNullOrWhiteSpace(sale.FiscalBusinessName))
                            sale.FiscalBusinessName = cust?.Name;
                    }
                }
                if (string.IsNullOrWhiteSpace(sale.FiscalRnc))
                    throw new CustomException(new Onion.Common.Models.Error { Code = "FISCAL_RNC_REQUIRED", Message = "Fiscal RNC is required for B01 invoices.", Language = "ES" });
            }

            // Normalize UTC dates for PostgreSQL timestamptz compatibility
            if (sale.Date == default)
                sale.Date = DateTime.UtcNow;
            else if (sale.Date.Kind == DateTimeKind.Unspecified)
                sale.Date = DateTime.SpecifyKind(sale.Date, DateTimeKind.Utc);
            else if (sale.Date.Kind == DateTimeKind.Local)
                sale.Date = sale.Date.ToUniversalTime();

            if (sale.DueDate.HasValue)
            {
                if (sale.DueDate.Value.Kind == DateTimeKind.Unspecified)
                    sale.DueDate = DateTime.SpecifyKind(sale.DueDate.Value, DateTimeKind.Utc);
                else if (sale.DueDate.Value.Kind == DateTimeKind.Local)
                    sale.DueDate = sale.DueDate.Value.ToUniversalTime();
            }

            var isCreditSale = sale.PaymentType == PaymentType.CREDIT || sale.OriginChannel == SaleOriginChannel.CREDITO;
            var isPosSale = sale.OriginChannel is SaleOriginChannel.POS_PRESENCIAL or SaleOriginChannel.MOBILE or SaleOriginChannel.MOBILE_POS;

            // Auto-resolve or validate CashSession and CashRegister (NEVER attach credit/CxC sales to a POS cash session)
            Onion.Domain.Finance.CashSession? session = null;
            var currentCashierId = _currentUserService?.UserId ?? 0;

            if (isCreditSale)
            {
                sale.CashSessionId = null;
                sale.CashRegisterId = null;
            }
            else
            {
                // 1. Try to fetch the requested CashSessionId if provided
                if (sale.CashSessionId.HasValue && sale.CashSessionId.Value > 0)
                {
                    var found = await _uow.CashSessions.GetByIdAsync(sale.CashSessionId.Value);
                    if (found != null && found.Status == CashSessionStatus.Open && (sale.CompanyId <= 0 || found.CompanyId == sale.CompanyId))
                    {
                        session = found;
                    }
                }

                // 2. If no open session found by CashSessionId, try by CashRegisterId (preferring current cashier, falling back to same-company open session)
                if (session == null && sale.CashRegisterId.HasValue && sale.CashRegisterId.Value > 0)
                {
                    var regSessions = (await _uow.CashSessions.FindAsync(s => s.CashRegisterId == sale.CashRegisterId.Value && s.Status == CashSessionStatus.Open && (sale.CompanyId <= 0 || s.CompanyId == sale.CompanyId))).ToList();
                    session = regSessions.FirstOrDefault(s => currentCashierId > 0 && s.CashierUserId == currentCashierId)
                        ?? regSessions.OrderByDescending(s => s.OpenedAt).FirstOrDefault();
                }

                // 3. Fallback: find ANY active open session belonging to this company (preferring current cashier)
                if (session == null)
                {
                    var companySessions = (await _uow.CashSessions.FindAsync(s => s.Status == CashSessionStatus.Open && (sale.CompanyId <= 0 || s.CompanyId == sale.CompanyId))).ToList();
                    session = companySessions.FirstOrDefault(s => currentCashierId > 0 && s.CashierUserId == currentCashierId)
                        ?? companySessions.OrderByDescending(s => s.OpenedAt).FirstOrDefault();
                }

                // 4. Auto-healing: If no open session exists, check if any CashRegister is marked OPEN and auto-create the session
                if (session == null)
                {
                    CashRegister? reg = null;
                    if (sale.CashRegisterId.HasValue && sale.CashRegisterId.Value > 0)
                    {
                        reg = await _uow.CashRegisters.GetByIdAsync(sale.CashRegisterId.Value);
                        if (reg != null && (reg.Status != CashRegisterStatus.OPEN || !reg.IsOpen || reg.IsDeleted || (sale.CompanyId > 0 && reg.CompanyId != sale.CompanyId)))
                            reg = null;
                    }

                    if (reg == null)
                    {
                        var openRegs = (await _uow.CashRegisters.FindAsync(r => (sale.CompanyId <= 0 || r.CompanyId == sale.CompanyId) && r.Status == CashRegisterStatus.OPEN && r.IsOpen && !r.IsDeleted)).ToList();
                        reg = openRegs.FirstOrDefault(r => currentCashierId > 0 && r.OpenedByUserId == currentCashierId)
                            ?? openRegs.OrderByDescending(r => r.OpenedAt).FirstOrDefault();
                    }

                    if (reg != null)
                    {
                        var resolvedCashierId = reg.OpenedByUserId is > 0 ? reg.OpenedByUserId.Value : currentCashierId;
                        if (resolvedCashierId <= 0)
                            throw new CustomException(new Onion.Common.Models.Error { Code = "CASHIER_REQUIRED", Message = "La caja abierta no tiene un cajero válido asignado.", Language = "ES" });
                        var newSession = new Onion.Domain.Finance.CashSession
                        {
                            CompanyId = reg.CompanyId,
                            CashRegisterId = reg.Id,
                            CashierUserId = resolvedCashierId,
                            OpeningAmount = reg.OpeningAmount,
                            OpenedAt = reg.OpenedAt
                        };
                        await _uow.CashSessions.AddAsync(newSession);
                        await _uow.SaveChangesAsync();
                        session = newSession;
                    }
                }

                // 5. Final assignment or validation
                if (session != null)
                {
                    sale.CashSessionId = session.Id;
                    sale.CashRegisterId = session.CashRegisterId;
                    if (sale.CompanyId <= 0 && session.CompanyId > 0)
                        sale.CompanyId = session.CompanyId;
                }
                else if (isPosSale)
                {
                    throw new CustomException(new Onion.Common.Models.Error
                    {
                        Code = "CASH_SESSION_REQUIRED",
                        Message = "No hay ninguna caja o turno abierto para registrar ventas. Por favor abra la caja antes de continuar.",
                        Language = "ES"
                    });
                }
            }

            if (sale.Details == null || sale.Details.Count == 0)
                throw new CustomException(new Onion.Common.Models.Error { Code = "NO_ITEMS", Message = "Sale must have at least one item", Language = "ES" });

            if (sale.CashRegisterId.HasValue)
            {
                var register = await _uow.CashRegisters.GetByIdAsync(sale.CashRegisterId.Value);
                if (register == null || register.Status != CashRegisterStatus.OPEN)
                    throw new CustomException(new Onion.Common.Models.Error { Code = "CASH_REGISTER_NOT_OPEN", Message = "The cash register must be open to record sales", Language = "ES" });
            }

            if (isPosSale)
            {
                foreach (var d in sale.Details)
                {
                    var p = await _uow.Products.GetByIdAsync(d.ProductId);
                    if (p != null)
                    {
                        var pType = p.ProductTypeId > 0 ? await _uow.ProductTypes.GetByIdAsync(p.ProductTypeId) : null;
                        var isServiceProduct = p.IsService
                            || p.ProductTypeId == 2
                            || string.Equals(pType?.Description?.Trim(), "Servicio", StringComparison.OrdinalIgnoreCase);

                        if (isServiceProduct)
                        {
                            throw new CustomException(new Onion.Common.Models.Error
                            {
                                Code = "SERVICE_NOT_ALLOWED_IN_POS",
                                Message = $"Los servicios no pueden cobrarse a través de la caja rápida ('{p.Description}'). Utilice el módulo de Facturación o Venta de Servicios.",
                                Language = "ES"
                            });
                        }
                    }
                }
            }

            // Basic business rules for a retail store (papelería):
            // - Total must be >= sum of details unit price * qty
            decimal grossTotal = 0m;
            decimal lineDiscountTotal = 0m;
            decimal lineTaxTotal = 0m;
            foreach (var d in sale.Details)
            {
                var product = await _uow.Products.GetByIdAsync(d.ProductId);
                if (product is null)
                    throw new CustomException(new Onion.Common.Models.Error { Code = "PRODUCT_NOT_FOUND", Message = $"Product {d.ProductId} was not found.", Language = "ES" });

                // The client cannot choose the sale price. Product.Price is the amount
                // charged to the customer; Product.Cost is only used for margin analysis.
                d.UnitPrice = product.Price;
                d.OriginalQuantity = d.Quantity;
                d.GrossMargin = decimal.Round((d.UnitPrice - product.Cost) * d.Quantity, 2);
                if (d.Quantity <= 0) throw new CustomException(new Onion.Common.Models.Error { Code = "INVALID_QTY", Message = "Quantity must be greater than zero", Language = "ES" });
                if (d.UnitPrice <= 0) throw new CustomException(new Onion.Common.Models.Error { Code = "INVALID_PRICE", Message = "UnitPrice must be greater than zero", Language = "ES" });
                var lineGross = decimal.Round(d.Quantity * d.UnitPrice, 2);
                if (d.Discount < 0 || d.Discount > lineGross)
                    throw new CustomException(new Onion.Common.Models.Error { Code = "INVALID_DISCOUNT", Message = "Line discount must be between zero and the line total.", Language = "ES" });
                if (d.Tax < 0)
                    throw new CustomException(new Onion.Common.Models.Error { Code = "INVALID_TAX", Message = "Line tax cannot be negative.", Language = "ES" });
                grossTotal += lineGross;
                lineDiscountTotal += d.Discount;
                lineTaxTotal += d.Tax;
            }

            if (sale.IsDelivery)
            {
                sale.DeliveryAddress = sale.DeliveryAddress?.Trim();
                if (string.IsNullOrWhiteSpace(sale.DeliveryAddress))
                    throw new CustomException(new Onion.Common.Models.Error { Code = "INVALID_DELIVERY_ADDRESS", Message = "La dirección de envío es obligatoria cuando la venta es a domicilio.", Language = "ES" });
                if (sale.DeliveryFee < 0)
                    throw new CustomException(new Onion.Common.Models.Error { Code = "INVALID_DELIVERY_FEE", Message = "El costo de envío no puede ser negativo.", Language = "ES" });
            }
            else
            {
                sale.DeliveryAddress = null;
                sale.DeliveryFee = 0m;
            }

            var deliveryFee = sale.IsDelivery ? decimal.Round(Math.Max(0m, sale.DeliveryFee), 2) : 0m;
            var effectiveDiscount = lineDiscountTotal > 0m
                ? decimal.Round(Math.Min(grossTotal, lineDiscountTotal), 2)
                : decimal.Round(Math.Clamp(sale.Discount, 0m, grossTotal), 2);
            var effectiveTax = lineTaxTotal > 0m
                ? decimal.Round(lineTaxTotal, 2)
                : decimal.Round(Math.Max(0m, sale.Tax), 2);
            var effectiveLegalTip = decimal.Round(Math.Max(0m, sale.LegalTip), 2);
            var effectiveTaxWithheld = decimal.Round(Math.Clamp(sale.TaxWithheld, 0m, grossTotal + effectiveTax), 2);

            var calcTotal = decimal.Round(
                Math.Max(0m, grossTotal - effectiveDiscount + effectiveTax + effectiveLegalTip - effectiveTaxWithheld + deliveryFee),
                2);

            sale.SubTotal = decimal.Round(grossTotal, 2);
            sale.Discount = effectiveDiscount;
            sale.Tax = effectiveTax;
            sale.LegalTip = effectiveLegalTip;
            sale.TaxWithheld = effectiveTaxWithheld;
            sale.DeliveryFee = deliveryFee;
            sale.Total = calcTotal;

            var paymentTotal = 0m;
            foreach (var payment in paymentLines)
            {
                if (payment.PaymentMethod == PaymentMethod.CASH && payment.Amount > sale.Total)
                {
                    if (!payment.AmountReceived.HasValue || payment.AmountReceived.Value <= 0)
                        payment.AmountReceived = payment.Amount;
                    if (paymentLines.Count == 1)
                        payment.Amount = sale.Total;
                }
                if (paymentLines.Count == 1 && (payment.Amount <= 0 || payment.Amount > sale.Total))
                    payment.Amount = sale.Total;
                if (payment.Amount <= 0)
                    throw new CustomException(new Onion.Common.Models.Error { Code = "INVALID_PAYMENT_AMOUNT", Message = "El monto del pago debe ser mayor a cero.", Language = "ES" });
                if (payment.PaymentMethod == PaymentMethod.CASH)
                {
                    if (!payment.AmountReceived.HasValue || payment.AmountReceived.Value <= 0m)
                    {
                        payment.AmountReceived = payment.Amount;
                        payment.ChangeAmount = 0m;
                    }
                    else if (payment.AmountReceived.Value < payment.Amount)
                    {
                        if (payment.Amount - payment.AmountReceived.Value <= 0.50m)
                        {
                            payment.AmountReceived = payment.Amount;
                            payment.ChangeAmount = 0m;
                        }
                        else
                        {
                            throw new CustomException(new Onion.Common.Models.Error { Code = "INSUFFICIENT_AMOUNT_RECEIVED", Message = "El efectivo recibido no puede ser menor al monto a pagar.", Language = "ES" });
                        }
                    }
                    else if (!payment.ChangeAmount.HasValue || payment.ChangeAmount.Value < 0m)
                    {
                        payment.ChangeAmount = decimal.Round(payment.AmountReceived.Value - payment.Amount, 2);
                    }
                }
                paymentTotal += payment.Amount;
            }

            if (paymentLines.Count > 0 && paymentTotal > sale.Total && sale.PaymentType != PaymentType.CREDIT)
            {
                if (paymentTotal - sale.Total <= 0.50m)
                {
                    var excess = paymentTotal - sale.Total;
                    paymentLines.Last().Amount -= excess;
                    paymentTotal = sale.Total;
                }
                else
                {
                    var cashLine = paymentLines.FirstOrDefault(p => p.PaymentMethod == PaymentMethod.CASH);
                    if (cashLine != null && paymentLines.Count == 1)
                    {
                        cashLine.AmountReceived ??= cashLine.Amount;
                        cashLine.Amount = sale.Total;
                        cashLine.ChangeAmount = cashLine.AmountReceived - cashLine.Amount;
                        paymentTotal = sale.Total;
                    }
                    else
                    {
                        throw new CustomException(new Onion.Common.Models.Error { Code = "PAYMENT_EXCEEDS_SALE", Message = "Payment total cannot exceed the sale total.", Language = "EN" });
                    }
                }
            }

            if (paymentLines.Count > 0)
                sale.PaidAmount = paymentTotal;

            // Set status based on paid amount
            if (sale.PaidAmount >= sale.Total)
                sale.Status = SaleStatus.PAID;
            else if (sale.PaidAmount > 0)
                sale.Status = SaleStatus.PARTIAL;
            else
                sale.Status = SaleStatus.PENDING;

            // Validate and deduct inventory before persisting the sale. Everything is committed atomically.
            var existingTransaction = _uow.CurrentTransaction;
            var ownsTransaction = existingTransaction is null;
            var tx = existingTransaction ?? await _uow.BeginTransactionAsync();
            try
            {
                var companySettingsList = await _uow.CompanySettingsRepo.FindAsync(cs => cs.CompanyId == sale.CompanyId);
                var companySettings = companySettingsList.FirstOrDefault();
                var allowNegativeStock = companySettings?.AllowNegativeStock ?? false;

                // 1. Resolve active default warehouse for company if any line is missing WarehouseId
                var companyWarehouses = await _uow.Warehouses.FindAsync(w => w.CompanyId == sale.CompanyId && w.Active && !w.IsDeleted);
                var fallbackWarehouse = companyWarehouses.FirstOrDefault();
                if (fallbackWarehouse == null)
                {
                    fallbackWarehouse = new Onion.Domain.Warehouses.Warehouse
                    {
                        Name = "Almacén Principal",
                        Code = "MAIN",
                        CompanyId = sale.CompanyId,
                        Active = true,
                        IsDeleted = false
                    };
                    await _uow.Warehouses.AddAsync(fallbackWarehouse);
                    await _uow.SaveChangesAsync();
                }

                foreach (var d in sale.Details)
                {
                    if (!d.WarehouseId.HasValue || d.WarehouseId.Value <= 0)
                    {
                        d.WarehouseId = fallbackWarehouse.Id;
                    }
                }

                var deductions = new List<(int productId, decimal quantity, int warehouseId, decimal balanceStock)>();
                foreach (var group in sale.Details
                    .GroupBy(d => (d.ProductId, WarehouseId: d.WarehouseId.Value))
                    .Select(g => (g.Key.ProductId, g.Key.WarehouseId, Quantity: g.Sum(d => d.Quantity))))
                {
                    var product = await _uow.Products.GetByIdAsync(group.ProductId)
                        ?? throw new CustomException(new Onion.Common.Models.Error
                        {
                            Code = "NOT_FOUND",
                            Message = $"Product {group.ProductId} was not found.",
                            Language = "EN"
                        });

                    var productType = product.ProductTypeId > 0 ? await _uow.ProductTypes.GetByIdAsync(product.ProductTypeId) : null;
                    var isService = product.IsService
                        || string.Equals(productType?.Description?.Trim(), "Servicio", StringComparison.OrdinalIgnoreCase)
                        || (product.Barcode?.StartsWith("SERV-", StringComparison.OrdinalIgnoreCase) ?? false)
                        || (product.Reference?.StartsWith("SERV-", StringComparison.OrdinalIgnoreCase) ?? false);

                    if (isService || product.InvoiceWithoutStock)
                        continue;

                    var warehouseId = group.WarehouseId;
                    var inventory = await _uow.Inventories.GetByProductAndWarehouseAsync(group.ProductId, warehouseId);

                    // Auto-seed / sync warehouse inventory when missing or lagging behind master catalog product.Stock
                    if (inventory == null && product.Stock > 0)
                    {
                        await _uow.Inventories.TryIncreaseStockAsync(group.ProductId, warehouseId, sale.CompanyId, product.Stock, "System Auto-Sync");
                        inventory = await _uow.Inventories.GetByProductAndWarehouseAsync(group.ProductId, warehouseId);
                    }
                    else if (inventory != null && inventory.Quantity < group.Quantity && product.Stock >= group.Quantity)
                    {
                        var syncDelta = product.Stock - inventory.Quantity;
                        if (syncDelta > 0)
                        {
                            await _uow.Inventories.TryIncreaseStockAsync(group.ProductId, warehouseId, sale.CompanyId, syncDelta, "System Catalog Sync");
                            inventory = await _uow.Inventories.GetByProductAndWarehouseAsync(group.ProductId, warehouseId);
                        }
                    }

                    var availableStock = inventory?.Quantity ?? product.Stock;

                    // Deduct warehouse inventory
                    var deductedWarehouse = await _uow.Inventories.TryReduceStockAsync(group.ProductId, warehouseId, group.Quantity, allowNegativeStock);
                    // Deduct master product stock atomically
                    var deductedProduct = await _uow.Products.TryReduceStockAsync(group.ProductId, group.Quantity, allowNegativeStock);

                    if (!deductedWarehouse || !deductedProduct)
                    {
                        // Rollback partial deduction if one succeeded and the other failed
                        if (deductedWarehouse && !deductedProduct)
                        {
                            await _uow.Inventories.TryIncreaseStockAsync(group.ProductId, warehouseId, sale.CompanyId, group.Quantity, "System Rollback");
                        }
                        else if (!deductedWarehouse && deductedProduct)
                        {
                            await _uow.Products.TryIncreaseStockAsync(group.ProductId, group.Quantity);
                        }

                        var currentStock = (await _uow.Inventories.GetByProductAndWarehouseAsync(group.ProductId, warehouseId))?.Quantity ?? 0m;

                        throw new CustomException(new Onion.Common.Models.Error
                        {
                            Code = "PRODUCT_OUT_OF_STOCK",
                            Message = $"El producto '{product.Description}' (ID: {product.Id}) no cuenta con disponibilidad en inventario. Stock actual en almacén: {currentStock}, solicitado: {group.Quantity}.",
                            Language = "ES",
                            ProductId = product.Id,
                            AvailableStock = currentStock,
                            RequestedQuantity = group.Quantity,
                            Details = new List<Onion.Common.Models.ValidationError>
                            {
                                new() { Field = "productId", Message = product.Id.ToString() },
                                new() { Field = "availableStock", Message = currentStock.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                                new() { Field = "requestedQuantity", Message = group.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture) }
                            }
                        });
                    }

                    var balanceStock = (await _uow.Inventories.GetByProductAndWarehouseAsync(group.ProductId, warehouseId))?.Quantity ?? Math.Max(0m, availableStock - group.Quantity);
                    deductions.Add((group.ProductId, group.Quantity, warehouseId, balanceStock));
                }

                if (!isCreditSale && (!sale.CashSessionId.HasValue || !sale.CashRegisterId.HasValue))
                {
                    var openSession = (await _uow.CashSessions.FindAsync(s => s.CompanyId == sale.CompanyId && s.Status == Onion.Domain.Finance.CashSessionStatus.Open))
                        .OrderByDescending(s => s.OpenedAt).FirstOrDefault();
                    if (openSession != null)
                    {
                        sale.CashSessionId ??= openSession.Id;
                        sale.CashRegisterId ??= openSession.CashRegisterId;
                    }
                }

                await _uow.Sales.AddAsync(sale);
                await _uow.SaveChangesAsync();

                foreach (var payment in paymentLines)
                {
                    payment.SaleId = sale.Id;
                    payment.CompanyId = sale.CompanyId;
                    payment.CashSessionId = sale.CashSessionId;
                    await _uow.Payments.AddAsync(payment);

                    if (payment.PaymentMethod == PaymentMethod.CASH && sale.CashSessionId.HasValue)
                    {
                        await _uow.CashMovements.AddAsync(new CashMovement
                        {
                            CashRegisterId = sale.CashRegisterId ?? 0,
                            Amount = payment.Amount,
                            Description = $"Venta #{sale.Id}",
                            CompanyId = sale.CompanyId,
                            CashSessionId = sale.CashSessionId,
                            Type = Onion.Domain.Finance.CashMovementType.Sale,
                            Reason = $"Venta #{sale.Id}"
                        });
                    }
                }

                if (sale.PaymentType == PaymentType.CREDIT || sale.PaidAmount < sale.Total)
                {
                    if (!sale.CustomerId.HasValue || sale.CustomerId.Value <= 0)
                    {
                        var defaultCust = (await _uow.Customers.FindAsync(c => c.CompanyId == sale.CompanyId && c.Active && !c.IsDeleted)).FirstOrDefault();
                        if (defaultCust == null)
                        {
                            defaultCust = new Customer
                            {
                                Name = "Cliente General",
                                CompanyId = sale.CompanyId,
                                Active = true,
                                IsDeleted = false
                            };
                            await _uow.Customers.AddAsync(defaultCust);
                            await _uow.SaveChangesAsync();
                        }
                        sale.CustomerId = defaultCust.Id;
                    }

                    var existingAr = await _uow.AccountReceivables.FindAsync(a => a.SaleId == sale.Id && a.CompanyId == sale.CompanyId && a.Active && !a.IsDeleted);
                    if (!existingAr.Any())
                    {
                        await _uow.AccountReceivables.AddAsync(new AccountReceivable
                        {
                            CompanyId = sale.CompanyId,
                            CustomerId = sale.CustomerId,
                            SaleId = sale.Id,
                            TotalAmount = sale.Total,
                            PaidAmount = sale.PaidAmount,
                            DueDate = sale.DueDate ?? sale.Date.AddDays(30),
                            Status = sale.PaidAmount >= sale.Total ? ReceivableStatus.Paid : ReceivableStatus.Open
                        });
                    }
                }

                if (isNonFiscalSale)
                {
                    sale.InvoiceFolio = $"NV-{sale.Id:D6}";
                    sale.FiscalStatus = "NonFiscal";
                    sale.FiscalMessage = "Venta directa registrada sin comprobante fiscal (Sin e-CF).";
                }
                else
                {
                    string? ncf = null;
                    if (_fiscalSequenceService is not null)
                    {
                        try
                        {
                            ncf = await _fiscalSequenceService.NextFiscalNumberAsync(sale.CompanyId, sale.VoucherType);
                        }
                        catch (FiscalSequenceExhaustedException ex)
                        {
                            _logger.LogWarning(ex,
                                "Fiscal sequence {VoucherType} is unavailable for company {CompanyId}. The sale will be created without an NCF until a sequence is configured.",
                                sale.VoucherType, sale.CompanyId);
                        }
                        catch (FiscalSequenceExpiredException ex)
                        {
                            _logger.LogWarning(ex,
                                "Fiscal sequence {VoucherType} is expired for company {CompanyId}. The sale will be created without an NCF until a sequence is configured.",
                                sale.VoucherType, sale.CompanyId);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Fiscal sequence {VoucherType} generation failed for company {CompanyId}. Continuing without NCF.", sale.VoucherType, sale.CompanyId);
                        }
                    }

                    sale.InvoiceFolio = ncf ?? string.Empty;
                    sale.FiscalStatus = "Processing";
                    sale.FiscalMessage = "Documento fiscal en cola de firma y transmisión.";
                    var fiscalDocument = Onion.Domain.Invoices.FiscalDocument.ForSale(sale.CompanyId, sale.Id, ncf);
                    await _uow.FiscalDocuments.AddAsync(fiscalDocument);
                }

                int performedBy = 0;
                if (!string.IsNullOrWhiteSpace(sale.CreateBy) && int.TryParse(sale.CreateBy, out var parsed))
                    performedBy = parsed;

                foreach (var deduction in deductions)
                {
                    await _uow.InventoryMovements.AddAsync(new Onion.Domain.Inventory.InventoryMovement
                    {
                        CompanyId = sale.CompanyId,
                        Type = Onion.Domain.Inventory.MovementType.Sale,
                        ProductId = deduction.productId,
                        Quantity = deduction.quantity,
                        WarehouseId = deduction.warehouseId,
                        BalanceStock = deduction.balanceStock,
                        PerformedByUserId = performedBy,
                        Reference = !string.IsNullOrEmpty(sale.InvoiceFolio) ? sale.InvoiceFolio : $"Venta #{sale.Id}",
                        Comment = $"Deducción de venta #{sale.Id} - Almacén {deduction.warehouseId}"
                    });

                    await _uow.Movements.AddAsync(new Onion.Domain.Warehouses.Movement
                    {
                        CompanyId = sale.CompanyId,
                        Type = Onion.Domain.Warehouses.MovementType.Outbound,
                        ProductId = deduction.productId,
                        FromWarehouseId = deduction.warehouseId,
                        Quantity = deduction.quantity,
                        MovementNumber = !string.IsNullOrEmpty(sale.InvoiceFolio) ? sale.InvoiceFolio : $"VTA-{sale.Id}",
                        CreatedBy = !string.IsNullOrWhiteSpace(sale.CreateBy) ? sale.CreateBy : "system"
                    });
                }

                await _uow.SaveChangesAsync();
                if (ownsTransaction)
                    await tx.CommitAsync();
                if (ownsTransaction)
                    await tx.DisposeAsync();
                return sale;
            }
            catch
            {
                if (ownsTransaction)
                {
                    await tx.RollbackAsync();
                    await tx.DisposeAsync();
                }
                throw;
            }
        }

        public async Task UpdateAsync(Sale sale)
        {
            if (sale == null) throw new ArgumentNullException(nameof(sale));
            var existing = await _uow.Sales.GetByIdAsync(sale.Id) ?? throw new CustomException(new Onion.Common.Models.Error { Code = "NOT_FOUND", Message = "Sale not found", Language = "ES" });

            existing.CustomerId = sale.CustomerId;
            existing.Total = sale.Total;
            existing.PaidAmount = sale.PaidAmount;
            existing.Status = sale.Status;
            existing.DueDate = sale.DueDate;

            _uow.Sales.Update(existing);
            await _uow.SaveChangesAsync();
        }

        public async Task<Sale> FiscalizeAsync(
            int saleId,
            Onion.Domain.Invoices.VoucherType voucherType,
            string? fiscalRnc = null,
            string? fiscalBusinessName = null)
        {
            var sale = await _uow.Sales.GetByIdWithDetailsAsync(saleId)
                ?? throw new CustomException(new Onion.Common.Models.Error { Code = "NOT_FOUND", Message = "Venta no encontrada.", Language = "ES" });

            if (_currentUserService?.CompanyId is > 0 && sale.CompanyId != _currentUserService.CompanyId.Value)
                throw new CustomException(new Onion.Common.Models.Error { Code = "FORBIDDEN", Message = "La venta pertenece a otra empresa.", Language = "ES" });

            if (sale.IsDeleted || sale.Status == SaleStatus.CANCELLED || sale.Status == SaleStatus.CREDITED)
                throw new CustomException(new Onion.Common.Models.Error { Code = "SALE_NOT_FISCALIZABLE", Message = "No se puede fiscalizar una venta anulada o acreditada.", Language = "ES" });

            if (sale.VoucherType != Onion.Domain.Invoices.VoucherType.NONE &&
                !string.IsNullOrWhiteSpace(sale.InvoiceFolio) &&
                !sale.InvoiceFolio.StartsWith("NV-", StringComparison.OrdinalIgnoreCase))
            {
                throw new CustomException(new Onion.Common.Models.Error { Code = "ALREADY_FISCAL", Message = $"Esta factura ya cuenta con comprobante fiscal ({sale.InvoiceFolio}).", Language = "ES" });
            }

            if (voucherType == 0 || voucherType == Onion.Domain.Invoices.VoucherType.NONE)
                voucherType = Onion.Domain.Invoices.VoucherType.B02;

            var resolvedRnc = fiscalRnc?.Trim();
            var resolvedBusinessName = fiscalBusinessName?.Trim();
            if (string.IsNullOrWhiteSpace(resolvedRnc) && sale.CustomerId.HasValue && sale.CustomerId.Value > 0)
            {
                var cust = await _uow.Customers.GetByIdAsync(sale.CustomerId.Value);
                if (cust is not null)
                {
                    resolvedRnc = !string.IsNullOrWhiteSpace(cust.Rnc) ? cust.Rnc.Trim() : cust.Identification?.Trim();
                    if (string.IsNullOrWhiteSpace(resolvedBusinessName))
                        resolvedBusinessName = cust.Name;
                }
            }

            if ((voucherType == Onion.Domain.Invoices.VoucherType.B01 || voucherType == Onion.Domain.Invoices.VoucherType.E31) &&
                string.IsNullOrWhiteSpace(resolvedRnc))
            {
                throw new CustomException(new Onion.Common.Models.Error { Code = "FISCAL_RNC_REQUIRED", Message = "El RNC o Cédula es obligatorio para emitir comprobante de Crédito Fiscal (B01 / E31).", Language = "ES" });
            }

            string? ncf = null;
            if (_fiscalSequenceService is not null)
            {
                try
                {
                    ncf = await _fiscalSequenceService.NextFiscalNumberAsync(sale.CompanyId, voucherType);
                }
                catch (FiscalSequenceExhaustedException ex)
                {
                    _logger.LogWarning(ex, "Fiscal sequence {VoucherType} exhausted while fiscalizing sale {SaleId}.", voucherType, sale.Id);
                }
                catch (FiscalSequenceExpiredException ex)
                {
                    _logger.LogWarning(ex, "Fiscal sequence {VoucherType} expired while fiscalizing sale {SaleId}.", voucherType, sale.Id);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Fiscal sequence {VoucherType} failed while fiscalizing sale {SaleId}.", voucherType, sale.Id);
                }
            }

            sale.VoucherType = voucherType;
            sale.FiscalRnc = resolvedRnc;
            if (!string.IsNullOrWhiteSpace(resolvedBusinessName))
                sale.FiscalBusinessName = resolvedBusinessName;
            sale.InvoiceFolio = !string.IsNullOrWhiteSpace(ncf) ? ncf : $"FAC-{sale.Id:D6}";
            sale.FiscalStatus = "Processing";
            sale.FiscalMessage = "Documento fiscal en cola de firma y transmisión.";

            var existingDoc = (await _uow.FiscalDocuments.FindAsync(d => d.CompanyId == sale.CompanyId && d.SaleId == sale.Id && !d.IsDeleted)).FirstOrDefault();
            if (existingDoc is null)
            {
                await _uow.FiscalDocuments.AddAsync(Onion.Domain.Invoices.FiscalDocument.ForSale(sale.CompanyId, sale.Id, ncf));
            }

            _uow.Sales.Update(sale);
            await _uow.SaveChangesAsync();
            return sale;
        }

        public async Task DeleteAsync(int id)
        {
            var existing = await _uow.Sales.GetByIdAsync(id) ?? throw new CustomException(new Onion.Common.Models.Error { Code = "NOT_FOUND", Message = "Sale not found", Language = "ES" });
            _uow.Sales.Remove(existing);
            await _uow.SaveChangesAsync();
        }

        public async Task CancelAsync(int saleId, string reason)
        {
            var sale = await GetByIdAsync(saleId) ?? throw new CustomException(new Onion.Common.Models.Error { Code = "NOT_FOUND", Message = "Sale not found", Language = "ES" });
            if (sale.Status == SaleStatus.CANCELLED)
            {
                return;
            }

            if (sale.Status == SaleStatus.PAID || sale.Status == SaleStatus.PARTIAL || sale.Status == SaleStatus.PENDING)
            {
                await using var transaction = await _uow.BeginTransactionAsync();
                try
                {
                    // Reverse stock for each sale detail
                    if (sale.Details != null)
                    {
                        var companyWarehouses = await _uow.Warehouses.FindAsync(w => w.CompanyId == sale.CompanyId && w.Active && !w.IsDeleted);
                        var defaultWarehouseId = companyWarehouses.FirstOrDefault()?.Id ?? 1;

                        foreach (var d in sale.Details)
                        {
                            var warehouseId = d.WarehouseId.HasValue && d.WarehouseId.Value > 0 ? d.WarehouseId.Value : defaultWarehouseId;

                            await _uow.Inventories.TryIncreaseStockAsync(d.ProductId, warehouseId, sale.CompanyId, d.Quantity, "Sale Cancellation");
                            await _uow.Products.TryIncreaseStockAsync(d.ProductId, d.Quantity);

                            var inv = await _uow.Inventories.GetByProductAndWarehouseAsync(d.ProductId, warehouseId);
                            var balanceStock = inv?.Quantity ?? 0m;

                            var mv = new Onion.Domain.Inventory.InventoryMovement
                            {
                                CompanyId = sale.CompanyId,
                                Type = Onion.Domain.Inventory.MovementType.In,
                                ProductId = d.ProductId,
                                Quantity = d.Quantity,
                                WarehouseId = warehouseId,
                                BalanceStock = balanceStock,
                                PerformedByUserId = 0,
                                Reference = !string.IsNullOrEmpty(sale.InvoiceFolio) ? sale.InvoiceFolio : sale.Id.ToString(),
                                Comment = $"Sale cancelled: {reason}"
                            };
                            await _uow.InventoryMovements.AddAsync(mv);
                        }
                    }

                    // Adjust cash register / cash session balance
                    if (sale.CashSessionId.HasValue || sale.CashRegisterId.HasValue)
                    {
                        if (sale.PaymentType != PaymentType.CREDIT && sale.Total > 0m)
                        {
                            var cm = new CashMovement
                            {
                                CashRegisterId = sale.CashRegisterId ?? 0,
                                Amount = -sale.Total,
                                Description = $"Anulación de Venta #{sale.Id}: {reason}",
                                CompanyId = sale.CompanyId,
                                CashSessionId = sale.CashSessionId,
                                Type = Onion.Domain.Finance.CashMovementType.Refund,
                                Reason = $"Anulación de Venta #{sale.Id}: {reason}"
                            };
                            await _uow.CashMovements.AddAsync(cm);
                        }
                    }

                    sale.Status = SaleStatus.CANCELLED;
                    sale.CancellationReason = reason;
                    sale.CancelledAt = DateTime.UtcNow;
                    _uow.Sales.Update(sale);
                    await _uow.SaveChangesAsync();
                    await transaction.CommitAsync();
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }
            }
            else
            {
                throw new CustomException(new Onion.Common.Models.Error { Code = "INVALID_OPERATION", Message = "Sale cannot be cancelled", Language = "ES" });
            }
        }


        public async Task AddPaymentAsync(int saleId, Payment payment, string? method = null, int? cashRegisterId = null)
        {
            var sale = await _uow.Sales.GetByIdAsync(saleId);
            if (sale == null)
            {
                throw new CustomException(new Onion.Common.Models.Error { Code = "NOT_FOUND", Message = "Sale not found", Language = "ES" });
            }
            if (payment.Amount <= 0)
                throw new CustomException(new Onion.Common.Models.Error { Code = "INVALID_AMOUNT", Message = "Payment amount must be greater than zero", Language = "EN" });

            await using var transaction = await _uow.BeginTransactionAsync();
            try
            {
                payment.SaleId = saleId;
                payment.CompanyId = sale.CompanyId;
                payment.CashSessionId ??= sale.CashSessionId;
                payment.PaymentMethod = !string.IsNullOrWhiteSpace(method) && System.Enum.TryParse<PaymentMethod>(method, true, out var pm)
                    ? pm
                    : PaymentMethod.OTHER;

                await _uow.Payments.AddAsync(payment);
                var existingPayments = await _uow.Payments.Query()
                    .Where(p => p.SaleId == saleId && p.Active && !p.IsDeleted)
                    .SumAsync(p => p.Amount);
                sale.PaidAmount = Math.Min(sale.Total, existingPayments);
                if (sale.PaidAmount >= sale.Total) sale.Status = SaleStatus.PAID;
                else if (sale.PaidAmount > 0) sale.Status = SaleStatus.PARTIAL;

                _uow.Sales.Update(sale);
                await _uow.SaveChangesAsync();

                if (cashRegisterId.HasValue && payment.PaymentMethod == PaymentMethod.CASH && payment.Amount > 0)
                {
                    await _uow.CashMovements.AddAsync(new CashMovement
                    {
                        CashRegisterId = cashRegisterId.Value,
                        Amount = payment.Amount,
                        Description = $"Payment for sale {saleId}",
                        CompanyId = sale.CompanyId,
                        CashSessionId = payment.CashSessionId,
                        Type = CashMovementType.Sale,
                        Reason = "Sale payment",
                        CreateBy = payment.CreateBy
                    });
                    await _uow.SaveChangesAsync();
                }

                await transaction.CommitAsync();
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        }
    }
}
