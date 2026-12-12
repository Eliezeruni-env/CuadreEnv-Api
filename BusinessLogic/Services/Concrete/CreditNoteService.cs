using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Onion.BussinesLogic.Services.Abstract;
using Onion.BussinesLogic.Dtos;
using Onion.DataAccess.Repositories.Abstract;
using Onion.DataAccess;
using Onion.Domain;

namespace Onion.BussinesLogic.Services.Concrete
{
    public class CreditNoteService : ICreditNoteService
    {
        private readonly IRepository<CreditNote> _creditNoteRepo;
        private readonly OnionDbContext _db;
        private readonly Onion.Common.Services.ICurrentUserService _currentUserService;
        private readonly Onion.DataAccess.Tenant.ITenantMembershipValidator _membershipValidator;

        public CreditNoteService(
            IRepository<CreditNote> creditNoteRepo,
            OnionDbContext db,
            Onion.Common.Services.ICurrentUserService currentUserService,
            Onion.DataAccess.Tenant.ITenantMembershipValidator membershipValidator)
        {
            _creditNoteRepo = creditNoteRepo;
            _db = db;
            _currentUserService = currentUserService;
            _membershipValidator = membershipValidator;
        }

        public async Task<IReadOnlyList<CreditNoteDto>> GetAllAsync(int companyId)
        {
            var notes = await _db.CreditNotes.AsNoTracking()
                .Include(x => x.Details)
                .Where(x => x.CompanyId == companyId && !x.IsDeleted)
                .OrderByDescending(x => x.Date)
                .ThenByDescending(x => x.Id)
                .ToListAsync();

            return await MapNotesAsync(companyId, notes);
        }

        public async Task<CreditNoteDto?> GetByIdAsync(int companyId, int id)
        {
            var note = await _db.CreditNotes.AsNoTracking()
                .Include(x => x.Details)
                .FirstOrDefaultAsync(x => x.Id == id && x.CompanyId == companyId && !x.IsDeleted);

            if (note is null) return null;
            var mapped = await MapNotesAsync(companyId, new[] { note });
            return mapped.FirstOrDefault();
        }

        private async Task<IReadOnlyList<CreditNoteDto>> MapNotesAsync(int companyId, IReadOnlyCollection<CreditNote> notes)
        {
            if (notes.Count == 0) return Array.Empty<CreditNoteDto>();

            var customerIds = notes.Select(n => n.CustomerId).Where(id => id > 0).Distinct().ToList();
            var saleIds = notes.Where(n => n.SaleId.HasValue && n.SaleId.Value > 0).Select(n => n.SaleId!.Value).Distinct().ToList();
            var productIds = notes.SelectMany(n => n.Details).Select(d => d.ProductId).Where(id => id > 0).Distinct().ToList();

            var customers = customerIds.Count > 0
                ? await _db.Customers.AsNoTracking().Where(c => c.CompanyId == companyId && customerIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name)
                : new Dictionary<int, string>();
            var sales = saleIds.Count > 0
                ? await _db.Sales.AsNoTracking()
                    .Where(s => s.CompanyId == companyId && saleIds.Contains(s.Id))
                    .ToDictionaryAsync(s => s.Id, s => new { s.InvoiceFolio, s.SubTotal, s.Tax, s.TaxRate, s.PaymentType, s.Status })
                : new Dictionary<int, dynamic>().ToDictionary(k => k.Key, v => new { InvoiceFolio = string.Empty, SubTotal = 0m, Tax = 0m, TaxRate = 0m, PaymentType = PaymentType.CASH, Status = SaleStatus.PAID });
            var products = productIds.Count > 0
                ? await _db.Products.AsNoTracking()
                    .Where(p => p.CompanyId == companyId && productIds.Contains(p.Id))
                    .ToDictionaryAsync(p => p.Id, p => new { p.Description, Code = !string.IsNullOrWhiteSpace(p.Barcode) ? p.Barcode : p.Reference })
                : new Dictionary<int, dynamic>().ToDictionary(k => k.Key, v => new { Description = string.Empty, Code = (string?)null });

            var noteNumbers = notes.Select(n => n.Number).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList();
            var cashRefundDescriptions = noteNumbers.Count > 0
                ? await _db.CashMovements.AsNoTracking()
                    .Where(m => m.CompanyId == companyId && !m.IsDeleted && m.Type == Onion.Domain.Finance.CashMovementType.Refund && m.Description != null)
                    .Select(m => m.Description!)
                    .ToListAsync()
                : new List<string>();

            return notes.Select(note =>
            {
                var hasSale = note.SaleId.HasValue && sales.TryGetValue(note.SaleId.Value, out var saleInfo);
                var saleMeta = hasSale ? sales[note.SaleId!.Value] : null;
                var effectiveTotal = note.TotalAmount > 0m
                    ? decimal.Round(note.TotalAmount, 2)
                    : decimal.Round(note.Details.Sum(d => d.LineTotal), 2);

                decimal taxRate = 0m;
                if (saleMeta != null && saleMeta.Tax > 0m)
                {
                    taxRate = saleMeta.TaxRate > 0m
                        ? (saleMeta.TaxRate > 1m ? saleMeta.TaxRate / 100m : saleMeta.TaxRate)
                        : (saleMeta.SubTotal > 0m ? saleMeta.Tax / saleMeta.SubTotal : 0.18m);
                }

                var subTotal = taxRate > 0m
                    ? decimal.Round(effectiveTotal / (1m + taxRate), 2)
                    : effectiveTotal;
                var taxAmount = decimal.Round(Math.Max(0m, effectiveTotal - subTotal), 2);

                var isCashRefund = !string.IsNullOrWhiteSpace(note.Number) &&
                    cashRefundDescriptions.Any(desc => desc.Contains(note.Number, StringComparison.OrdinalIgnoreCase));
                var refundMethod = isCashRefund
                    ? "CASH"
                    : (saleMeta?.PaymentType == PaymentType.CREDIT ? "CREDIT" : "BALANCE");
                var creditNoteType = saleMeta?.Status == SaleStatus.PARTIALLY_CREDITED ? 2 : 1;

                return new CreditNoteDto
                {
                    Id = note.Id,
                    SaleId = note.SaleId,
                    Number = note.Number,
                    InvoiceNumber = saleMeta != null && !string.IsNullOrWhiteSpace(saleMeta.InvoiceFolio)
                        ? saleMeta.InvoiceFolio
                        : (note.SaleId.HasValue ? $"FAC-{note.SaleId.Value:D6}" : null),
                    Date = note.Date,
                    CompanyId = note.CompanyId,
                    CustomerId = note.CustomerId,
                    CustomerName = customers.TryGetValue(note.CustomerId, out var cName) ? cName : "Consumidor final",
                    SubTotal = subTotal,
                    TaxAmount = taxAmount,
                    TotalAmount = effectiveTotal,
                    RefundMethod = refundMethod,
                    CreditNoteType = creditNoteType,
                    Reason = note.Reason,
                    ReturnToStock = note.ReturnToStock,
                    Details = note.Details.Select(d =>
                    {
                        var lineTotal = decimal.Round(d.LineTotal, 2);
                        var lineSub = taxRate > 0m ? decimal.Round(lineTotal / (1m + taxRate), 2) : lineTotal;
                        var lineTax = decimal.Round(Math.Max(0m, lineTotal - lineSub), 2);
                        var hasProd = products.TryGetValue(d.ProductId, out var prodMeta);
                        return new CreditNoteDetailDto
                        {
                            Id = d.Id,
                            ProductId = d.ProductId,
                            ProductCode = hasProd && !string.IsNullOrWhiteSpace(prodMeta!.Code) ? prodMeta.Code : $"PROD-{d.ProductId}",
                            ProductName = hasProd && !string.IsNullOrWhiteSpace(prodMeta!.Description) ? prodMeta.Description : $"Producto #{d.ProductId}",
                            Quantity = d.Quantity,
                            UnitPrice = d.UnitPrice,
                            SubTotal = lineSub,
                            TaxAmount = lineTax,
                            LineTotal = lineTotal
                        };
                    }).ToList()
                };
            }).ToList();
        }

        public async Task<CreditNoteDto> CreateAsync(int companyId, CreateCreditNoteRequest request)
        {
            if (_currentUserService.UserId is not > 0 ||
                !_currentUserService.IsAuthenticated ||
                !await _membershipValidator.HasActiveAccessAsync(_currentUserService.UserId.Value, companyId))
                throw new UnauthorizedAccessException("El usuario no tiene una membresía activa en la compañía solicitada.");

            // Use DB transaction to ensure atomicity of note, stock reintegration and cash movement
            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                var activeDetails = request.GetResolvedDetails();

                if (activeDetails == null || activeDetails.Count == 0)
                    throw new InvalidOperationException("La nota de crédito debe tener al menos un detalle.");

                request.Details = activeDetails;

                var targetSaleId = request.SaleId ?? request.BillingId;
                if (targetSaleId is not > 0)
                    throw new InvalidOperationException("La factura original es requerida para procesar la devolución.");

                if (request.Details.Any(d => d.Quantity <= 0))
                    throw new InvalidOperationException("La cantidad devuelta debe ser mayor que cero.");

                var sale = await _db.Sales.Include(s => s.Details)
                    .FirstOrDefaultAsync(s => s.Id == targetSaleId.Value && s.CompanyId == companyId);

                if (sale == null)
                    throw new InvalidOperationException("La venta asociada no existe para esta compañía.");

                if (sale.Status == SaleStatus.CANCELLED || (sale.Notes != null && sale.Notes.Contains("[DEVUELTA CON NOTA DE CRÉDITO")))
                    throw new InvalidOperationException($"Esta factura o venta (#{sale.Id}) ya fue devuelta en su totalidad mediante nota de crédito.");

                // Validar que cada producto pertenezca a la venta original si se especificó factura
                if (sale != null)
                {
                    var returnedByProduct = await _db.CreditNotes
                        .Where(x => x.CompanyId == companyId && x.SaleId == sale.Id && !x.IsDeleted)
                        .SelectMany(x => x.Details)
                        .GroupBy(x => x.ProductId)
                        .ToDictionaryAsync(x => x.Key, x => x.Sum(d => d.Quantity));

                    foreach (var d in request.Details.GroupBy(x => x.ProductId).Select(x => new { ProductId = x.Key, Quantity = x.Sum(y => y.Quantity) }))
                    {
                        var saleProduct = sale.Details.FirstOrDefault(sd => sd.ProductId == d.ProductId);
                        if (saleProduct == null)
                            throw new InvalidOperationException($"El producto {d.ProductId} no pertenece a la venta original.");

                        var totalSold = sale.Details.Where(sd => sd.ProductId == d.ProductId).Sum(sd => sd.Quantity);
                        var alreadyReturned = returnedByProduct.GetValueOrDefault(d.ProductId);
                        if (d.Quantity + alreadyReturned > totalSold)
                            throw new InvalidOperationException($"La cantidad devuelta ({d.Quantity + alreadyReturned}) del producto {d.ProductId} supera la cantidad vendida original ({totalSold}).");
                    }
                }

                // Generar reingresos de almacén solo si no es ajuste de precio (CreditNoteType != 3)
                var isPriceAdjustment = request.CreditNoteType.HasValue && request.CreditNoteType.Value == 3;
                var stockReturns = !isPriceAdjustment ? BuildStockReturns(request, sale) : new List<StockReturn>();

                var note = new CreditNote
                {
                    CompanyId = companyId,
                    SaleId = sale.Id,
                    CustomerId = request.CustomerId,
                    Date = DateTime.UtcNow,
                    Reason = request.Reason,
                    ReturnToStock = request.ReturnToStock
                };

                // Include milliseconds and a cryptographically random suffix so concurrent requests
                // cannot generate the same public credit-note number.
                note.Number = $"CN-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}"[..43].ToUpperInvariant();

                foreach (var d in request.Details)
                {
                    var nd = new CreditNoteDetail
                    {
                        ProductId = d.ProductId,
                        Quantity = d.Quantity,
                        UnitPrice = d.UnitPrice
                    };
                    note.Details.Add(nd);
                }

                note.TotalAmount = decimal.Round(note.Details.Sum(x => x.LineTotal), 2);

                await _creditNoteRepo.AddAsync(note);

                // Update sale status, CreditedQuantity per detail, and totals based on returned quantities
                if (sale != null)
                {
                    foreach (var retDetail in request.Details)
                    {
                        var remainingToCredit = retDetail.Quantity;
                        foreach (var sd in sale.Details.Where(x => x.ProductId == retDetail.ProductId))
                        {
                            if (remainingToCredit <= 0m) break;
                            if (sd.OriginalQuantity <= 0m) sd.OriginalQuantity = sd.Quantity;
                            var availableOnLine = Math.Max(0m, sd.OriginalQuantity - sd.CreditedQuantity);
                            var applyQty = Math.Min(availableOnLine, remainingToCredit);
                            if (applyQty > 0m)
                            {
                                sd.CreditedQuantity = decimal.Round(sd.CreditedQuantity + applyQty, 2);
                                remainingToCredit -= applyQty;
                            }
                        }
                    }

                    sale.Total = decimal.Round(Math.Max(0m, sale.Total - note.TotalAmount), 2);
                    sale.PaidAmount = decimal.Round(Math.Min(sale.PaidAmount, sale.Total), 2);
                    var totalSoldUnits = sale.Details.Sum(sd => sd.Quantity);
                    var returnedByProduct = await _db.CreditNotes
                        .Where(x => x.CompanyId == companyId && x.SaleId == sale.Id && !x.IsDeleted)
                        .SelectMany(x => x.Details)
                        .GroupBy(x => x.ProductId)
                        .ToDictionaryAsync(x => x.Key, x => x.Sum(d => d.Quantity));
                    var totalReturnedUnits = returnedByProduct.Values.Sum() + request.Details.Sum(d => d.Quantity);

                    if (totalReturnedUnits >= totalSoldUnits)
                    {
                        sale.Status = SaleStatus.CREDITED;
                        sale.HasPartialCreditNote = false;
                        sale.CreditNoteStatus = "Acreditada Totalmente";
                        sale.CancellationReason = $"Devuelta mediante Nota de Crédito {note.Number}";
                        sale.CancelledAt = DateTime.UtcNow;
                        sale.Notes = string.IsNullOrWhiteSpace(sale.Notes)
                            ? $"[DEVUELTA CON NOTA DE CRÉDITO {note.Number}]"
                            : $"{sale.Notes} [DEVUELTA CON NOTA DE CRÉDITO {note.Number}]";
                    }
                    else
                    {
                        sale.Status = SaleStatus.PARTIALLY_CREDITED;
                        sale.HasPartialCreditNote = true;
                        sale.CreditNoteStatus = "Parcialmente Acreditada";
                        sale.Notes = string.IsNullOrWhiteSpace(sale.Notes)
                            ? $"[DEVOLUCIÓN PARCIAL CON NOTA DE CRÉDITO {note.Number}]"
                            : $"{sale.Notes} [DEVOLUCIÓN PARCIAL CON NOTA DE CRÉDITO {note.Number}]";
                    }
                    _db.Sales.Update(sale);
                }

                await _db.SaveChangesAsync();

                // Reingresar stock a almacén si aplica
                if (!isPriceAdjustment && request.ReturnToStock)
                {
                    foreach (var stockReturn in stockReturns)
                    {
                        var performedBy = _currentUserService?.UserId?.ToString() ?? "system";
                        await AddStockInTransactionAsync(stockReturn.ProductId, stockReturn.WarehouseId, stockReturn.Quantity, companyId, performedBy, note.Number);
                    }
                }

                // Si la factura original tenía deuda pendiente en Cuentas por Cobrar,
                // la nota de crédito se aplica primero a cancelar o reducir el saldo deudor.
                var ar = await _db.AccountReceivables
                    .FirstOrDefaultAsync(a => a.SaleId == sale.Id && a.CompanyId == companyId && a.Active && !a.IsDeleted);

                decimal debtReduction = 0m;
                if (ar != null)
                {
                    debtReduction = Math.Min(ar.Balance, note.TotalAmount);
                    ar.TotalAmount = Math.Max(0m, ar.TotalAmount - note.TotalAmount);
                    ar.PaidAmount = Math.Min(ar.PaidAmount, ar.TotalAmount);
                    ar.Status = ar.Balance <= 0 ? Onion.Domain.Finance.ReceivableStatus.Paid : Onion.Domain.Finance.ReceivableStatus.Open;
                    ar.SettledDate = ar.Balance <= 0 ? DateTime.UtcNow : null;
                    _db.AccountReceivables.Update(ar);

                    await _db.Payments.AddAsync(new Payment
                    {
                        SaleId = sale.Id,
                        CompanyId = companyId,
                        Amount = debtReduction,
                        PaymentMethod = PaymentMethod.CREDIT_NOTE,
                        Reference = note.Number
                    });
                }

                // El remanente después de saldar la deuda pendiente es lo que puede reembolsarse en efectivo
                var remainingCredit = note.TotalAmount - debtReduction;

                // Movimiento de caja: aplicar egreso si el método de reembolso es en efectivo (CASH)
                var isCashRefund = string.Equals(request.RefundMethod, "CASH", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(request.RefundMethod, "EFECTIVO", StringComparison.OrdinalIgnoreCase);

                if (isCashRefund && remainingCredit > 0)
                {
                    var openRegister = await _db.CashRegisters
                        .FirstOrDefaultAsync(r => r.CompanyId == companyId && r.IsOpen && r.Active && !r.IsDeleted);
                    if (openRegister == null)
                        throw new InvalidOperationException("Se requiere una caja abierta para reembolsar en efectivo.");

                    var openSession = await _db.CashSessions
                        .FirstOrDefaultAsync(s => s.CompanyId == companyId && s.CashRegisterId == openRegister.Id &&
                                                  s.Status == Onion.Domain.Finance.CashSessionStatus.Open);
                    if (openSession == null)
                        throw new InvalidOperationException("Se requiere una sesión de caja abierta para reembolsar en efectivo.");

                    openSession.ApplyMovement(Onion.Domain.Finance.CashMovementType.CashOut, remainingCredit);
                    await _db.CashMovements.AddAsync(new Onion.Domain.CashMovement
                    {
                        CashRegisterId = openRegister.Id,
                        CashSessionId = openSession.Id,
                        Description = $"Reembolso nota de crédito {note.Number}",
                        Reason = $"Reembolso nota de crédito {note.Number}",
                        Amount = remainingCredit,
                        Type = Onion.Domain.Finance.CashMovementType.CashOut,
                        CompanyId = companyId,
                        ApprovedByUserId = _currentUserService.UserId
                    });
                    await _db.SaveChangesAsync();
                }

                await tx.CommitAsync();

                var dto = new CreditNoteDto
                {
                    Id = note.Id,
                    Number = note.Number,
                    Date = note.Date,
                    CompanyId = note.CompanyId,
                    CustomerId = note.CustomerId,
                    TotalAmount = note.TotalAmount,
                    Reason = note.Reason,
                    ReturnToStock = note.ReturnToStock,
                    Details = note.Details.Select(x => new CreditNoteDetailDto
                    {
                        Id = x.Id,
                        ProductId = x.ProductId,
                        Quantity = x.Quantity,
                        UnitPrice = x.UnitPrice,
                        LineTotal = x.LineTotal
                    }).ToList()
                };

                return dto;
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }

        private List<StockReturn> BuildStockReturns(CreateCreditNoteRequest request, Sale? sale)
        {
            var result = new List<StockReturn>();

            foreach (var detail in request.Details.GroupBy(d => d.ProductId).Select(g => new CreateCreditNoteDetail
            {
                ProductId = g.Key,
                Quantity = g.Sum(d => d.Quantity),
                UnitPrice = g.First().UnitPrice,
                WarehouseId = g.First().WarehouseId
            }))
            {
                var remaining = detail.Quantity;
                var saleDetails = sale?.Details
                    .Where(d => d.ProductId == detail.ProductId && d.WarehouseId.HasValue && d.WarehouseId.Value > 0)
                    .ToList();

                if (sale != null)
                {
                    if (saleDetails == null || saleDetails.Count == 0)
                    {
                        var fallbackWarehouseId = detail.WarehouseId ?? request.WarehouseId;
                        if (!fallbackWarehouseId.HasValue || fallbackWarehouseId.Value <= 0 || !_db.Warehouses.Any(w => w.Id == fallbackWarehouseId.Value && w.CompanyId == sale.CompanyId && w.Active && !w.IsDeleted))
                        {
                            var defaultWarehouse = _db.Warehouses.FirstOrDefault(w => w.CompanyId == sale.CompanyId && w.Active && !w.IsDeleted);
                            fallbackWarehouseId = defaultWarehouse?.Id;
                        }
                        if (fallbackWarehouseId.HasValue && fallbackWarehouseId.Value > 0)
                        {
                            result.Add(new StockReturn(detail.ProductId, fallbackWarehouseId.Value, detail.Quantity));
                            continue;
                        }
                        throw new InvalidOperationException($"La compañía {sale.CompanyId} no tiene un almacén activo disponible para el producto {detail.ProductId}.");
                    }

                    foreach (var saleDetail in saleDetails)
                    {
                        if (remaining <= 0) break;
                        var quantity = Math.Min(remaining, saleDetail.Quantity);
                        result.Add(new StockReturn(detail.ProductId, saleDetail.WarehouseId!.Value, quantity));
                        remaining -= quantity;
                    }

                    if (remaining > 0)
                    {
                        var fallbackWarehouse = _db.Warehouses.FirstOrDefault(w => w.CompanyId == sale.CompanyId && w.Active && !w.IsDeleted);
                        if (fallbackWarehouse != null)
                        {
                            result.Add(new StockReturn(detail.ProductId, fallbackWarehouse.Id, remaining));
                            remaining = 0;
                        }
                        else
                        {
                            throw new InvalidOperationException($"La cantidad devuelta del producto {detail.ProductId} supera la cantidad vendida.");
                        }
                    }
                }
                else
                {
                    if (!detail.WarehouseId.HasValue || detail.WarehouseId.Value <= 0)
                        throw new InvalidOperationException($"Debe indicar el almacén de devolución para el producto {detail.ProductId}.");

                    result.Add(new StockReturn(detail.ProductId, detail.WarehouseId.Value, detail.Quantity));
                }
            }

            return result
                .GroupBy(x => new { x.ProductId, x.WarehouseId })
                .Select(g => new StockReturn(g.Key.ProductId, g.Key.WarehouseId, g.Sum(x => x.Quantity)))
                .ToList();
        }

        private async Task AddStockInTransactionAsync(int productId, int warehouseId, decimal quantity, int companyId, string performedBy, string reference)
        {
            var warehouse = await _db.Warehouses.FirstOrDefaultAsync(w => w.Id == warehouseId && w.CompanyId == companyId && w.Active && !w.IsDeleted);
            if (warehouse == null)
            {
                var defaultWarehouse = await _db.Warehouses.FirstOrDefaultAsync(w => w.CompanyId == companyId && w.Active && !w.IsDeleted);
                if (defaultWarehouse != null)
                {
                    warehouse = defaultWarehouse;
                    warehouseId = defaultWarehouse.Id;
                }
                else
                {
                    throw new InvalidOperationException($"El almacén {warehouseId} no pertenece a la compañía o está inactivo.");
                }
            }

            var inventory = await _db.Inventories.FirstOrDefaultAsync(i => i.ProductId == productId && i.WarehouseId == warehouseId && i.CompanyId == companyId);
            if (inventory == null)
            {
                inventory = new Onion.Domain.Warehouses.Inventory
                {
                    ProductId = productId,
                    WarehouseId = warehouseId,
                    CompanyId = companyId,
                    Quantity = quantity,
                    CreateBy = performedBy,
                    ModifiedBy = performedBy
                };
                await _db.Inventories.AddAsync(inventory);
            }
            else
            {
                inventory.Quantity += quantity;
                inventory.ModifiedBy = performedBy;
            }

            var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == productId && p.CompanyId == companyId);
            if (product == null)
                throw new InvalidOperationException($"El producto {productId} no pertenece a la compañía.");

            product.Stock += quantity;
            product.ModifiedBy = performedBy;

            await _db.Movements.AddAsync(new Onion.Domain.Warehouses.Movement
            {
                ProductId = productId,
                ToWarehouseId = warehouseId,
                Quantity = quantity,
                Type = Onion.Domain.Warehouses.MovementType.Inbound,
                CompanyId = companyId,
                CreatedBy = performedBy,
                CreateBy = performedBy,
                ModifiedBy = performedBy
            });
            await _db.SaveChangesAsync();
        }

        private sealed record StockReturn(int ProductId, int WarehouseId, decimal Quantity);
    }
}
