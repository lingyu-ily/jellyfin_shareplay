using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace Jellyfin.Plugin.SharePlay.Middleware;

/// <summary>
/// Registers SharePlay middleware into Jellyfin's ASP.NET Core request pipeline.
/// </summary>
public sealed class SharePlayPipelineStartupFilter : IStartupFilter
{
    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<SharePlayAccessGuardMiddleware>();
            app.UseMiddleware<SharePlayWebInjectionMiddleware>();
            next(app);
        };
    }
}
