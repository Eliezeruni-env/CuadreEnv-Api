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
    [AuthorizeModule("audit")]
    [Route("api/[controller]")]
    [Route("[controller]")]
    [ApiController]
    public class FraudGuardianController : ControllerBase
    {
        private readonly IFraudGuardianService _service;
        private readonly ILogger<FraudGuardianController> _logger;

        public FraudGuardianController(
            IFraudGuardianService service,
            ILogger<FraudGuardianController> logger)
        {
            _service = service;
            _logger = logger;
        }

        // GET /api/FraudGuardian/alerts
        [HttpGet("alerts")]
        public async Task<IActionResult> GetAlerts([FromQuery] string? tab = "all", CancellationToken ct = default)
        {
            var alerts = await _service.GetAlertsAsync(tab, ct);
            return Ok(new { success = true, data = alerts });
        }

        // GET /api/FraudGuardian/cashier-scores
        [HttpGet("cashier-scores")]
        public async Task<IActionResult> GetCashierScores(CancellationToken ct = default)
        {
            var scores = await _service.GetCashierScoresAsync(ct);
            return Ok(new { success = true, data = scores });
        }

        // POST /api/FraudGuardian/alerts
        [HttpPost("alerts")]
        public async Task<IActionResult> CreateIncident([FromBody] CreateIncidentRequest request, CancellationToken ct = default)
        {
            var created = await _service.CreateIncidentAsync(request, ct);
            return Ok(new { success = true, data = created, message = "Incidencia forense registrada." });
        }

        // POST /api/FraudGuardian/alerts/{id}/resolve
        [HttpPost("alerts/{id}/resolve")]
        public async Task<IActionResult> ResolveIncident(string id, [FromBody] ResolveIncidentRequest request, CancellationToken ct = default)
        {
            var resolved = await _service.ResolveIncidentAsync(id, request, ct);
            return Ok(new { success = true, data = resolved, message = "Incidencia revisada y resuelta correctamente." });
        }

        // POST /api/FraudGuardian/alerts/{id}/dismiss
        [HttpPost("alerts/{id}/dismiss")]
        public async Task<IActionResult> DismissIncident(string id, [FromBody] DismissIncidentRequest request, CancellationToken ct = default)
        {
            var dismissed = await _service.DismissIncidentAsync(id, request, ct);
            return Ok(new { success = true, data = dismissed, message = "Incidencia descartada como justificada." });
        }
    }
}
