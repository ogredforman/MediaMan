using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Core.Modules;
using MediaMan.Data;
using MediaMan.Server.LibraryApi;
using MediaMan.Torrents.Network;
using Microsoft.EntityFrameworkCore;

namespace MediaMan.Server.Torrents;

/// <summary>The contract's <c>VpnSettings</c>. The SOCKS5 password never leaves the server; only whether one is set.</summary>
public sealed record VpnSettings(
    string? Mode,
    string? InterfaceId,
    string? InterfaceName,
    string? SocksHost,
    int? SocksPort,
    string? SocksUsername,
    bool SocksPasswordSet,
    int LeakCheckIntervalSeconds,
    Uri LeakCheckUrl);

/// <summary>The contract's <c>VpnSettingsRequest</c>. <see cref="ToString"/> redacts the password (SPEC §9).</summary>
public sealed record VpnSettingsRequest(
    string? Mode,
    string? InterfaceId = null,
    string? SocksHost = null,
    int? SocksPort = null,
    string? SocksUsername = null,
    string? SocksPassword = null,
    int? LeakCheckIntervalSeconds = null,
    string? LeakCheckUrl = null)
{
    public override string ToString() =>
        $"VpnSettingsRequest {{ Mode = {Mode}, InterfaceId = {InterfaceId}, SocksHost = {SocksHost}, SocksPort = {SocksPort}, SocksUsername = {SocksUsername}, SocksPassword = {(SocksPassword is null ? "<keep>" : "***")} }}";
}

/// <summary>The contract's <c>NetworkInterface</c>.</summary>
public sealed record NetworkInterfaceDto(string Id, string Name, bool IsUp, IReadOnlyList<string> Addresses, bool LikelyVpn);

/// <summary>The leak-check endpoint in use (the <c>vpn.leakCheckUrl</c> Setting), read by <see cref="HttpPublicIpProbe"/> on every check.</summary>
public sealed class LeakCheckEndpoint
{
    private volatile Uri _url = HttpPublicIpProbe.DefaultEndpoint;

    public Uri Url
    {
        get => _url;
        set => _url = value;
    }
}

/// <summary>
/// Settings → Torrents and VPN (SPEC §7.8, §11): the single <see cref="VpnConfig"/> row (its SOCKS5 password is
/// encrypted at rest by the model's converter, ADR 0003), the leak-check URL, and the Superadmin-only opt-out.
/// </summary>
public sealed class VpnSettingsService(
    MediaManDbContext db,
    INetworkInterfaces interfaces,
    LeakCheckEndpoint leakCheck,
    IClock clock)
{
    public const string LeakCheckUrlKey = "vpn.leakCheckUrl";
    public const int MinLeakCheckIntervalSeconds = 60;
    public const int MaxLeakCheckIntervalSeconds = 86400;

    public async Task<VpnSettings> GetAsync(CancellationToken ct) =>
        ToDto(await db.VpnConfig.AsNoTracking().SingleOrDefaultAsync(ct));

    public IReadOnlyList<NetworkInterfaceDto> Interfaces() =>
        [.. interfaces.List().Select(a => new NetworkInterfaceDto(a.Id, a.Name, a.IsUp, [.. a.Addresses.Select(ip => ip.ToString())], VpnAdapterNames.LooksLikeVpn(a.Name, a.Description)))];

    /// <summary>Why <paramref name="request"/> can't be saved, keyed by field; empty when it can.</summary>
    public Dictionary<string, string[]> Validate(VpnSettingsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        switch (request.Mode)
        {
            case "interface":
                if (string.IsNullOrWhiteSpace(request.InterfaceId))
                {
                    errors["interfaceId"] = ["Choose the VPN's network interface."];
                }
                else if (!interfaces.List().Any(a => a.Id == request.InterfaceId))
                {
                    errors["interfaceId"] = ["That network interface isn't on this server. Connect the VPN, then choose its interface from the list."];
                }

                break;
            case "socks5":
                if (string.IsNullOrWhiteSpace(request.SocksHost) || request.SocksHost.Length > 253 || request.SocksHost.Any(char.IsWhiteSpace))
                {
                    errors["socksHost"] = ["Enter the SOCKS5 proxy's host name or IP address."];
                }

                if (request.SocksPort is not (>= 1 and <= 65535))
                {
                    errors["socksPort"] = ["Enter the SOCKS5 proxy's port, from 1 to 65535."];
                }

                if (request.SocksUsername?.Length > 255)
                {
                    errors["socksUsername"] = ["A SOCKS5 username can be at most 255 characters."];
                }

                if (request.SocksPassword?.Length > 255)
                {
                    errors["socksPassword"] = ["A SOCKS5 password can be at most 255 characters."];
                }

                break;
            case "noneAccepted":
                errors["mode"] = ["Only the Superadmin can run torrents without a VPN, from the opt-out in Settings → Torrents and VPN."];
                break;
            default:
                errors["mode"] = ["Choose a network interface or a SOCKS5 proxy."];
                break;
        }

        if (request.LeakCheckIntervalSeconds is < MinLeakCheckIntervalSeconds or > MaxLeakCheckIntervalSeconds)
        {
            errors["leakCheckIntervalSeconds"] = ["Check for leaks every 60 seconds to every 24 hours (86400 seconds)."];
        }

        if (request.LeakCheckUrl is { Length: > 0 } url && ParseLeakCheckUrl(url) is null)
        {
            errors["leakCheckUrl"] = ["Enter a full http or https address, or leave it empty to use https://api.ipify.org."];
        }

        return errors;
    }

    /// <summary>Saves a request <see cref="Validate"/> accepted. A different path forgets the addresses learned as exposed.</summary>
    public async Task<VpnSettings> SaveAsync(VpnSettingsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var config = await db.VpnConfig.SingleOrDefaultAsync(ct);
        if (config is null)
        {
            config = new VpnConfig { LeakCheckIntervalSeconds = VpnGate.DefaultLeakCheckIntervalSeconds };
            db.VpnConfig.Add(config);
        }

        var before = (config.Mode, config.InterfaceId, config.SocksHost, config.SocksPort);
        if (request.Mode == "interface")
        {
            config.Mode = VpnMode.Interface;
            config.InterfaceId = request.InterfaceId;
            // From the server's own list (Validate required the id there), never from the client.
            config.InterfaceName = interfaces.Get(request.InterfaceId!)?.Name;
        }
        else
        {
            config.Mode = VpnMode.Socks5;
            config.SocksHost = request.SocksHost;
            config.SocksPort = request.SocksPort;
            config.SocksUsername = string.IsNullOrEmpty(request.SocksUsername) ? null : request.SocksUsername;
            if (request.SocksPassword is not null)
            {
                config.SocksPassword = request.SocksPassword.Length == 0 ? null : request.SocksPassword;
            }
        }

        if (request.LeakCheckIntervalSeconds is { } interval)
        {
            config.LeakCheckIntervalSeconds = interval;
        }

        if (before != (config.Mode, config.InterfaceId, config.SocksHost, config.SocksPort))
        {
            // Learned against the old path: on a new VPN, a former exit could otherwise block it for good.
            await RemoveExposedIpsAsync(ct);
        }

        Uri? newUrl = null;
        if (request.LeakCheckUrl is { } url)
        {
            newUrl = url.Length == 0 ? HttpPublicIpProbe.DefaultEndpoint : ParseLeakCheckUrl(url)!;
            var setting = await db.Settings.SingleOrDefaultAsync(s => s.Key == LeakCheckUrlKey, ct);
            if (url.Length == 0)
            {
                if (setting is not null)
                {
                    db.Settings.Remove(setting);
                }
            }
            else if (setting is null)
            {
                db.Settings.Add(new Setting { Key = LeakCheckUrlKey, Value = newUrl.AbsoluteUri });
            }
            else
            {
                setting.Value = newUrl.AbsoluteUri;
            }
        }

        await db.SaveChangesAsync(ct);
        if (newUrl is not null)
        {
            leakCheck.Url = newUrl;
        }

        return ToDto(config);
    }

    /// <summary>Records the Superadmin's opt-out (SPEC §5): the engine runs unbound with no checks. Audited with <paramref name="userId"/>.</summary>
    public async Task<VpnSettings> OptOutAsync(Guid userId, CancellationToken ct)
    {
        var config = await db.VpnConfig.SingleOrDefaultAsync(ct);
        if (config is null)
        {
            config = new VpnConfig { LeakCheckIntervalSeconds = VpnGate.DefaultLeakCheckIntervalSeconds };
            db.VpnConfig.Add(config);
        }

        config.Mode = VpnMode.NoneAccepted;
        db.AuditEvents.Add(new AuditEvent { Id = Ids.New(clock), UserId = userId, Action = "vpn.opt_out", Target = "vpn", At = clock.UtcNow });
        await db.SaveChangesAsync(ct);
        return ToDto(config);
    }

    /// <summary>Forgets the addresses learned as exposed (SPEC §7.8), so a wrongly learned VPN exit stops blocking. Audited with <paramref name="userId"/>.</summary>
    public async Task ForgetExposedAsync(Guid userId, CancellationToken ct)
    {
        await RemoveExposedIpsAsync(ct);
        db.AuditEvents.Add(new AuditEvent { Id = Ids.New(clock), UserId = userId, Action = "vpn.exposed_forgotten", Target = "vpn", At = clock.UtcNow });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Loads the saved leak-check URL into <see cref="LeakCheckEndpoint"/>.</summary>
    public async Task LoadAsync(CancellationToken ct)
    {
        var stored = await db.Settings.AsNoTracking().Where(s => s.Key == LeakCheckUrlKey).Select(s => s.Value).SingleOrDefaultAsync(ct);
        leakCheck.Url = (stored is null ? null : ParseLeakCheckUrl(stored)) ?? HttpPublicIpProbe.DefaultEndpoint;
    }

    private async Task RemoveExposedIpsAsync(CancellationToken ct) =>
        db.Settings.RemoveRange(await db.Settings.Where(s => s.Key == VpnGate.ExposedIpsKey).ToListAsync(ct));

    private static Uri? ParseLeakCheckUrl(string value) =>
        value.Length <= 2000 && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && uri.Host.Length > 0
            ? uri
            : null;

    private VpnSettings ToDto(VpnConfig? config) => new(
        config is null ? null : Wire.Name(config.Mode),
        config?.InterfaceId,
        config?.InterfaceName,
        config?.SocksHost,
        config?.SocksPort,
        config?.SocksUsername,
        config?.SocksPassword is not null,
        config is { LeakCheckIntervalSeconds: > 0 } ? config.LeakCheckIntervalSeconds : VpnGate.DefaultLeakCheckIntervalSeconds,
        leakCheck.Url);
}

/// <summary>Loads the leak-check URL after the schema exists and before the VPN gate's first check.</summary>
public sealed class VpnSettingsLoader(IServiceScopeFactory scopes) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<VpnSettingsService>().LoadAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
