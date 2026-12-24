using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Optimisarr.Api.Diagnostics;
using Optimisarr.Api.Endpoints;
using Optimisarr.Api.Library;
using Optimisarr.Api.Metrics;
using Optimisarr.Api.Queue;
using Optimisarr.Api.Realtime;
using Optimisarr.Api.Replacement;
using Optimisarr.Api.Security;
using Optimisarr.Api.Stats;
using Optimisarr.Core.Domain;
using Optimisarr.Core.Library;
using Optimisarr.Core.Queue;
using Optimisarr.Core.Rules;
using Optimisarr.Core.Settings;
using Optimisarr.Core.Tools;
using Optimisarr.Core.Verification;
using Optimisarr.Data;

namespace Optimisarr.Api.Endpoints;

internal static class HealthEndpoints
{
    public static void MapHealthEndpoints(this WebApplication app, string? adminToken, string configDirectory)
    {
        app.MapGet("/api/health", () => Results.Ok(new
        {
            status = "healthy",
            service = "optimisarr",
            version = typeof(Program).Assembly.GetName().Version?.ToString(),
            checkedAt = DateTimeOffset.UtcNow
        }))
        .WithName("GetHealth");

        app.MapGet("/api/ready", async (
            OptimisarrDbContext db,
            ToolDetectionService tools,
            IHostEnvironment environment,
            CancellationToken cancellationToken) =>
        {
            var failures = new List<string>();
            if (!await db.Database.CanConnectAsync(cancellationToken))
            {
                failures.Add("database is unavailable");
            }

            foreach (var path in new[] { configDirectory, WorkPaths.Resolve(environment), TrashPaths.Resolve(environment) })
            {
                if (!Directory.Exists(path) || !PathAccessProbe.CanWrite(path))
                {
                    failures.Add($"required path is not writable: {path}");
                }
            }

            var unavailableTools = (await tools.DetectAsync(cancellationToken))
                .Where(tool => tool.Required && !tool.Available)
                .Select(tool => tool.Name)
                .ToList();
            if (unavailableTools.Count > 0)
            {
                failures.Add($"required tools unavailable: {string.Join(", ", unavailableTools)}");
            }

            return failures.Count == 0
                ? Results.Ok(new { status = "ready" })
                : Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: string.Join("; ", failures));
        })
        .WithName("GetReadiness");

        app.MapGet("/api/auth/status", () => Results.Ok(new
        {
            required = AdminTokenAuth.Required(adminToken)
        }))
        .WithName("GetAuthStatus");

        // Exchanges the admin token for a browser session, so the browser never has to keep the token.
        // A session cannot mint another one: the token itself must be presented.
        app.MapPost("/api/auth/session", (HttpContext context) =>
        {
            if (context.RequestServices.GetService<AdminSessions>() is not { } sessions)
            {
                return Results.NoContent();
            }
            if (AdminTokenAuth.SuppliedToken(context.Request) is null)
            {
                return ApiErrors.BadRequest("auth.tokenRequired", "Send the admin token to sign in.");
            }
            AdminTokenAuth.SetSessionCookie(context.Response, sessions, sessions.Create(), AdminTokenAuth.IsSecure(context.Request));
            return Results.NoContent();
        })
        .WithName("SignIn");

        app.MapDelete("/api/auth/session", (HttpContext context) =>
        {
            if (context.RequestServices.GetService<AdminSessions>() is { } sessions)
            {
                foreach (var (secure, name, id) in AdminTokenAuth.PresentedSessions(context.Request, sessions))
                {
                    sessions.Revoke(id);
                    AdminTokenAuth.ClearSessionCookie(context.Response, name, secure);
                }
            }
            return Results.NoContent();
        })
        .WithName("SignOut");

        app.MapSettingsEndpoints();

        app.MapSetupEndpoints(configDirectory);

        app.MapIntegrationEndpoints();
    }
}
