using System.Security.Claims;
using HamptonHawksPlantSales.Core.Interfaces;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace HamptonHawksPlantSales.Api.Configuration;

/// <summary>
/// Re-checks the signed-in user on every request so that disabling a user or
/// changing their roles takes effect immediately instead of when the 12-hour
/// cookie finally expires. One cheap primary-key lookup per request.
/// </summary>
public static class CookiePrincipalValidator
{
    /// <summary>Claim carrying <see cref="IUserService.GetSessionStampAsync"/> from login.</summary>
    public const string SessionStampClaim = "hh:session-stamp";

    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var idString = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(idString, out var userId))
        {
            await RejectAsync(context);
            return;
        }

        var users = context.HttpContext.RequestServices.GetRequiredService<IUserService>();
        var user = await users.GetByIdAsync(userId);

        if (user is null || !user.IsActive)
        {
            await RejectAsync(context);
            return;
        }

        // A password reset must end sessions signed in with the old password. A cookie
        // issued before this claim existed carries none: it stays valid, and is given the
        // current stamp (and renewed) on its next request, so from then on a reset ends it
        // too. Without that, a sliding-expiry cookie in daily use would never get one.
        var cookieStamp = context.Principal!.FindFirstValue(SessionStampClaim);
        var currentStamp = await users.GetSessionStampAsync(userId);
        if (cookieStamp is not null
            && !string.Equals(cookieStamp, currentStamp, StringComparison.Ordinal))
        {
            await RejectAsync(context);
            return;
        }
        if (cookieStamp is null && currentStamp is not null && context.Principal.Identity is ClaimsIdentity identity)
        {
            identity.AddClaim(new Claim(SessionStampClaim, currentStamp));
            context.ReplacePrincipal(context.Principal);
            context.ShouldRenew = true;
        }

        // Roles in the cookie must match the roles on record; a mismatch means an
        // admin changed them, so force a fresh login rather than honouring stale claims.
        var cookieRoles = context.Principal!.FindAll(ClaimTypes.Role)
            .Select(c => c.Value)
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToArray();
        var currentRoles = user.Roles
            .Select(r => r.ToString())
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToArray();

        if (!cookieRoles.SequenceEqual(currentRoles, StringComparer.Ordinal))
            await RejectAsync(context);
    }

    private static async Task RejectAsync(CookieValidatePrincipalContext context)
    {
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }
}
