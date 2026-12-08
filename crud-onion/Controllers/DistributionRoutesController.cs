using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Onion.BussinesLogic.Dtos;
using Onion.BussinesLogic.Services.Abstract;
using Onion.Common.Authorization;

namespace Onion.Controllers
{
    [Authorize]
    [AuthorizeModule("sales")]
    [Route("api/[controller]")]
    [Route("[controller]")]
    [ApiController]
    public class DistributionRoutesController : ControllerBase
    {
        private readonly IDistributionRouteService _service;
        private readonly ILogger<DistributionRoutesController> _logger;

        public DistributionRoutesController(
            IDistributionRouteService service,
            ILogger<DistributionRoutesController> logger)
        {
            _service = service;
            _logger = logger;
        }

        // GET /api/DistributionRoutes
        [HttpGet]
        public async Task<IActionResult> GetRoutes(
            [FromQuery] string? status = null,
            [FromQuery] string? search = null,
            [FromQuery] DateTime? date = null,
            CancellationToken ct = default)
        {
            var routes = await _service.GetRoutesAsync(status, search, date, ct);
            return Ok(new { success = true, data = routes });
        }

        // GET /api/DistributionRoutes/{id}
        [HttpGet("{id:int}")]
        public async Task<IActionResult> GetRouteById(int id, CancellationToken ct = default)
        {
            var route = await _service.GetRouteByIdAsync(id, ct);
            if (route == null) return NotFound(new { success = false, message = $"Ruta {id} no encontrada." });
            return Ok(new { success = true, data = route });
        }

        // POST /api/DistributionRoutes
        [HttpPost]
        public async Task<IActionResult> CreateRoute([FromBody] CreateDistributionRouteRequest request, CancellationToken ct = default)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.RouteName))
                return BadRequest(new { success = false, message = "El nombre de la ruta es requerido." });

            var created = await _service.CreateRouteAsync(request, ct);
            return CreatedAtAction(nameof(GetRouteById), new { id = created.Id }, new { success = true, data = created });
        }

        // POST /api/DistributionRoutes/{id}/load-items
        [HttpPost("{id:int}/load-items")]
        public async Task<IActionResult> LoadItems(int id, [FromBody] LoadRouteItemsRequest request, CancellationToken ct = default)
        {
            var updated = await _service.LoadItemsAsync(id, request, ct);
            return Ok(new { success = true, data = updated, message = "Mercancía cargada al camión exitosamente." });
        }

        // POST /api/DistributionRoutes/{id}/sale
        [HttpPost("{id:int}/sale")]
        public async Task<IActionResult> RegisterSale(int id, [FromBody] MobileRouteSaleRequest request, CancellationToken ct = default)
        {
            var updated = await _service.RegisterMobileSaleAsync(id, request, ct);
            return Ok(new { success = true, data = updated, message = "Venta en ruta registrada exitosamente." });
        }

        // POST /api/DistributionRoutes/{id}/liquidate
        [HttpPost("{id:int}/liquidate")]
        public async Task<IActionResult> Liquidate(int id, [FromBody] LiquidateRouteRequest request, CancellationToken ct = default)
        {
            var liquidated = await _service.LiquidateRouteAsync(id, request, ct);
            return Ok(new { success = true, data = liquidated, message = "Ruta liquidada exitosamente." });
        }
    }
}
