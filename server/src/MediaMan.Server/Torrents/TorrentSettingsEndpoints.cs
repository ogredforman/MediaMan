using MediaMan.Core;
using MediaMan.Data;
using MediaMan.Server.Endpoints;
using MediaMan.Server.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;

namespace MediaMan.Server.Torrents;

/// <summary>Settings → Torrents and VPN and the VPN status (SPEC §7.8, §8 torrents, §11).</summary>
public static class TorrentSettingsEndpoints
{
    public static IEndpointRouteBuilder MapTorrentSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/vpn/status", (VpnGate gate) => TypedResults.Ok(gate.Current)).RequiresPermission(PermissionMetadata.Authenticated);
        app.MapPost("/vpn/leak-check", (VpnGate gate) =>
            {
                gate.RequestCheck();
                return TypedResults.Accepted((string?)null, gate.Current);
            })
            .RequiresPermission(Permissions.SettingsManage);
        app.MapDelete("/vpn/exposed-addresses", async (HttpContext http, VpnSettingsService vpn, VpnGate gate, CancellationToken ct) =>
            {
                var user = http.Features.Get<CurrentUser>() ?? throw new InvalidOperationException("Forgetting the exposed addresses needs the signed-in Superadmin.");
                await vpn.ForgetExposedAsync(user.UserId, ct);
                gate.RequestCheck();
                return TypedResults.Accepted((string?)null, gate.Current);
            })
            .RequiresPermission(PermissionMetadata.Superadmin);

        app.MapGet("/settings/vpn", async (VpnSettingsService vpn, CancellationToken ct) => TypedResults.Ok(await vpn.GetAsync(ct)))
            .RequiresPermission(Permissions.SettingsManage);
        app.MapPut("/settings/vpn", SetVpnAsync).RequiresPermission(Permissions.SettingsManage);
        app.MapPut("/settings/vpn/opt-out", async (HttpContext http, VpnSettingsService vpn, CancellationToken ct) =>
            {
                var user = http.Features.Get<CurrentUser>() ?? throw new InvalidOperationException("The opt-out needs the signed-in Superadmin.");
                return TypedResults.Ok(await vpn.OptOutAsync(user.UserId, ct));
            })
            .RequiresPermission(PermissionMetadata.Superadmin);
        app.MapGet("/settings/vpn/interfaces", (VpnSettingsService vpn) => TypedResults.Ok(vpn.Interfaces()))
            .RequiresPermission(Permissions.SettingsManage);

        app.MapGet("/settings/torrents", async (MediaManDbContext db, CancellationToken ct) => TypedResults.Ok(await TorrentSettings.LoadAsync(db, ct)))
            .RequiresPermission(Permissions.SettingsManage);
        app.MapPut("/settings/torrents", SetTorrentsAsync).RequiresPermission(Permissions.SettingsManage);
        return app;
    }

    private static async Task<Results<Ok<VpnSettings>, ValidationProblem>> SetVpnAsync(
        VpnSettingsRequest request, VpnSettingsService vpn, VpnGate gate, CancellationToken ct)
    {
        var errors = vpn.Validate(request);
        if (errors.Count > 0)
        {
            return Invalid(errors, "The VPN settings can't be saved.", "Check the VPN settings.", "Fix the marked fields, then save.");
        }

        var saved = await vpn.SaveAsync(request, ct);
        gate.RequestCheck(); // a new path or a shorter interval applies now, not after the old interval
        return TypedResults.Ok(saved);
    }

    private static async Task<Results<Ok<TorrentSettings>, ValidationProblem>> SetTorrentsAsync(
        TorrentSettings request, MediaManDbContext db, VpnGate gate, CancellationToken ct)
    {
        var errors = request.Problems();
        if (errors.Count > 0)
        {
            return Invalid(errors, "The torrent settings can't be saved.", "Check the torrent settings.", "Fix the marked limits, then save.");
        }

        await request.SaveAsync(db, ct);
        await gate.ApplySpeedLimitsAsync(ct);
        return TypedResults.Ok(request);
    }

    private static ValidationProblem Invalid(Dictionary<string, string[]> errors, string detail, string title, string action) =>
        TypedResults.ValidationProblem(errors, detail, title: title, extensions: new Dictionary<string, object?>
        {
            [Problems.CodeKey] = "bad_request",
            [Problems.ActionKey] = action,
        });
}
