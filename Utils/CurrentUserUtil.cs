using System.Security.Claims;

namespace apiplatform.Utils;

/// <summary>Shared extraction of an authenticated default/admin username.</summary>
public static class CurrentUserUtil
{
    public static string? CurrentUsername(ClaimsPrincipal? principal)
    {
        var (username, role) = ConfigUtil.GetUsernameAndRoleFromClaims(principal?.Identity as ClaimsIdentity);
        return role is ConfigUtil.JWT_DEFAULT_ROLE or ConfigUtil.JWT_ADMIN_ROLE ? username : null;
    }
}
