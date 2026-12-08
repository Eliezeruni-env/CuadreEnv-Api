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
    public class BankReconciliationController : ControllerBase
    {
        private readonly IBankReconciliationService _service;
        private readonly ILogger<BankReconciliationController> _logger;

        public BankReconciliationController(
            IBankReconciliationService service,
            ILogger<BankReconciliationController> logger)
        {
            _service = service;
            _logger = logger;
        }

        // GET /api/BankReconciliation/records
        [HttpGet("records")]
        public async Task<IActionResult> GetRecords(
            [FromQuery] string? bank = null,
            [FromQuery] string? status = null,
            [FromQuery] DateTime? fromDate = null,
            [FromQuery] DateTime? toDate = null,
            [FromQuery] string? search = null,
            CancellationToken ct = default)
        {
            var records = await _service.GetRecordsAsync(bank, status, fromDate, toDate, search, ct);
            return Ok(new { success = true, data = records });
        }

        // GET /api/BankReconciliation/stats
        [HttpGet("stats")]
        public async Task<IActionResult> GetStats(CancellationToken ct = default)
        {
            var stats = await _service.GetStatsAsync(ct);
            return Ok(new { success = true, data = stats });
        }

        // POST /api/BankReconciliation/{id}/reconcile
        [HttpPost("{id:int}/reconcile")]
        public async Task<IActionResult> Reconcile(int id, [FromBody] ReconcileTransferRequest request, CancellationToken ct = default)
        {
            var reconciled = await _service.ReconcileAsync(id, request, ct);
            return Ok(new { success = true, data = reconciled, message = "Transferencia conciliada exitosamente." });
        }

        // POST /api/BankReconciliation/{id}/discrepancy
        [HttpPost("{id:int}/discrepancy")]
        public async Task<IActionResult> MarkDiscrepancy(int id, [FromBody] MarkDiscrepancyRequest request, CancellationToken ct = default)
        {
            var discrepant = await _service.MarkDiscrepancyAsync(id, request, ct);
            return Ok(new { success = true, data = discrepant, message = "Discrepancia registrada correctamente." });
        }

        // POST /api/BankReconciliation/import-statement
        [HttpPost("import-statement")]
        public async Task<IActionResult> ImportStatement([FromBody] ImportStatementRequest request, CancellationToken ct = default)
        {
            var matchedCount = await _service.ImportStatementAsync(request, ct);
            return Ok(new { success = true, matchedCount, message = $"Se procesaron y cotejaron {matchedCount} transacciones del extracto." });
        }
    }
}
