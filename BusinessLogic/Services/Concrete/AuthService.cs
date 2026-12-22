using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Onion.BussinesLogic.Dtos;
using Onion.BussinesLogic.Services.Abstract;
using Onion.Common.Exceptions;
using Onion.DataAccess.Repositories.Concrete;
using Onion.Domain.Users;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;

// BCrypt.Net-Next required (install package in BusinessLogic project)
namespace Onion.BussinesLogic.Services.Concrete
{
    public class AuthService : IAuthService
    {
        private readonly IUnitOfWork _uow;
        private readonly IConfiguration _config;
        private readonly Microsoft.Extensions.Logging.ILogger<AuthService> _logger;
        private readonly IUserService _userService;
        private readonly ICompanyService _companyService;
        private readonly TimeSpan _accessTokenLifetime;
        private readonly TimeSpan _refreshTokenLifetime;
        private readonly TimeSpan _revokedRetention;
        private readonly IHostEnvironment _env;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly Onion.DataAccess.OnionDbContext _db;

        // Dummy BCrypt hash used to equalize response time when tenant/user does not exist (anti-enumeration).
        private const string DummyBcryptHash = "$2a$10$N9qo8uLOickgx2ZMRZoMyeIjZAgcfl7p92ldGxad68LJZdL17lhWy";
        private const int MaxFailedLoginAttempts = 5;
        private static readonly TimeSpan LoginLockoutDuration = TimeSpan.FromMinutes(15);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, LoginAttemptState> FailedLoginAttempts = new(StringComparer.OrdinalIgnoreCase);

        private sealed record LoginAttemptState(int Count, DateTime WindowExpiresUtc, DateTime? LockedUntilUtc);

        public AuthService(IUnitOfWork uow, IConfiguration config, Microsoft.Extensions.Logging.ILogger<AuthService> logger, IUserService userService, ICompanyService companyService, IHostEnvironment env, IHttpContextAccessor httpContextAccessor, IHttpClientFactory httpClientFactory, Onion.DataAccess.OnionDbContext db)
        {
            _uow = uow ?? throw new ArgumentNullException(nameof(uow));
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _logger = logger;
            _userService = userService ?? throw new ArgumentNullException(nameof(userService));
            _companyService = companyService ?? throw new ArgumentNullException(nameof(companyService));
            _env = env ?? throw new ArgumentNullException(nameof(env));
            _httpContextAccessor = httpContextAccessor ?? throw new ArgumentNullException(nameof(httpContextAccessor));
            _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
            _db = db ?? throw new ArgumentNullException(nameof(db));

            // Load token lifetimes from configuration (environment variables recommended)
            // Jwt:AccessTokenLifetimeMinutes (int) - default 30
            // Jwt:RefreshTokenLifetimeDays (int) - default 14
            var accessMinutes = 30;
            var accessCfg = _config["Jwt:AccessTokenLifetimeMinutes"];
            if (!string.IsNullOrWhiteSpace(accessCfg) && int.TryParse(accessCfg, out var parsedAccess))
                accessMinutes = parsedAccess;

            var refreshDays = 14;
            var refreshCfg = _config["Jwt:RefreshTokenLifetimeDays"];
            if (!string.IsNullOrWhiteSpace(refreshCfg) && int.TryParse(refreshCfg, out var parsedRefresh))
                refreshDays = parsedRefresh;

            _accessTokenLifetime = TimeSpan.FromMinutes(accessMinutes);
            _refreshTokenLifetime = TimeSpan.FromDays(refreshDays);

            var revokeRetentionDays = 30;
            var retentionCfg = _config["Security:RevokeRetentionDays"];
            if (!string.IsNullOrWhiteSpace(retentionCfg) && int.TryParse(retentionCfg, out var parsedRetention))
                revokeRetentionDays = parsedRetention;

            _revokedRetention = TimeSpan.FromDays(revokeRetentionDays);
        }

        public async Task<TokenResponseDto> SwitchCompanyAsync(int userId, int companyId, string? deviceId = null)
        {
            if (userId <= 0 || companyId <= 0)
                throw new ArgumentException("A valid user and company are required.");

            var user = await _uow.Users.GetByIdUnscopedAsync(userId)
                ?? throw new CustomException(new Onion.Common.Models.Error { Code = "USER_NOT_FOUND", Message = "User not found.", Language = "EN" });

            var membership = await _db.UserCompanies.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(x => x.UserId == userId && x.CompanyId == companyId && x.Active && !x.IsDeleted);

            var companyExists = await _db.Companies.IgnoreQueryFilters()
                .AnyAsync(x => x.Id == companyId && x.Active && !x.IsDeleted);

            if (!companyExists)
                throw new CustomException(new Onion.Common.Models.Error { Code = "COMPANY_NOT_FOUND", Message = "Empresa no encontrada.", Language = "ES" });

            // Regla multi-tenant: el usuario debe poseer registro explícito, activo y no eliminado en UserCompanies
            if (membership is null && !user.IsSuperUser)
            {
                throw new CustomException(new Onion.Common.Models.Error
                {
                    Code = "FORBIDDEN",
                    Message = "No posee una membresía activa asignada en la empresa solicitada.",
                    Language = "ES"
                });
            }

            var previousAmbientCompanyId = Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId;
            try
            {
                Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId = companyId;
                user.CompanyId = companyId;
                _uow.Users.Update(user);
                await _uow.SaveChangesAsync();

                var modules = await GetAllowedModulesAsync(user);
                var (access, refresh) = await LoginWithTokensAsync(user, deviceId, modules);
                return new TokenResponseDto(access, refresh, ToUserResponse(user, modules));
            }
            finally
            {
                Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId = previousAmbientCompanyId;
            }
        }

        public async Task<UserResponseDto> RegisterAsync(RegisterRequestDto request)
        {
            if (request is null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.Email)) throw new ArgumentException("Email is required", nameof(request.Email));
            if (string.IsNullOrWhiteSpace(request.Password)) throw new ArgumentException("Password is required", nameof(request.Password));

            // Defensive: ensure repositories available
            if (_uow == null) throw new InvalidOperationException("UnitOfWork is not available (DI configuration issue).");
            if (_uow.Users == null) throw new InvalidOperationException("Users repository is not available on UnitOfWork (DI or UnitOfWork initialization issue).");

            var normalizedEmail = request.Email.Trim().ToLowerInvariant();
            var exists = await _uow.Users.ExistsByEmailAsync(normalizedEmail);
            if (exists)
                throw new CustomException(new Onion.Common.Models.Error { Code = "DUPLICATE_EMAIL", Message = "Email already registered", Language = "EN" });

            // Hash password using BCrypt
            string hash = BCrypt.Net.BCrypt.HashPassword(request.Password);

            var user = new User
            {
                Email = normalizedEmail,
                PasswordHash = hash,
                FirstName = request.FirstName ?? string.Empty,
                LastName = request.LastName ?? string.Empty,
                Identification = string.Empty,
                Gender = "M",
                PhoneNumber = request.PhoneNumber ?? string.Empty,
                UserName = string.IsNullOrWhiteSpace(request.UserName) ? normalizedEmail : request.UserName,
                BirthDate = DateTime.MinValue,
                CompanyId = null,
                Role = "Employee"
            };

            var previousAmbientCompanyId = Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId;
            await using var transaction = await _uow.BeginTransactionAsync();
            try
            {
                // Registration is an onboarding operation. The newly created company is
                // the temporary tenant until the transaction is committed.
                if (!string.IsNullOrWhiteSpace(request.CreateCompanyName))
                {
                    var createReq = new Onion.BussinesLogic.Dtos.CreateCompanyRequest
                    {
                        Name = request.CreateCompanyName.Trim(),
                        Address = null,
                        Phone = null
                    };

                    var companyCreated = await _companyService.CreateAsync(createReq);
                    user.CompanyId = companyCreated.Id;
                    user.Role = "Admin";
                    Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId = companyCreated.Id;
                }

                // UserService remains the single authority for user validation and persistence.
                var created = await _userService.CreateAsync(user);
                await transaction.CommitAsync();

                _logger?.LogInformation("Registered user {Email} (Id: {Id}, CompanyId: {CompanyId})", created.Email, created.Id, created.CompanyId);
                created.PasswordHash = string.Empty;
                return ToUserResponse(created, new[] { "*" });
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
            finally
            {
                Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId = previousAmbientCompanyId;
            }
        }

        public async Task<TokenResponseDto> LoginAsync(LoginRequestDto request)
        {
            if (request is null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.Email)) throw new ArgumentException("Email is required", nameof(request.Email));
            if (string.IsNullOrWhiteSpace(request.Password)) throw new ArgumentException("Password is required", nameof(request.Password));
            if (string.IsNullOrWhiteSpace(request.Tenant))
                throw InvalidLoginCredentials();

            var normalizedEmail = request.Email.Trim().ToLowerInvariant();
            var normalizedTenantKey = request.Tenant.Trim().ToLowerInvariant().Replace("-", string.Empty).Replace(" ", string.Empty);
            var lockoutKey = $"{normalizedTenantKey}:{normalizedEmail}";
            var nowUtc = DateTime.UtcNow;

            if (IsLoginLockedOut(lockoutKey, nowUtc))
            {
                _logger?.LogWarning("Login blocked by temporary lockout for {Email} in tenant {Tenant}", normalizedEmail, normalizedTenantKey);
                throw new CustomException(new Onion.Common.Models.Error
                {
                    Code = "TOO_MANY_LOGIN_ATTEMPTS",
                    Message = "Demasiados intentos fallidos. Intenta nuevamente en unos minutos.",
                    Language = "ES"
                });
            }

            var tenant = await ResolveLoginTenantAsync(request.Tenant);
            var user = tenant is null
                ? null
                : await _db.Users
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.Email == normalizedEmail &&
                                              x.CompanyId == tenant.Id);
            if (user == null || !user.Active || user.IsDeleted)
            {
                // Run dummy BCrypt verification to avoid timing-based tenant/email enumeration.
                try { _ = BCrypt.Net.BCrypt.Verify(request.Password, DummyBcryptHash); } catch { }
                RegisterFailedLoginAttempt(lockoutKey, nowUtc);
                _logger?.LogWarning("Login failed for {Email}: user/tenant invalid or inactive", normalizedEmail);
                throw InvalidLoginCredentials();
            }

            // Diagnostic logging: record hash metadata to help debug verification failures (no raw password logged)
            try
            {
                var storedPreview = (user.PasswordHash ?? string.Empty);
                var preview = storedPreview.Length > 10 ? storedPreview.Substring(0, 10) : storedPreview;
                _logger?.LogDebug("Login attempt for {Email}: userId={UserId}, storedHashLen={Len}, storedHashPrefix={Prefix}", normalizedEmail, user.Id, storedPreview.Length, preview);
            }
            catch { /* ignore logging errors */ }

            // Verify password: detect format explicitly (bcrypt preferred), then fallback to legacy SHA256 hex
            var verified = false;
            var isLegacySha256 = false;
            var stored = user.PasswordHash ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(stored))
            {
                if (stored.StartsWith("$2a$") || stored.StartsWith("$2b$") || stored.StartsWith("$2y$"))
                {
                    try
                    {
                        verified = BCrypt.Net.BCrypt.Verify(request.Password, stored);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "BCrypt.Verify threw for user {Id}", user.Id);
                    }
                }
                else if (System.Text.RegularExpressions.Regex.IsMatch(stored, "^[0-9a-f]{64}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    using var sha = System.Security.Cryptography.SHA256.Create();
                    var pwdBytes = System.Text.Encoding.UTF8.GetBytes(request.Password);
                    var hash = sha.ComputeHash(pwdBytes);
                    var hex = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
                    if (string.Equals(stored, hex, StringComparison.OrdinalIgnoreCase))
                    {
                        verified = true;
                        isLegacySha256 = true;
                    }
                }
                // Plain-text password hashes and shared fallback passwords are intentionally not accepted.
            }

            // If password verification failed, reject credentials
            if (!verified)
            {
                RegisterFailedLoginAttempt(lockoutKey, nowUtc);
                _logger?.LogWarning("Login failed for {Email}: invalid password", normalizedEmail);
                throw InvalidLoginCredentials();
            }

            // Enforce active membership in the requested tenant BEFORE updating login metadata or issuing tokens.
            // Return the same generic error so missing membership cannot be used as a credential oracle.
            var hasActiveTenantMembership = user.IsSuperUser || await _db.UserCompanies
                .IgnoreQueryFilters()
                .AsNoTracking()
                .AnyAsync(x => x.UserId == user.Id &&
                               x.CompanyId == tenant!.Id &&
                               x.Active &&
                               !x.IsDeleted);
            if (!hasActiveTenantMembership)
            {
                RegisterFailedLoginAttempt(lockoutKey, nowUtc);
                _logger?.LogWarning("Login rejected for {Email} (Id: {UserId}): no active membership in tenant {TenantId}", normalizedEmail, user.Id, tenant!.Id);
                throw InvalidLoginCredentials();
            }

            FailedLoginAttempts.TryRemove(lockoutKey, out _);

            var previousAmbientCompanyId = Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId;
            try
            {
                Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId = tenant!.Id;

                if (isLegacySha256)
                {
                    user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.Password);
                }

                user.LastLoginIp = GetClientIp();
                user.LastLoginAt = DateTime.UtcNow;
                // Login is intentionally unscoped before the JWT exists. Update only
                // authentication metadata; normal tenant-protected updates remain enforced.
                _uow.Users.UpdateLoginMetadata(user);
                await _db.SaveChangesAsync();

                _logger?.LogInformation("User {Email} (Id: {Id}) logged in successfully", normalizedEmail, user.Id);
                _ = ReportLoginToUsmAsync(user);
                var modules = await GetAllowedModulesAsync(user);
                var (access, refresh) = await LoginWithTokensAsync(user, request.DeviceId, modules);
                return new TokenResponseDto(access, refresh, ToUserResponse(user, modules));
            }

            finally
            {
                Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId = previousAmbientCompanyId;
            }
        }

        private static bool IsLoginLockedOut(string key, DateTime nowUtc)
        {
            if (!FailedLoginAttempts.TryGetValue(key, out var state))
                return false;

            if (state.LockedUntilUtc.HasValue && state.LockedUntilUtc.Value > nowUtc)
                return true;

            if (state.WindowExpiresUtc <= nowUtc)
                FailedLoginAttempts.TryRemove(key, out _);

            return false;
        }

        private static void RegisterFailedLoginAttempt(string key, DateTime nowUtc)
        {
            FailedLoginAttempts.AddOrUpdate(
                key,
                _ => new LoginAttemptState(1, nowUtc.Add(LoginLockoutDuration), null),
                (_, current) =>
                {
                    if (current.WindowExpiresUtc <= nowUtc && (!current.LockedUntilUtc.HasValue || current.LockedUntilUtc.Value <= nowUtc))
                    {
                        return new LoginAttemptState(1, nowUtc.Add(LoginLockoutDuration), null);
                    }

                    var nextCount = current.Count + 1;
                    DateTime? lockedUntil = nextCount >= MaxFailedLoginAttempts
                        ? nowUtc.Add(LoginLockoutDuration)
                        : current.LockedUntilUtc;
                    return new LoginAttemptState(nextCount, nowUtc.Add(LoginLockoutDuration), lockedUntil);
                });
        }

        private async Task<Onion.Domain.Company?> ResolveLoginTenantAsync(string tenantIdentifier)
        {
            var identifier = tenantIdentifier.Trim();
            if (int.TryParse(identifier, out var tenantId) && tenantId > 0)
            {
                var byId = await _db.Companies.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == tenantId && c.Active && !c.IsDeleted);
                if (byId is not null)
                    return byId;
            }

            var normalized = identifier.ToLowerInvariant();
            var normalizedRnc = normalized.Replace("-", string.Empty).Replace(" ", string.Empty);
            return await _db.Companies.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(c => c.Active && !c.IsDeleted &&
                    (c.Name.ToLower() == normalized ||
                     (c.Rnc != null &&
                      (c.Rnc.ToLower() == normalized ||
                       c.Rnc.Replace("-", "").Replace(" ", "").ToLower() == normalizedRnc))));
        }

        private static CustomException InvalidLoginCredentials() =>
            new(new Onion.Common.Models.Error
            {
                Code = "INVALID_CREDENTIALS",
                Message = "Invalid tenant, email or password.",
                Language = "EN"
            });

        private string GetClientIp()
        {
            var request = _httpContextAccessor.HttpContext?.Request;
            var forwarded = request?.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',')[0].Trim();
            return forwarded
                ?? request?.Headers["X-Real-IP"].FirstOrDefault()
                ?? _httpContextAccessor.HttpContext?.Connection.RemoteIpAddress?.ToString()
                ?? "127.0.0.1";
        }

        // New methods for tokens
        public async Task<(string accessToken, string refreshToken)> LoginWithTokensAsync(
            User user,
            string? deviceId = null,
            IReadOnlyCollection<string>? modules = null)
        {
            if (user == null) throw new ArgumentNullException(nameof(user));

            // Validar que la empresa actual del usuario posea membresía activa y no eliminada en UserCompanies
            var activeMembership = user.CompanyId is > 0
                ? await _db.UserCompanies.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(x => x.UserId == user.Id && x.CompanyId == user.CompanyId.Value && x.Active && !x.IsDeleted)
                : null;

            if (activeMembership is null && !user.IsSuperUser)
            {
                var defaultMembership = await _db.UserCompanies.IgnoreQueryFilters().AsNoTracking()
                    .Where(x => x.UserId == user.Id && x.Active && !x.IsDeleted)
                    .OrderByDescending(x => x.IsDefault)
                    .ThenBy(x => x.Id)
                    .FirstOrDefaultAsync();

                if (defaultMembership is not null)
                {
                    user.CompanyId = defaultMembership.CompanyId;
                    _uow.Users.Update(user);
                    await _uow.SaveChangesAsync();
                }
                else
                {
                    throw new CustomException(new Onion.Common.Models.Error
                    {
                        Code = "NO_ACTIVE_MEMBERSHIP",
                        Message = "El usuario no posee membresías activas asignadas a ninguna empresa.",
                        Language = "ES"
                    });
                }
            }
            if (user.CompanyId is not > 0 && !user.IsSuperUser)
                throw new TenantRequiredException("A valid active company is required to issue a refresh token.");

            // Cleanup old revoked tokens on login activity to keep table bounded
            await CleanupExpiredRevokedTokensAsync();

            modules ??= await GetAllowedModulesAsync(user);
            var access = GenerateJwtToken(user, deviceId, modules);
            var refresh = GenerateRefreshToken();

            // Ensure device id exists
            var effectiveDeviceId = string.IsNullOrWhiteSpace(deviceId) ? Guid.NewGuid().ToString() : deviceId;

            // Revoke any existing active tokens for this user+device (one active token per device)
            var existing = await _uow.RefreshTokens.FindAsync(x => x.UserId == user.Id && x.DeviceId == effectiveDeviceId && !x.IsRevoked);
            foreach (var ex in existing)
            {
                ex.IsRevoked = true;
                _uow.RefreshTokens.Update(ex);
            }

            // Store only the hash of the refresh token for security. Keep Token column
            // populated for backwards compatibility but prefer TokenHash for lookups.
            var rt = new Onion.Domain.Users.RefreshToken
            {
                UserId = user.Id,
                CompanyId = user.CompanyId.Value,
                Token = string.Empty, // avoid storing plaintext
                TokenHash = ComputeSha256Hash(refresh),
                Expires = DateTime.UtcNow.Add(_refreshTokenLifetime),
                IsRevoked = false,
                DeviceId = effectiveDeviceId,
                LastUsedAt = DateTime.UtcNow
            };

            await _uow.RefreshTokens.AddAsync(rt);
            await _uow.SaveChangesAsync();

            return (access, refresh);
        }

        public async Task<TokenResponseDto> RefreshTokenAsync(RefreshRequestDto request)
        {
            if (request is null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.RefreshToken)) throw new ArgumentException("Refresh token is required", nameof(request.RefreshToken));

            // Prefer matching by stored TokenHash. Fall back to legacy Token column for older rows.
            var incomingHash = ComputeSha256Hash(request.RefreshToken);
            var rtList = await _uow.RefreshTokens.FindAsync(x => (x.TokenHash != null && x.TokenHash == incomingHash) || x.Token == request.RefreshToken);
            var refresh = rtList.FirstOrDefault();
            if (refresh == null)
            {
                // Detect refresh token reuse: attacker presenting an old token that was previously rotated.
                var reused = await _uow.RefreshTokens.FindAsync(x => x.ReplacedByToken != null && x.ReplacedByToken == incomingHash);
                var reusedToken = reused.FirstOrDefault();
                if (reusedToken != null)
                {
                    // Revoke all sessions for this user and surface a clear error.
                    await RevokeAllTokensAsync(reusedToken.UserId);
                    _logger?.LogWarning("Refresh token reuse detected for user {UserId}", reusedToken.UserId);
                    throw new CustomException(new Onion.Common.Models.Error { Code = "TOKEN_REUSE", Message = "Refresh token reuse detected. All sessions revoked.", Language = "EN" });
                }

                throw new CustomException(new Onion.Common.Models.Error { Code = "INVALID_TOKEN", Message = "Refresh token is invalid or expired", Language = "EN" });
            }

            // Cleanup old revoked tokens during refresh flow as well
            await CleanupExpiredRevokedTokensAsync();

            if (refresh.IsRevoked || refresh.Expires <= DateTime.UtcNow)
                
                throw new CustomException(new Onion.Common.Models.Error { Code = "INVALID_TOKEN", Message = "Refresh token is invalid or expired", Language = "EN" });

            // Load user
            // Refresh is an unauthenticated endpoint, so the tenant query filter
            // cannot be used until the user is loaded and the new JWT is issued.
            var user = await _uow.Users.GetByIdUnscopedAsync(refresh.UserId) ?? throw new CustomException(new Onion.Common.Models.Error { Code = "INVALID_TOKEN", Message = "User not found", Language = "EN" });

            // Regla multi-tenant estricta: verificar membresía activa y no eliminada en UserCompanies
            var hasMembership = refresh.CompanyId > 0 && (
                await _db.UserCompanies.IgnoreQueryFilters().AsNoTracking()
                    .AnyAsync(x => x.UserId == user.Id && x.CompanyId == refresh.CompanyId && x.Active && !x.IsDeleted) ||
                user.IsSuperUser);

            if (!hasMembership)
            {
                refresh.IsRevoked = true;
                _uow.RefreshTokens.Update(refresh);
                await _uow.SaveChangesAsync();
                _logger?.LogWarning("Refresh token rejected: user {UserId} lacks active membership in company {CompanyId}", user.Id, refresh.CompanyId);
                throw new CustomException(new Onion.Common.Models.Error
                {
                    Code = "COMPANY_ACCESS_DENIED",
                    Message = "No posee una membresía activa asignada en la empresa del token solicitado.",
                    Language = "ES"
                });
            }

            if (!user.Active || user.IsDeleted)
                throw new CustomException(new Onion.Common.Models.Error { Code = "ACCOUNT_SUSPENDED", Message = "Su cuenta se encuentra suspendida o deshabilitada. Comuníquese con la administración de CuadreEnv.", Language = "ES" });

            var activeCompanyId = refresh.CompanyId;
            var companyActive = await _db.Companies.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(x => x.Id == activeCompanyId && x.Active && !x.IsDeleted);
            if (!companyActive)
                throw new CustomException(new Onion.Common.Models.Error { Code = "COMPANY_ACCESS_DENIED", Message = "The refresh token company is inactive.", Language = "EN" });
            user.CompanyId = activeCompanyId;

            var previousAmbientCompanyId = Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId;
            try
            {
                if (activeCompanyId > 0)
                {
                    Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId = activeCompanyId;
                }

                // Revoke old and mark rotation. Record replacement token hash for auditability.
                refresh.IsRevoked = true;
                refresh.LastUsedAt = DateTime.UtcNow;
                var newRefresh = GenerateRefreshToken();
                refresh.ReplacedByToken = ComputeSha256Hash(newRefresh);
                _uow.RefreshTokens.Update(refresh);

                // Issue new pair and carry device id forward
                var modules = await GetAllowedModulesAsync(user);
                var newAccess = GenerateJwtToken(user, refresh.DeviceId, modules);

                var newRt = new Onion.Domain.Users.RefreshToken
                {
                    UserId = user.Id,
                    CompanyId = activeCompanyId,
                    Token = string.Empty,
                    TokenHash = ComputeSha256Hash(newRefresh),
                    Expires = DateTime.UtcNow.Add(_refreshTokenLifetime),
                    IsRevoked = false,
                    DeviceId = refresh.DeviceId,
                    LastUsedAt = DateTime.UtcNow
                };

                await _uow.RefreshTokens.AddAsync(newRt);
                await _uow.SaveChangesAsync();

                return new TokenResponseDto(newAccess, newRefresh, ToUserResponse(user, modules));
            }
            finally
            {
                Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId = previousAmbientCompanyId;
            }
        }

        public async Task RevokeTokenAsync(RevokeRequestDto request)
        {
            if (request is null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.RefreshToken)) throw new ArgumentException("Refresh token is required", nameof(request.RefreshToken));

            var incomingHash = ComputeSha256Hash(request.RefreshToken);
            var rt = await _uow.RefreshTokens.FindAsync(x => (x.TokenHash != null && x.TokenHash == incomingHash) || x.Token == request.RefreshToken);
            var refresh = rt.FirstOrDefault();
            if (refresh == null) return; // nothing to do

            // Mark token revoked. Optionally, we could revoke all tokens for the same device/user.
            refresh.IsRevoked = true;
            refresh.LastUsedAt = DateTime.UtcNow;
            _uow.RefreshTokens.Update(refresh);
            await _uow.SaveChangesAsync();

            // Opportunistic cleanup
            await CleanupExpiredRevokedTokensAsync();
        }

        public async Task RevokeAllTokensAsync(int userId)
        {
            var list = await _uow.RefreshTokens.FindAsync(x => x.UserId == userId && !x.IsRevoked);
            foreach (var t in list)
            {
                t.IsRevoked = true;
                _uow.RefreshTokens.Update(t);
            }
            await _uow.SaveChangesAsync();
        }

        public async Task RevokeUserTenantTokensAsync(int userId, int companyId)
        {
            var list = await _uow.RefreshTokens.FindAsync(x => x.UserId == userId && x.CompanyId == companyId && !x.IsRevoked);
            foreach (var t in list)
            {
                t.IsRevoked = true;
                t.LastUsedAt = DateTime.UtcNow;
                _uow.RefreshTokens.Update(t);
            }
            await _uow.SaveChangesAsync();
            _logger?.LogInformation("Revoked all refresh tokens for user {UserId} in company {CompanyId}", userId, companyId);
        }

        public async Task<TokenResponseDto> IssueTokensForUserAsync(int userId, string? deviceId = null)
        {
            // This method is used immediately after assigning a company, before
            // the caller has a JWT containing the new CompanyId claim.
            var user = await _uow.Users.GetByIdUnscopedAsync(userId) ?? throw new CustomException(new Onion.Common.Models.Error { Code = "NOT_FOUND", Message = "User not found", Language = "EN" });
            var modules = await GetAllowedModulesAsync(user);
            var (access, refresh) = await LoginWithTokensAsync(user, deviceId, modules);
            return new TokenResponseDto(access, refresh, ToUserResponse(user, modules));
        }

        public async Task<IEnumerable<Onion.BussinesLogic.Dtos.SessionDto>> ListSessionsAsync(int userId)
        {
            var list = await _uow.RefreshTokens.FindAsync(x => x.UserId == userId);
            var now = DateTime.UtcNow;
            var result = new List<Onion.BussinesLogic.Dtos.SessionDto>();
            foreach (var t in list)
            {
                var isActive = !t.IsRevoked && t.Expires > now;
                result.Add(new Onion.BussinesLogic.Dtos.SessionDto(t.DeviceId ?? string.Empty, t.CreationDate, t.LastUsedAt, isActive, t.Expires));
            }
            return result;
        }

        public async Task RevokeSessionAsync(int userId, string deviceId)
        {
            var list = await _uow.RefreshTokens.FindAsync(x => x.UserId == userId && x.DeviceId == deviceId && !x.IsRevoked);
            foreach (var t in list)
            {
                t.IsRevoked = true;
                t.LastUsedAt = DateTime.UtcNow;
                _uow.RefreshTokens.Update(t);
            }
            await _uow.SaveChangesAsync();
        }

        public async Task RevokeAllExceptCurrentAsync(int userId, string currentDeviceId)
        {
            var list = await _uow.RefreshTokens.FindAsync(x => x.UserId == userId && !x.IsRevoked && x.DeviceId != currentDeviceId);
            foreach (var t in list)
            {
                t.IsRevoked = true;
                t.LastUsedAt = DateTime.UtcNow;
                _uow.RefreshTokens.Update(t);
            }
            await _uow.SaveChangesAsync();
        }

        private string GenerateRefreshToken()
        {
            return Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        }

        private async Task CleanupExpiredRevokedTokensAsync()
        {
            try
            {
                var cutoff = DateTime.UtcNow.Subtract(_revokedRetention);
                var old = await _uow.RefreshTokens.FindAsync(x => x.IsRevoked && x.Expires < cutoff);
                var removed = 0;
                foreach (var t in old)
                {
                    _uow.RefreshTokens.Remove(t);
                    removed++;
                }
                if (removed > 0)
                {
                    await _uow.SaveChangesAsync();
                    _logger?.LogInformation("Cleaned up {Count} old revoked refresh tokens", removed);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to cleanup expired revoked refresh tokens");
            }
        }

        private static string ComputeSha256Hash(string raw)
        {
            using var sha = SHA256.Create();
            var bytes = System.Text.Encoding.UTF8.GetBytes(raw);
            var hash = sha.ComputeHash(bytes);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        private async Task ReportLoginToUsmAsync(User user)
        {
            try
            {
                var httpContext = _httpContextAccessor.HttpContext;
                var clientIp = GetClientIp();
                var userAgent = httpContext?.Request.Headers["User-Agent"].ToString() ?? "Unknown";
                var baseUrl = _config["Usm:BaseUrl"] ?? "http://localhost:3000";
                var path = _config["Usm:LoginSyncPath"] ?? "api/users/login-sync";
                var url = $"{baseUrl.TrimEnd('/')}/{path.TrimStart('/')}";
                var payload = new
                {
                    userId = user.Id,
                    email = user.Email,
                    ipAddress = clientIp,
                    userAgent,
                    companyId = user.CompanyId
                };

                var client = _httpClientFactory.CreateClient("Usm");
                client.Timeout = TimeSpan.FromSeconds(3);
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = JsonContent.Create(payload)
                };
                request.Headers.Accept.ParseAdd("application/json");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode)
                    _logger?.LogWarning("USM login synchronization returned HTTP {StatusCode} for user {UserId}", (int)response.StatusCode, user.Id);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("No se pudo sincronizar IP con USM: {Message}", ex.Message);
            }
        }

        private async Task<IReadOnlyCollection<string>> GetAllowedModulesAsync(User user)
        {
            if (string.Equals(user.AllowedModulesJson?.Trim(), "[]", StringComparison.Ordinal))
            {
                return Array.Empty<string>();
            }

            if (!string.IsNullOrWhiteSpace(user.AllowedModulesJson))
            {
                var explicitModules = Onion.Common.Authorization.ModuleCodes.FromClaimPreservingIds(user.AllowedModulesJson);
                if (explicitModules.Count > 0)
                {
                    var list = explicitModules.ToList();
                    return list;
                }
            }

            if (user.IsSuperUser ||
                string.Equals(user.Role, "SuperAdmin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(user.Role, "Admin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(user.Role, "Owner", StringComparison.OrdinalIgnoreCase))
            {
                return new[] { "*" };
            }

            return Array.Empty<string>();
        }

        private static UserResponseDto ToUserResponse(User user, IReadOnlyCollection<string> modules) =>
            new(
                user.Id,
                user.Email ?? string.Empty,
                user.Role ?? "Employee",
                modules.ToList(),
                user.CanAccessMobilePOS,
                user.CanOpenCashDrawer,
                user.CanConfigureFiscalReceipt,
                user.CanChangeThemeAndLanguage);

        private string GenerateJwtToken(User user, string? deviceId = null, IReadOnlyCollection<string>? modules = null)
        {
            var key = _config["Jwt:Key"];
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new InvalidOperationException("Jwt:Key not configured. Set configuration or environment variable 'Jwt:Key' before generating tokens.");
            }
            var issuer = _config["Jwt:Issuer"] ?? string.Empty;
            var audience = _config["Jwt:Audience"] ?? string.Empty;

            var claims = new List<Claim>
            {
                new(System.Security.Claims.ClaimTypes.NameIdentifier, user.Id.ToString()),
                new("sub", user.Id.ToString()),
                new("userId", user.Id.ToString()),
                new("user_id", user.Id.ToString()),
                new(System.Security.Claims.ClaimTypes.Email, user.Email ?? string.Empty),
                new(System.Security.Claims.ClaimTypes.Role, user.Role ?? "Employee"),
                new("role", user.Role ?? "Employee"),
                new("name", $"{user.FirstName} {user.LastName}".Trim()),
                new("username", user.UserName ?? user.Email ?? string.Empty)
            };

            if (user.CompanyId is > 0)
            {
                claims.Add(new System.Security.Claims.Claim("tenant_id", user.CompanyId.Value.ToString()));
                claims.Add(new System.Security.Claims.Claim("companyId", user.CompanyId.Value.ToString()));
                claims.Add(new System.Security.Claims.Claim("CompanyId", user.CompanyId.Value.ToString()));
                claims.Add(new System.Security.Claims.Claim("company_id", user.CompanyId.Value.ToString()));
            }

            claims.Add(new Claim("canAccessMobilePOS", user.CanAccessMobilePOS.ToString().ToLowerInvariant()));
            claims.Add(new Claim("canOpenCashDrawer", user.CanOpenCashDrawer.ToString().ToLowerInvariant()));
            claims.Add(new Claim("canConfigureFiscalReceipt", user.CanConfigureFiscalReceipt.ToString().ToLowerInvariant()));
            claims.Add(new Claim("canChangeThemeAndLanguage", user.CanChangeThemeAndLanguage.ToString().ToLowerInvariant()));

            if (user.IsSuperUser)
                claims.Add(new System.Security.Claims.Claim("isSuperUser", "true"));
            var assignedModules = modules ?? Array.Empty<string>();
            var modulesValue = JsonSerializer.Serialize(assignedModules);
            claims.Add(new Claim("modules", modulesValue));
            claims.Add(new Claim("allowed_modules", modulesValue));
            claims.Add(new Claim("allowedModules", modulesValue));
            foreach (var module in assignedModules)
                claims.Add(new Claim("module", module));
            var isAdminUser = user.IsSuperUser ||
                string.Equals(user.Role, "SuperAdmin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(user.Role, "Admin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(user.Role, "Administrador", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(user.Role, "Owner", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(user.Role, "Dueño", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(user.Role, "Dueno", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(user.Role, "Gerente", StringComparison.OrdinalIgnoreCase);

            if (isAdminUser)
            {
                claims.Add(new Claim("permissions", "*"));
                if (assignedModules.Contains("*") && !claims.Any(c => c.Type == "module" && c.Value == "*"))
                    claims.Add(new Claim("module", "*"));
            }
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                claims.Add(new System.Security.Claims.Claim("DeviceId", deviceId));
            }

            var keyBytes = System.Text.Encoding.UTF8.GetBytes(key);
            var creds = new Microsoft.IdentityModel.Tokens.SigningCredentials(new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(keyBytes), Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256);

            var token = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
                issuer: issuer,
                audience: audience,
                claims: claims,
                expires: DateTime.UtcNow.Add(_accessTokenLifetime),
                signingCredentials: creds);

            return new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(token);
        }
    }
}
