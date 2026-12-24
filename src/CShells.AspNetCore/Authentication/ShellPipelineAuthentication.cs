using CShells.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace CShells.AspNetCore.Authentication;

/// <summary>
/// Adds <c>UseAuthentication</c>/<c>UseAuthorization</c> at the head of a per-shell pipeline
/// when that shell registered its own authentication schemes.
/// </summary>
/// <remarks>
/// Shell feature middleware (and any <c>[Authorize]</c> endpoints it fronts) runs inside
/// <c>MapShells()</c>, which is often composed before the host's own authentication
/// middleware. Without this step, <c>HttpContext.User</c> is still anonymous when that
/// middleware runs. Shells that never called <c>AddAuthentication</c> are left unchanged.
/// </remarks>
internal static class ShellPipelineAuthentication
{
    public static bool IsConfigured(IServiceProvider services)
    {
        var schemes = services.GetService<IAuthenticationSchemeProvider>();
        if (schemes is null || schemes is ShellAuthenticationSchemeProvider)
            return false;

        return schemes.GetAllSchemesAsync().GetAwaiter().GetResult().Any();
    }

    public static void Add(IApplicationBuilder app)
    {
        app.UseAuthentication();

        var policies = app.ApplicationServices.GetService<IAuthorizationPolicyProvider>();
        if (policies is not null && policies is not ShellAuthorizationPolicyProvider)
            app.UseAuthorization();
    }
}
