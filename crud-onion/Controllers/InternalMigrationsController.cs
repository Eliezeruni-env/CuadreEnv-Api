using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Onion.Common.Models;
using Onion.DataAccess;

namespace Onion.Controllers;

[Route("internal/migrations")]
[ApiController]
public sealed class InternalMigrationsController : ControllerBase
{
    private readonly OnionDbContext _db;
    private readonly ILogger<InternalMigrationsController> _logger;

    public InternalMigrationsController(OnionDbContext db, ILogger<InternalMigrationsController> logger)
    {
        _db = db;
        _logger = logger;
    }

    [HttpPost("apply")]
    public async Task<IActionResult> ApplyMigrations(CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("Applying pending EF Core migrations through internal endpoint");
            await _db.Database.MigrateAsync(cancellationToken);
            return Ok(ApiResponse<object>.Ok(
                new { pending = Array.Empty<string>() },
                "Migrations applied successfully"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply EF Core migrations");
            return StatusCode(StatusCodes.Status500InternalServerError,
                ApiResponse<object>.Fail(
                    "Database migration failed.",
                    new[] { "MIGRATION_FAILED" },
                    StatusCodes.Status500InternalServerError,
                    "MIGRATION_FAILED"));
        }
    }

    [HttpPost("ensure-schema")]
    public IActionResult EnsureSchema()
    {
        return StatusCode(StatusCodes.Status410Gone,
            ApiResponse<object>.Fail(
                "Legacy runtime schema compatibility is disabled. Apply EF Core migrations instead.",
                new[] { "LEGACY_SCHEMA_DISABLED" },
                StatusCodes.Status410Gone,
                "LEGACY_SCHEMA_DISABLED"));
    }

    [HttpGet("pending")]
    public IActionResult GetPending()
    {
        try
        {
            var pending = _db.Database.GetPendingMigrations().ToArray();
            return Ok(ApiResponse<object>.Ok(new { pending }));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to enumerate pending EF Core migrations");
            return StatusCode(StatusCodes.Status500InternalServerError,
                ApiResponse<object>.Fail(
                    "Unable to read pending migrations.",
                    new[] { "MIGRATION_STATUS_FAILED" },
                    StatusCodes.Status500InternalServerError,
                    "MIGRATION_STATUS_FAILED"));
        }
    }
}
