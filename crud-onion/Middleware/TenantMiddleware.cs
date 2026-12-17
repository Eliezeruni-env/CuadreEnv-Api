using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using System.Threading.Tasks;
using Onion.Common.Models;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Onion.DataAccess.Tenant;

namespace Onion.Controllers.Middleware
{
    // Middleware to ensure authenticated requests include a CompanyId claim
    // so multi-tenant scoping can be enforced centrally by the tenant provider and DbContext filters.
    public class TenantMiddleware
    {
        private readonly RequestDelegate _next;

        public TenantMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var user = context.User;
            var path = context.Request.Path.HasValue ? context.Request.Path.Value ?? string.Empty : string.Empty;
            var method = context.Request.Method ?? string.Empty;

            var normalizedPath = path.TrimEnd('/');

            if ((HttpMethods.IsPost(method) &&
                 (normalizedPath.Equals("/v1/company", StringComparison.OrdinalIgnoreCase) ||
                  normalizedPath.Equals("/company", StringComparison.OrdinalIgnoreCase))) ||
                normalizedPath.StartsWith("/auth", StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.EndsWith("/users/my-companies", StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.StartsWith("/v1/auth/", StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.Equals("/health", StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.Equals("/hc", StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            if (user?.Identity != null && user.Identity.IsAuthenticated)
            {
                var userIdClaim = user.FindFirst("sub") ?? user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier);
                _ = int.TryParse(userIdClaim?.Value, out var userId);
                var requestedCompanyId = ResolveCompanyId(context);

                if (userId <= 0)
                {
                    await WriteCompanyRequiredAsync(context);
                    return;
                }

                var claimCompanyId = ResolveClaimCompanyId(context);
                var headerCompanyId = ResolveHeaderCompanyId(context);
                if (claimCompanyId is > 0 && headerCompanyId is > 0 && claimCompanyId != headerCompanyId)
                {
                    await WriteForbiddenAsync(context);
                    return;
                }

                var resolvedCompanyId = claimCompanyId ?? requestedCompanyId;
                if (resolvedCompanyId is not > 0)
                {
                    try
                    {
                        var db = context.RequestServices.GetRequiredService<Onion.DataAccess.OnionDbContext>();
                        resolvedCompanyId = await db.Users.IgnoreQueryFilters().AsNoTracking()
                            .Where(x => x.Id == userId && x.Active && !x.IsDeleted)
                            .Select(x => x.CompanyId)
                            .FirstOrDefaultAsync(context.RequestAborted);
                    }

                    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        await WriteServiceUnavailableAsync(context);
                        return;
                    }
                }

                if (resolvedCompanyId is not > 0)
                {
                    await WriteCompanyRequiredAsync(context);
                    return;
                }

                bool hasCompanyAccess;
                try
                {
                    var membershipValidator = context.RequestServices.GetService<ITenantMembershipValidator>();
                    var db = context.RequestServices.GetRequiredService<Onion.DataAccess.OnionDbContext>();
                    hasCompanyAccess = membershipValidator is not null
                        ? await membershipValidator.HasActiveAccessAsync(userId, resolvedCompanyId.Value, context.RequestAborted)
                        : await db.UserCompanies.IgnoreQueryFilters().AsNoTracking().AnyAsync(x =>
                            x.UserId == userId &&
                            x.CompanyId == resolvedCompanyId.Value &&
                            x.Active &&
                            !x.IsDeleted,
                            context.RequestAborted);
                }
                catch (Exception)
                {
                    await WriteServiceUnavailableAsync(context);
                    return;
                }

                if (!hasCompanyAccess)
                {
                    await WriteForbiddenAsync(context);
                    return;
                }

                // The request tenant is now authoritative for CurrentUserService,
                // JwtTenantProvider and the EF global filters.
                context.Items["TenantCompanyId"] = resolvedCompanyId.Value;
            }

            await _next(context);
        }

        private static int? ResolveCompanyId(HttpContext context)
        {
            if (context.Items.TryGetValue("TenantCompanyId", out var itemValue) &&
                TryParseCompanyId(itemValue, out var itemCompanyId))
                return itemCompanyId;

            var headerValue = context.Request.Headers["X-Company-Id"].FirstOrDefault()
                ?? context.Request.Headers["x-company-id"].FirstOrDefault();
            if (TryParseCompanyId(headerValue, out var headerCompanyId))
                return headerCompanyId;

            var claimValue = context.User.FindFirst("company_id")?.Value
                ?? context.User.FindFirst("companyId")?.Value
                ?? context.User.FindFirst("CompanyId")?.Value;
            if (TryParseCompanyId(claimValue, out var claimCompanyId))
                return claimCompanyId;

            return null;
        }

        private static int? ResolveClaimCompanyId(HttpContext context)
        {
            var claimValue = context.User.FindFirst("tenant_id")?.Value
                ?? context.User.FindFirst("company_id")?.Value
                ?? context.User.FindFirst("companyId")?.Value
                ?? context.User.FindFirst("CompanyId")?.Value;
            return TryParseCompanyId(claimValue, out var companyId) ? companyId : null;
        }

        private static int? ResolveHeaderCompanyId(HttpContext context)
        {
            var headerValue = context.Request.Headers["X-Company-Id"].FirstOrDefault()
                ?? context.Request.Headers["x-company-id"].FirstOrDefault();
            return TryParseCompanyId(headerValue, out var companyId) ? companyId : null;
        }

        private static bool TryParseCompanyId(object? value, out int companyId)
        {
            return int.TryParse(value?.ToString(), out companyId) && companyId > 0;
        }

        private static async Task WriteForbiddenAsync(HttpContext context)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            var response = new
            {
                errorCode = "FORBIDDEN",
                message = "Acceso denegado: no tiene membresía activa en la empresa solicitada.",
            };
            await context.Response.WriteAsync(JsonSerializer.Serialize(response));
        }

        private static async Task WriteUnauthorizedAsync(HttpContext context, string message)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                errorCode = "UNAUTHORIZED",
                message
            }));
        }

        private static async Task WriteServiceUnavailableAsync(HttpContext context)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                errorCode = "TENANT_RESOLUTION_UNAVAILABLE",
                message = "No fue posible validar el contexto de empresa en este momento."
            }));
        }

        private static async Task WriteCompanyRequiredAsync(HttpContext context)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/json";
            var response = new
            {
                errorCode = "COMPANY_CONTEXT_REQUIRED",
                message = "Contexto de empresa no establecido. Seleccione una empresa o envíe un CompanyId válido.",
            };
            await context.Response.WriteAsync(JsonSerializer.Serialize(response));
        }
    }

    public static class TenantMiddlewareExtensions
    {
        public static IApplicationBuilder UseTenantValidation(this IApplicationBuilder app)
        {
            return app.UseMiddleware<TenantMiddleware>();
        }
    }
}
