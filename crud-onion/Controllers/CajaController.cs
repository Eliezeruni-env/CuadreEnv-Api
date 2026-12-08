using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Onion.BussinesLogic.Services.Abstract;
using Onion.BussinesLogic.Dtos;
using Onion.Common.Authorization;
using Onion.Domain;

namespace Onion.Controllers
{
    [Route("caja/sales")]
    [ApiController]
    [AuthorizeModule("POS")]
    public class CajaController : ControllerBase
    {
        private readonly ICajaService _service;
        private readonly Onion.BussinesLogic.Services.Abstract.ISaleService _saleService;

        public CajaController(ICajaService service, Onion.BussinesLogic.Services.Abstract.ISaleService saleService)
        {
            _service = service;
            _saleService = saleService;
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] SaleDto dto)
        {
            if (dto == null) return BadRequest(Onion.Common.Models.ApiResponse<object>.Fail("Body required"));

            var key = dto.IdempotencyKey;
            if (string.IsNullOrWhiteSpace(key) && Request.Headers.TryGetValue("X-Idempotency-Key", out var headerKey))
            {
                key = headerKey.ToString();
            }

            if (string.IsNullOrWhiteSpace(key)) return BadRequest(Onion.Common.Models.ApiResponse<object>.Fail("IdempotencyKey required"));

            var sale = new Onion.Domain.Sale
            {
                CustomerId = dto.CustomerId,
                CashRegisterId = dto.CashRegisterId,
                CashSessionId = dto.CashSessionId,
                OriginChannel = SaleOriginChannel.POS_PRESENCIAL,
                Date = dto.Date,
                Notes = dto.Notes,
                CreateBy = dto.CreateBy,
                ExternalReference = dto.PaymentReference
            };
            foreach (var it in dto.Items)
            {
                var itemWarehouse = it.WarehouseId ?? dto.WarehouseId;
                sale.Details.Add(new Onion.Domain.SaleDetail 
                { 
                    ProductId = it.ProductId, 
                    Quantity = it.Quantity, 
                    UnitPrice = it.UnitPrice,
                    WarehouseId = itemWarehouse
                });
            }

            var paymentLines = new List<Payment>();
            var resolvedMethodText = string.IsNullOrWhiteSpace(dto.PaymentMethod) ? "CASH" : dto.PaymentMethod.Trim();
            var method = PaymentMethod.CASH;
            if (Enum.TryParse<PaymentMethod>(resolvedMethodText, true, out var parsed))
                method = parsed;
            else if (resolvedMethodText.Contains("Transfer", StringComparison.OrdinalIgnoreCase))
                method = PaymentMethod.TRANSFER;
            else if (resolvedMethodText.Contains("Tarj", StringComparison.OrdinalIgnoreCase) || resolvedMethodText.Contains("Card", StringComparison.OrdinalIgnoreCase))
                method = PaymentMethod.CARD;

            paymentLines.Add(new Payment
            {
                Amount = 0m,
                PaymentMethod = method,
                Reference = dto.PaymentReference ?? resolvedMethodText,
                AmountReceived = dto.AmountReceived.HasValue && dto.AmountReceived.Value > 0m ? dto.AmountReceived : null,
                ChangeAmount = dto.ChangeAmount.HasValue && dto.ChangeAmount.Value >= 0m ? dto.ChangeAmount : null
            });

            var created = await _service.CreateSaleAsync(sale, key, dto.CashRegisterId, paymentLines);
            return CreatedAtAction(nameof(Get), new { id = created.Id }, Onion.Common.Models.ApiResponse<object>.Ok(created));
        }

        [HttpGet("{id:int}")]
        public async Task<IActionResult> Get(int id)
        {
            var sale = await _saleService.GetByIdAsync(id);
            if (sale == null) return NotFound(Onion.Common.Models.ApiResponse<object>.Fail("Sale not found"));
            return Ok(Onion.Common.Models.ApiResponse<object>.Ok(sale));
        }
    }
}
