using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Onion.BussinesLogic.Services.Abstract;
using Onion.Common.Authorization;

namespace Onion.Controllers;

[ApiController]
[Route("approvals")]
[Route("approval")]
[Route("[controller]")]
[Authorize]
public sealed class DeletionApprovalController : ControllerBase
{
    private readonly IDeletionApprovalService _service;
    public DeletionApprovalController(IDeletionApprovalService service) => _service = service;

    [HttpGet]
    [AuthorizeExactModule("admin-approvals")]
    public async Task<IActionResult> GetAll() => Ok(await _service.GetPendingAsync());

    [HttpGet("pending")]
    [AuthorizeExactModule("admin-approvals")]
    public async Task<IActionResult> Pending() => Ok(await _service.GetPendingAsync());

    [HttpPost("request")]
    public async Task<IActionResult> RequestDeletion([FromBody] DeletionApprovalCreateRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.EntityType) || request.EntityId <= 0)
            return BadRequest(Onion.Common.Models.ApiResponse<object>.Fail("Datos de solicitud inválidos."));
        var created = await _service.RequestAsync(request.EntityType.Trim(), request.EntityId, request.Reason);
        return Ok(Onion.Common.Models.ApiResponse<DeletionApprovalDto>.Ok(created, "Solicitud de aprobación registrada."));
    }

    [HttpPost("{id:int}/approve")]
    [AuthorizeExactModule("admin-approvals")]
    public async Task<IActionResult> Approve(int id, [FromBody] ApprovalReviewRequest? request) { await _service.ApproveAsync(id, request?.Notes); return Ok(); }

    [HttpPost("{id:int}/reject")]
    [AuthorizeExactModule("admin-approvals")]
    public async Task<IActionResult> Reject(int id, [FromBody] ApprovalReviewRequest? request) { await _service.RejectAsync(id, request?.Notes ?? request?.Reason); return Ok(); }

    public sealed record ApprovalReviewRequest(string? Notes = null, string? Reason = null);
    public sealed record DeletionApprovalCreateRequest(string EntityType, int EntityId, string? Reason = null, string? EntityCode = null);
}
