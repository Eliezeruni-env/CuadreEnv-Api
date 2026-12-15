using Microsoft.AspNetCore.Mvc;
using Onion.DataAccess.Repositories.Concrete;
using Onion.Common.Services;
using System.Text.Json;
using Onion.Domain.ManageRequests;
using Onion.BussinesLogic.Dtos;
using Onion.Domain.Purchases;
using System.Linq;
using Onion.Common.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Onion.Controllers
{
    [Route("[controller]")]
    [Route("manage-requests")]
    [Route("manage-request")]
    [ApiController]
    public class ManageRequestController : ControllerBase
    {
        private readonly IUnitOfWork _uow;
        private readonly ICurrentUserService _currentUser;
        private readonly Onion.DataAccess.OnionDbContext _db;

        public ManageRequestController(IUnitOfWork uow, ICurrentUserService currentUser, Onion.DataAccess.OnionDbContext db)
        {
            _uow = uow;
            _currentUser = currentUser;
            _db = db;
        }

        [HttpGet]
        public async Task<IActionResult> GetAll([FromQuery] int? statusId)
        {
            var companyId = _currentUser.CompanyId;
            if (companyId is not > 0)
                return BadRequest(new { code = "COMPANY_REQUIRED", message = "El usuario autenticado no tiene una empresa asignada." });

            var requests = await _uow.ManageRequests.ListAsync();
            var query = requests.Where(x => x.CompanyId == companyId.Value);
            if (statusId.HasValue && Enum.IsDefined(typeof(ManageRequestStatus), statusId.Value))
                query = query.Where(x => (int)x.Status == statusId.Value);

            return Ok(query.OrderByDescending(x => x.CreatedAt));
        }

        [HttpPost]
        public async Task<IActionResult> Post([FromBody] ManageRequest req)
        {
            if (req == null) return BadRequest();
            if (_currentUser.CompanyId is not > 0)
                return BadRequest(new { code = "COMPANY_REQUIRED", message = "El usuario autenticado no tiene una empresa asignada." });
            req.CompanyId = _currentUser.CompanyId.Value;
            req.Status = ManageRequestStatus.Pending;
            await _uow.ManageRequests.AddAsync(req);
            await _uow.SaveChangesAsync();
            return CreatedAtAction(nameof(Get), new { id = req.Id }, req);
        }

        [HttpGet("{id:int}")]
        public async Task<IActionResult> Get(int id)
        {
            var item = await _uow.ManageRequests.GetByIdAsync(id);
            if (item == null) return NotFound();
            return Ok(item);
        }

        [HttpPost("{id}/approve")]
        [RequireRole("Admin", "SuperAdmin")]
        public async Task<IActionResult> Approve(int id)
        {
            var mr = await _uow.ManageRequests.GetByIdAsync(id);
            if (mr == null) return NotFound();
            if (mr.Status != ManageRequestStatus.Pending) return BadRequest("Request not pending");

            // Only PurchaseReceipt type implemented here
            if (mr.Type == ManageRequestType.PurchaseReceipt)
            {
                var dto = JsonSerializer.Deserialize<PurchaseOrderReceiptDto>(
                    mr.PayloadJson,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (dto == null) return BadRequest("Invalid payload");

                if (_currentUser.CompanyId is not > 0)
                    return BadRequest(new { code = "COMPANY_REQUIRED", message = "El usuario autenticado no tiene una empresa asignada." });

                await using var tx = await _uow.BeginTransactionAsync();
                try
                {
                    var lockedRequestIds = await _db.Database.SqlQuery<int>(
                        $"SELECT \"Id\" AS \"Value\" FROM \"ManageRequests\" WHERE \"Id\" = {id} AND \"CompanyId\" = {_currentUser.CompanyId.Value} FOR UPDATE")
                        .ToListAsync(HttpContext.RequestAborted);
                    if (lockedRequestIds.Count == 0) return NotFound();

                    await _db.Entry(mr).ReloadAsync(HttpContext.RequestAborted);
                    if (mr.Status != ManageRequestStatus.Pending) return BadRequest("Request not pending");

                    if (dto.Details == null || dto.Details.Count == 0)
                        return BadRequest("The receipt request has no product details.");
                    if (dto.Details.Select(d => d.ProductId).Distinct().Count() != dto.Details.Count)
                        return BadRequest("The receipt request contains duplicate products.");

                    var lockedPurchaseIds = await _db.Database.SqlQuery<int>(
                        $"SELECT \"Id\" AS \"Value\" FROM \"Purchases\" WHERE \"Id\" = {dto.PurchaseId} AND \"CompanyId\" = {_currentUser.CompanyId.Value} FOR UPDATE")
                        .ToListAsync(HttpContext.RequestAborted);
                    if (lockedPurchaseIds.Count == 0) return NotFound();

                    var purchase = await _uow.Purchases.GetByIdAsync(dto.PurchaseId);
                    if (purchase == null) return NotFound();

                    foreach (var line in dto.Details)
                    {
                        if (line.QuantityReceived <= 0 || line.UnitCost < 0)
                            return BadRequest("Receipt quantities must be positive and costs cannot be negative.");
                        if (line.WarehouseId <= 0) line.WarehouseId = dto.WarehouseId;
                        if (purchase.Details.All(d => d.ProductId != line.ProductId))
                            return BadRequest("The receipt request contains a product outside the purchase.");
                        var warehouse = await _uow.Warehouses.GetByIdAsync(line.WarehouseId);
                        if (warehouse == null || warehouse.CompanyId != purchase.CompanyId)
                            return BadRequest("The receipt request contains an invalid warehouse.");
                    }
                    if (dto.WarehouseId <= 0) dto.WarehouseId = dto.Details[0].WarehouseId;

                    foreach (var productId in dto.Details.Select(d => d.ProductId).Distinct().OrderBy(productId => productId))
                    {
                        var lockedProductIds = await _db.Database.SqlQuery<int>(
                            $"SELECT \"Id\" AS \"Value\" FROM \"Products\" WHERE \"Id\" = {productId} AND \"CompanyId\" = {purchase.CompanyId} FOR UPDATE")
                            .ToListAsync(HttpContext.RequestAborted);
                        if (lockedProductIds.Count == 0) return BadRequest("A product in the receipt no longer exists.");
                    }

                    foreach (var line in dto.Details.OrderBy(d => d.ProductId).ThenBy(d => d.WarehouseId))
                    {
                        await _db.Database.SqlQuery<int>(
                            $"SELECT \"Id\" AS \"Value\" FROM \"Inventories\" WHERE \"ProductId\" = {line.ProductId} AND \"WarehouseId\" = {line.WarehouseId} AND \"CompanyId\" = {purchase.CompanyId} FOR UPDATE")
                            .ToListAsync(HttpContext.RequestAborted);
                    }

                    var actor = _currentUser.UserId?.ToString() ?? _currentUser.UserEmail ?? "system";
                    var receipt = new PurchaseOrderReceipt
                    {
                        PurchaseId = dto.PurchaseId,
                        WarehouseId = dto.WarehouseId,
                        SupplierId = purchase.SupplierId,
                        ReceiptDate = dto.ReceiptDate == default ? DateTime.UtcNow : dto.ReceiptDate,
                        CompanyId = purchase.CompanyId,
                        CreatedBy = actor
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

                        var inv = await _uow.Inventories.GetByProductAndWarehouseAsync(line.ProductId, line.WarehouseId);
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

                        var product = await _uow.Products.GetByIdAsync(line.ProductId);
                        if (product == null) return BadRequest("A product in the receipt no longer exists.");
                        var currentStock = product.Stock;
                        var newStock = currentStock + line.QuantityReceived;
                        product.Cost = newStock <= 0
                            ? line.UnitCost
                            : decimal.Round(((currentStock * product.Cost) + (line.QuantityReceived * line.UnitCost)) / newStock, 4);
                        product.Stock = newStock;
                        _uow.Products.Update(product);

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
                            Comment = $"Approved purchase receipt request #{mr.Id}."
                        });

                        var pd = purchase.Details.First(d => d.ProductId == line.ProductId);
                        pd.QuantityReceived += line.QuantityReceived;
                    }

                    await _uow.PurchaseOrderReceipts.AddAsync(receipt);
                    mr.Status = ManageRequestStatus.Approved;
                    mr.Timeline.Add(new ManageRequestTimeline { Action = "Approved", User = actor, OldStatus = (int)ManageRequestStatus.Pending, NewStatus = (int)ManageRequestStatus.Approved, Comment = "Approved via API" });
                    _uow.ManageRequests.Update(mr);
                    await _uow.SaveChangesAsync();
                    await tx.CommitAsync();
                    return Ok(receipt);
                }
                catch
                {
                    await tx.RollbackAsync();
                    throw;
                }
            }

            return BadRequest("ManageRequest type not supported yet");
        }

        [HttpPost("{id}/reject")]
        [RequireRole("Admin", "SuperAdmin")]
        public async Task<IActionResult> Reject(int id, [FromBody] string reason)
        {
            var mr = await _uow.ManageRequests.GetByIdAsync(id);
            if (mr == null) return NotFound();
            if (mr.Status != ManageRequestStatus.Pending) return BadRequest("Request not pending");

            mr.Status = ManageRequestStatus.Rejected;
            mr.Comment = reason;
            mr.Timeline.Add(new ManageRequestTimeline { Action = "Rejected", User = "supervisor", OldStatus = (int)ManageRequestStatus.Pending, NewStatus = (int)ManageRequestStatus.Rejected, Comment = reason });
            _uow.ManageRequests.Update(mr);
            await _uow.SaveChangesAsync();
            return NoContent();
        }
    }
}
