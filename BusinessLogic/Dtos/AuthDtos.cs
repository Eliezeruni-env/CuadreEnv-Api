namespace Onion.BussinesLogic.Dtos
{
    // RegisterRequestDto extended with optional profile fields to allow richer registration
    // Registration request: companyId removed from required payload.
    // Optional CreateCompanyName allows creating a new company during signup.
    public record RegisterRequestDto(
        string Email,
        string Password,
        string? FirstName = null,
        string? LastName = null,
        string? PhoneNumber = null,
        string? UserName = null,
        string? CreateCompanyName = null
    );


    public record LoginRequestDto(string Email, string Password, string? DeviceId = null, string? Tenant = null);
    public record RefreshRequestDto(string RefreshToken, string? AccessToken = null);
    public record RevokeRequestDto(string RefreshToken);
    public record TokenResponseDto(string AccessToken, string RefreshToken, UserResponseDto? User = null);
    public record UserResponseDto(
        int Id,
        string Email,
        string Role = "Employee",
        List<string>? AllowedModules = null,
        bool CanAccessMobilePOS = true,
        bool CanOpenCashDrawer = false,
        bool CanConfigureFiscalReceipt = true,
        bool CanChangeThemeAndLanguage = true);

    public record SessionDto(string DeviceId, DateTime CreatedAt, DateTime? LastUsedAt, bool IsActive, DateTime Expires);
}
