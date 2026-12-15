using Microsoft.AspNetCore.Mvc;
using Onion.DataAccess.Repositories.Concrete;
using Onion.Common.Exceptions;
using Onion.BussinesLogic.Dtos;
using Onion.Domain.Purchases;
using Onion.Domain.ManageRequests;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Onion.Common.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Onion.Controllers
{
    [Route("[controller]")]
    [Route("purchase-order-receipts")]
    [Route("purchase-order-receipt")]
    [ApiController]
    [Authorize]
    [AuthorizeExactModule("purchases-receipts")]
    public class PurchaseOrderReceiptController : ControllerBase
    {
        private readonly IUnitOfWork _uow;
        private readonly Onion.DataAccess.OnionDbContext _db;

        public PurchaseOrderReceiptController(IUnitOfWork uow, Onion.DataAccess.OnionDbContext db)
        {
            _uow = uow;
            _db = db;
        }

        [HttpGet]
        public async Task<IActionResult> GetAll()
        {
            var list = await _uow.PurchaseOrderReceipts.ListAsync();
            return Ok(list);
        }

        [HttpGet("{id:int}")]
        public async Task<IActionResult> GetById(int id)
        {
            var item = await _uow.PurchaseOrderReceipts.GetByIdAsync(id);
            if (item == null) return NotFound();
            return Ok(item);
        }

        [HttpGet("exists/{purchaseId}")]
        public async Task<IActionResult> Exists(int purchaseId)
        {
            var purchase = await _uow.Purchases.GetByIdAsync(purchaseId);
            if (purchase == null) return NotFound();

            // Completed if all details received
            var allReceived = purchase.Details != null && purchase.Details.All(d => d.QuantityReceived >= d.Quantity);
            if (allReceived) return Ok(true);

            // Or there's a pending manage request for this purchase
            var requests = await _uow.ManageRequests.FindAsync(m =>
                m.Type == ManageRequestType.PurchaseReceipt &&
                m.Status == ManageRequestStatus.Pending);
            var pending = requests.Any(m => PayloadContainsPurchaseId(m.PayloadJson, purchaseId));
            return Ok(pending);
        }

        [HttpPost]
        public async Task<IActionResult> Post([FromBody] PurchaseOrderReceiptDto dto)
        {
            if (dto == null) return BadRequest();
            if (dto.Details == null || dto.Details.Count == 0)
                return BadRequest(Onion.Common.Models.ApiResponse<object>.Fail("La recepción debe incluir al menos un producto."));

            var companyId = _db.TenantCompanyId;
            if (companyId is not > 0)
                throw new CustomException(new Onion.Common.Models.Error { Code = "TENANT_REQUIRED", Message = "Se requiere el contexto de la empresa.", Language = "ES" });

            var idempotencyKey = Request.Headers["X-Idempotency-Key"].ToString().Trim();
            if (idempotencyKey.Length == 0) idempotencyKey = null;
            if (idempotencyKey?.Length > 100)
                return BadRequest(Onion.Common.Models.ApiResponse<object>.Fail("La clave de idempotencia no puede exceder 100 caracteres."));

            var requestPath = Request.Path.Value ?? string.Empty;
            await using var tx = await _uow.BeginTransactionAsync();
            try
            {
                var lockedPurchaseIds = await _db.Database.SqlQuery<int>(
                    $"SELECT \"Id\" AS \"Value\" FROM \"Purchases\" WHERE \"Id\" = {dto.PurchaseId} AND \"CompanyId\" = {companyId.Value} FOR UPDATE")
                    .ToListAsync(HttpContext.RequestAborted);
                if (lockedPurchaseIds.Count == 0)
                    return NotFound();

                if (idempotencyKey != null)
                {
                    var existingRequest = await _db.ProcessedRequests.AsNoTracking()
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(x =>
                            x.CompanyId == companyId.Value &&
                            x.IdempotencyKey == idempotencyKey &&
                            x.RequestPath == requestPath,
                            HttpContext.RequestAborted);
                    if (existingRequest != null)
                        return IdempotentResponse(existingRequest);
                }

                var purchase = await _uow.Purchases.GetByIdAsync(dto.PurchaseId);
                if (purchase == null) return NotFound();

                if (dto.Details.Select(d => d.ProductId).Distinct().Count() != dto.Details.Count)
                    return BadRequest(Onion.Common.Models.ApiResponse<object>.Fail("No se permiten productos duplicados en una misma recepción."));

                foreach (var line in dto.Details)
                {
                    if (line.QuantityReceived <= 0 || line.UnitCost < 0)
                        return BadRequest(Onion.Common.Models.ApiResponse<object>.Fail("Las cantidades deben ser mayores que cero y el costo no puede ser negativo."));
                    if (line.WarehouseId <= 0) line.WarehouseId = dto.WarehouseId;
                    if (line.WarehouseId <= 0)
                        return BadRequest(Onion.Common.Models.ApiResponse<object>.Fail("Se requiere un almacén válido para cada producto."));

                    var purchaseDetail = purchase.Details.FirstOrDefault(d => d.ProductId == line.ProductId);
                    if (purchaseDetail == null)
                        throw new CustomException(new Onion.Common.Models.Error { Code = "INVALID_LINE", Message = "Purchase does not contain product", Language = "EN" });
                    var warehouse = await _uow.Warehouses.GetByIdAsync(line.WarehouseId);
                    if (warehouse == null || warehouse.CompanyId != purchase.CompanyId)
                        throw new CustomException(new Onion.Common.Models.Error { Code = "WAREHOUSE_NOT_FOUND", Message = "Warehouse not found", Language = "EN" });
                }
                if (dto.WarehouseId <= 0) dto.WarehouseId = dto.Details[0].WarehouseId;

                var discrepancy = dto.RequestApproval;
                foreach (var line in dto.Details)
                {
                    var purchaseDetail = purchase.Details.First(d => d.ProductId == line.ProductId);
                    if (purchaseDetail.QuantityReceived + line.QuantityReceived > purchaseDetail.Quantity)
                        discrepancy = true;
                }

                if (discrepancy)
                {
                    var manageRequest = new ManageRequest
                    {
                        Type = ManageRequestType.PurchaseReceipt,
                        PayloadJson = JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                        Status = ManageRequestStatus.Pending,
                        CompanyId = purchase.CompanyId,
                        CreatedBy = User?.Identity?.Name ?? "system"
                    };
                    await _db.Set<ManageRequest>().AddAsync(manageRequest);
                    await _uow.SaveChangesAsync();

                    var requestResponse = new { requestId = manageRequest.Id };
                    await SaveIdempotentResponseAsync(companyId.Value, idempotencyKey, requestPath, StatusCodes.Status202Accepted, requestResponse);
                    await _uow.SaveChangesAsync();
                    await tx.CommitAsync(HttpContext.RequestAborted);
                    return Accepted(requestResponse);
                }

                foreach (var productId in dto.Details.Select(d => d.ProductId).Distinct().OrderBy(id => id))
                {
                    var lockedProductIds = await _db.Database.SqlQuery<int>(
                        $"SELECT \"Id\" AS \"Value\" FROM \"Products\" WHERE \"Id\" = {productId} AND \"CompanyId\" = {purchase.CompanyId} FOR UPDATE")
                        .ToListAsync(HttpContext.RequestAborted);
                    if (lockedProductIds.Count == 0)
                        throw new CustomException(new Onion.Common.Models.Error { Code = "PRODUCT_NOT_FOUND", Message = "Product not found", Language = "EN" });
                }

                foreach (var line in dto.Details.OrderBy(d => d.ProductId).ThenBy(d => d.WarehouseId))
                {
                    await _db.Database.SqlQuery<int>(
                        $"SELECT \"Id\" AS \"Value\" FROM \"Inventories\" WHERE \"ProductId\" = {line.ProductId} AND \"WarehouseId\" = {line.WarehouseId} AND \"CompanyId\" = {purchase.CompanyId} FOR UPDATE")
                        .ToListAsync(HttpContext.RequestAborted);
                }

                var receipt = new PurchaseOrderReceipt
                {
                    PurchaseId = dto.PurchaseId,
                    WarehouseId = dto.WarehouseId,
                    SupplierId = purchase.SupplierId,
                    ReceiptDate = dto.ReceiptDate == default ? DateTime.UtcNow : dto.ReceiptDate,
                    CompanyId = purchase.CompanyId,
                    CreatedBy = User?.Identity?.Name ?? "system"
                };

                foreach (var line in dto.Details)
                {
                    receipt.Details.Add(new PurchaseOrderReceiptDetail
                    {
                        ProductId = line.ProductId,
                        QuantityReceived = line.QuantityReceived,
                        UnitCost = line.UnitCost,
                        WarehouseId = line.WarehouseId,
                        CompanyId = purchase.CompanyId
                    });

                    // update or create inventory record
                    var inv = await _uow.Inventories.GetByProductAndWarehouseAsync(line.ProductId, line.WarehouseId);
                    var product = await _uow.Products.GetByIdAsync(line.ProductId) ?? throw new CustomException(new Onion.Common.Models.Error { Code = "PRODUCT_NOT_FOUND", Message = "Product not found", Language = "EN" });
                    var currentStock = product.Stock;
                    var currentCost = product.Cost;
                    var newStock = currentStock + line.QuantityReceived;
                    product.Cost = newStock <= 0 ? line.UnitCost : decimal.Round(((currentStock * currentCost) + (line.QuantityReceived * line.UnitCost)) / newStock, 4);
                    product.Stock = newStock;
                    _uow.Products.Update(product);
                    if (inv == null)
                    {
                        inv = new Onion.Domain.Warehouses.Inventory { ProductId = line.ProductId, WarehouseId = line.WarehouseId, Quantity = line.QuantityReceived, CompanyId = purchase.CompanyId };
                        await _uow.Inventories.AddAsync(inv);
                    }
                    else
                    {
                        inv.Quantity += line.QuantityReceived;
                        _uow.Inventories.Update(inv);
                    }

                    await _db.InventoryMovements.AddAsync(new Onion.Domain.Inventory.InventoryMovement
                    {
                        CompanyId = purchase.CompanyId,
                        ProductId = line.ProductId,
                        WarehouseId = line.WarehouseId,
                        Type = Onion.Domain.Inventory.MovementType.Purchase,
                        Quantity = line.QuantityReceived,
                        CostUnit = line.UnitCost,
                        BalanceStock = inv.Quantity,
                        BalanceCost = product.Cost,
                        Reference = $"PurchaseReceipt:{dto.PurchaseId}",
                        Comment = "Purchase receipt weighted-average cost update."
                    });

                    // update purchase detail received qty
                    var pd = purchase.Details.First(d => d.ProductId == line.ProductId);
                    pd.QuantityReceived += line.QuantityReceived;
                }

                await _uow.PurchaseOrderReceipts.AddAsync(receipt);
                await _uow.SaveChangesAsync();
                await SaveIdempotentResponseAsync(companyId.Value, idempotencyKey, requestPath, StatusCodes.Status201Created, receipt);
                await _uow.SaveChangesAsync();
                await tx.CommitAsync();
                return CreatedAtAction(nameof(GetById), new { id = receipt.Id }, receipt);
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }

        private IActionResult IdempotentResponse(Onion.Domain.Requests.ProcessedRequest request)
        {
            return new ContentResult
            {
                StatusCode = request.StatusCode,
                ContentType = "application/json",
                Content = request.ResponseJson
            };
        }

        private async Task SaveIdempotentResponseAsync(int companyId, string? idempotencyKey, string requestPath, int statusCode, object response)
        {
            if (idempotencyKey == null) return;

            await _db.ProcessedRequests.AddAsync(new Onion.Domain.Requests.ProcessedRequest
            {
                CompanyId = companyId,
                IdempotencyKey = idempotencyKey,
                RequestPath = requestPath,
                StatusCode = statusCode,
                ResponseJson = JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                ExpiresAtUtc = DateTime.UtcNow.AddHours(72)
            });
        }

        private static bool PayloadContainsPurchaseId(string payloadJson, int purchaseId)
        {
            try
            {
                using var document = JsonDocument.Parse(payloadJson);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return false;

                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!property.Name.Equals("purchaseId", StringComparison.OrdinalIgnoreCase) &&
                        !property.Name.Equals("purchaseOrderId", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (property.Value.ValueKind == JsonValueKind.Number &&
                        property.Value.TryGetInt32(out var numericId) &&
                        numericId == purchaseId)
                        return true;
                    if (property.Value.ValueKind == JsonValueKind.String &&
                        int.TryParse(property.Value.GetString(), out var stringId) &&
                        stringId == purchaseId)
                        return true;
                }
            }
            catch (JsonException)
            {
                return false;
            }

            return false;
        }
    }
}
