using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Onion.BussinesLogic.Services.Abstract;
using Onion.BussinesLogic.Dtos;

namespace Onion.Controllers
{
    [Route("[controller]")]
    [Route("warehouse-entry")]
    [Route("Warehouse/entry")]
    [ApiController]
    [Authorize]
    public class WarehouseEntryController : ControllerBase
    {
        private readonly IWarehouseService _warehouseService;

        public WarehouseEntryController(IWarehouseService warehouseService)
        {
            _warehouseService = warehouseService;
        }

        [HttpGet]
        public async Task<IActionResult> GetAll([FromQuery] int? warehouseId = null, [FromQuery] int? productId = null)
        {
            var movements = await _warehouseService.GetMovementHistoryAsync(productId, warehouseId, type: "Inbound");
            return Ok(movements);
        }

        [HttpGet("{id:int}")]
        public async Task<IActionResult> GetById(int id)
        {
            var movements = await _warehouseService.GetMovementHistoryAsync(type: "Inbound");
            var found = movements.FirstOrDefault(m => m.Id == id);
            if (found == null) return NotFound();
            return Ok(new { success = true, data = found });
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] MovementRequestDto dto)
        {
            if (dto == null) return BadRequest();
            if (string.IsNullOrWhiteSpace(dto.MovementNumber) && Request.Headers.TryGetValue("Idempotency-Key", out var key))
                dto = dto with { MovementNumber = key.ToString() };
            var movement = await _warehouseService.AddStockAsync(dto, User?.Identity?.Name ?? "system");
            return Ok(new { success = true, data = movement });
        }
    }

    [Route("[controller]")]
    [Route("warehouse-outlet")]
    [Route("Warehouse/outlet")]
    [ApiController]
    [Authorize]
    public class WarehouseOutletController : ControllerBase
    {
        private readonly IWarehouseService _warehouseService;

        public WarehouseOutletController(IWarehouseService warehouseService)
        {
            _warehouseService = warehouseService;
        }

        [HttpGet]
        public async Task<IActionResult> GetAll([FromQuery] int? warehouseId = null, [FromQuery] int? productId = null)
        {
            var movements = await _warehouseService.GetMovementHistoryAsync(productId, warehouseId, type: "Outbound");
            return Ok(movements);
        }

        [HttpGet("{id:int}")]
        public async Task<IActionResult> GetById(int id)
        {
            var movements = await _warehouseService.GetMovementHistoryAsync(type: "Outbound");
            var found = movements.FirstOrDefault(m => m.Id == id);
            if (found == null) return NotFound();
            return Ok(new { success = true, data = found });
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] MovementRequestDto dto)
        {
            if (dto == null) return BadRequest();
            if (string.IsNullOrWhiteSpace(dto.MovementNumber) && Request.Headers.TryGetValue("Idempotency-Key", out var key))
                dto = dto with { MovementNumber = key.ToString() };
            var movement = await _warehouseService.RemoveStockAsync(dto, User?.Identity?.Name ?? "system");
            return Ok(new { success = true, data = movement });
        }
    }

    [Route("[controller]")]
    [Route("warehouse-transfer")]
    [Route("Warehouse/transfer")]
    [ApiController]
    [Authorize]
    public class WarehouseTransferController : ControllerBase
    {
        private readonly IWarehouseService _warehouseService;

        public WarehouseTransferController(IWarehouseService warehouseService)
        {
            _warehouseService = warehouseService;
        }

        [HttpGet]
        public async Task<IActionResult> GetAll([FromQuery] int? warehouseId = null, [FromQuery] int? productId = null)
        {
            var movements = await _warehouseService.GetMovementHistoryAsync(productId, warehouseId, type: "Transfer");
            return Ok(movements);
        }

        [HttpGet("{id:int}")]
        public async Task<IActionResult> GetById(int id)
        {
            var movements = await _warehouseService.GetMovementHistoryAsync(type: "Transfer");
            var found = movements.FirstOrDefault(m => m.Id == id);
            if (found == null) return NotFound();
            return Ok(new { success = true, data = found });
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] TransferRequestDto dto)
        {
            if (dto == null) return BadRequest();
            if (string.IsNullOrWhiteSpace(dto.MovementNumber) && Request.Headers.TryGetValue("Idempotency-Key", out var key))
                dto = dto with { MovementNumber = key.ToString() };
            var movement = await _warehouseService.TransferStockAsync(dto, User?.Identity?.Name ?? "system");
            return Ok(new { success = true, data = movement });
        }
    }
}
