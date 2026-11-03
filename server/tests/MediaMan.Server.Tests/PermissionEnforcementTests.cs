using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions.Execution;
using MediaMan.Auth;
using MediaMan.Data;
using MediaMan.Fakes;
using MediaMan.Server.Endpoints;
using MediaMan.Server.Tests.Conformance;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MediaMan.Server.Tests;

/// <summary>
/// The table-driven permission test (SPEC §5, §9, §12): every mapped route, in the default and the dev configuration, enforces the
/// permission it declares. Unauthenticated routes stay open; every other route refuses a missing, forged or expired
/// token, a revoked session and a disabled user with 401, a user without the permission with 403, and lets a user
/// holding exactly that permission through. Superadmin routes refuse everyone else, even with every permission. A
/// session that must set a password gets 403 everywhere but the few routes that let it (SPEC §7.11).
/// </summary>
public sealed partial class PermissionEnforcementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mediaman-tests", Guid.NewGuid().ToString("N"));

    public PermissionEnforcementTests() => Directory.CreateDirectory(Path.Combine(_root, "Media"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_route_enforces_its_permission()
    {
        await using var factory = new MediaManFactory();

        await AssertEveryRouteAsync(factory);
    }

    [Fact]
    public async Task Every_route_enforces_its_permission_in_the_dev_configuration()
    {
        // Auto sign-in is off, so the dev configuration enforces permissions like any other.
        await using var factory = new MediaManFactory("Development", new Dictionary<string, string>
        {
            ["MediaMan:Dev:MediaPath"] = Path.Combine(_root, "Media"),
        });

        await AssertEveryRouteAsync(factory);
    }

    [Fact]
    public async Task Every_route_enforces_its_permission_with_the_web_ui_served()
    {
        // The UI is middleware, not routes (PLAN 2.5.2b): serving it maps nothing and opens nothing.
        var web = Path.Combine(_root, "web");
        Directory.CreateDirectory(web);
        await File.WriteAllTextAsync(Path.Combine(web, "index.html"), "<!doctype html>", Ct);
        await using var plain = new MediaManFactory();
        await using var factory = new MediaManFactory(settings: new Dictionary<string, string> { ["MediaMan:Web:RootPath"] = web });

        (await ContractCoverageTests.MappedRoutesAsync(factory)).Should().BeEquivalentTo(await ContractCoverageTests.MappedRoutesAsync(plain));
        await AssertEveryRouteAsync(factory);
    }

    private static async Task AssertEveryRouteAsync(MediaManFactory factory)
    {
        var routes = await ContractCoverageTests.MappedRoutesAsync(factory);
        routes.Should().Contain(r => r.Permission == PermissionMetadata.None)
            .And.Contain(r => r.Permission == PermissionMetadata.Authenticated)
            .And.Contain(r => r.Permission == PermissionMetadata.Superadmin)
            .And.Contain(r => r.DuringPasswordChange)
            .And.Contain(r => r.Permission != PermissionMetadata.None && r.Permission != PermissionMetadata.Authenticated);
        routes.Where(r => r.DuringPasswordChange).Select(r => $"{r.Method} {r.Path}").Should()
            .BeEquivalentTo("GET /account", "PUT /account/password", "POST /auth/logout");

        var outsider = await factory.CreateUserAsync(Ct);
        var revoked = await factory.CreateUserAsync(Ct, [.. MediaMan.Core.Permissions.All]);
        var disabled = await factory.CreateUserAsync(Ct, [.. MediaMan.Core.Permissions.All]);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SessionService>().RevokeAsync(revoked.SessionId, Ct);
            var db = scope.ServiceProvider.GetRequiredService<MediaManDbContext>();
            var user = await db.Users.SingleAsync(u => u.Id == disabled.UserId, Ct);
            user.Disabled = true;
            await db.SaveChangesAsync(Ct);
        }

        var everything = await factory.CreateUserAsync(Ct, [.. MediaMan.Core.Permissions.All]);
        var owner = await SignInSuperadminAsync(factory);
        var mustChange = await CreateMustChangeUserAsync(factory);

        var expired = ExpiredToken(factory, outsider);
        var forged = ForgedToken(outsider);
        var holders = new ConcurrentDictionary<string, Task<TestUser>>();

        routes.Should().Contain(r => r.SignedUrl).And.Contain(r => r.SessionUrl);
        var signer = factory.Services.GetRequiredService<UrlSigner>();
        var installKey = factory.Services.GetRequiredService<InstallKey>().Derive(InstallKey.ArtworkUrls);
        var expiredSigner = new UrlSigner(installKey, new FakeClock(DateTimeOffset.UtcNow - TimeSpan.FromDays(3)));
        var foreignSigner = new UrlSigner(new byte[InstallKey.SizeBytes], new FakeClock(DateTimeOffset.UtcNow));

        // In parallel: one route at a time takes seconds per configuration, and each route is checked on its own anyway.
        // Takes the chain the last assertion left for reuse, so the workers don't all inherit and share it.
        _ = AssertionChain.GetOrCreate();
        await Parallel.ForEachAsync(routes, Ct, async (mapped, _) =>
        {
            var (method, template, permission, signedUrl, sessionUrl, duringPasswordChange) = mapped;
            var path = RouteParameter().Replace(template, _ => Guid.NewGuid().ToString());
            var route = $"{method} {template}";

            if (signedUrl)
            {
                // A signed URL stands in for a token; any other signature counts as no token at all.
                var signed = signer.Sign(path);
                var otherPath = RouteParameter().Replace(template, _ => Guid.NewGuid().ToString());
                using (var allowed = await SendAsync(factory, method, signed, token: null))
                {
                    allowed.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized, $"{route} with a signed URL");
                    allowed.StatusCode.Should().NotBe(HttpStatusCode.Forbidden, $"{route} with a signed URL");
                }

                await AssertProblemAsync(factory, method, otherPath + signed[path.Length..], null, HttpStatusCode.Unauthorized, "auth.required", $"{route} signed for another path");
                await AssertProblemAsync(factory, method, signed[..^1] + (signed[^1] == 'A' ? 'B' : 'A'), null, HttpStatusCode.Unauthorized, "auth.required", $"{route} with a tampered signature");
                await AssertProblemAsync(factory, method, expiredSigner.Sign(path), null, HttpStatusCode.Unauthorized, "auth.required", $"{route} with an expired signature");
                await AssertProblemAsync(factory, method, foreignSigner.Sign(path), null, HttpStatusCode.Unauthorized, "auth.required", $"{route} signed with another key");
            }

            if (sessionUrl)
            {
                // A session-signed URL counts as that session's token: live session, enabled user, and the permission.
                var sessionHolder = await holders.GetOrAdd(permission!, p => factory.CreateUserAsync(Ct, p));

                var signed = signer.SignForSession(path, sessionHolder.SessionId);
                var otherPath = RouteParameter().Replace(template, _ => Guid.NewGuid().ToString());
                await AssertAllowedAsync(factory, method, signed, token: null, $"{route} with a session-signed URL");
                await AssertProblemAsync(factory, method, signer.Sign(path), null, HttpStatusCode.Unauthorized, "auth.required", $"{route} with an unbound signature");
                await AssertProblemAsync(factory, method, otherPath + signed[path.Length..], null, HttpStatusCode.Unauthorized, "auth.required", $"{route} session-signed for another path");
                await AssertProblemAsync(factory, method, signed[..^1] + (signed[^1] == 'A' ? 'B' : 'A'), null, HttpStatusCode.Unauthorized, "auth.required", $"{route} with a tampered session signature");
                await AssertProblemAsync(factory, method, expiredSigner.SignForSession(path, sessionHolder.SessionId), null, HttpStatusCode.Unauthorized, "auth.required", $"{route} with an expired session signature");
                await AssertProblemAsync(factory, method, foreignSigner.SignForSession(path, sessionHolder.SessionId), null, HttpStatusCode.Unauthorized, "auth.required", $"{route} session-signed with another key");
                await AssertProblemAsync(factory, method, signer.SignForSession(path, revoked.SessionId), null, HttpStatusCode.Unauthorized, "auth.session_expired", $"{route} session-signed for a revoked session");
                await AssertProblemAsync(factory, method, signer.SignForSession(path, disabled.SessionId), null, HttpStatusCode.Unauthorized, "auth.session_expired", $"{route} session-signed for a disabled user");
                await AssertProblemAsync(factory, method, signer.SignForSession(path, Guid.CreateVersion7()), null, HttpStatusCode.Unauthorized, "auth.session_expired", $"{route} session-signed for an unknown session");
                await AssertProblemAsync(factory, method, signer.SignForSession(path, outsider.SessionId), null, HttpStatusCode.Forbidden, "auth.forbidden", $"{route} session-signed for a user without '{permission}'");
                await AssertProblemAsync(factory, method, signer.SignForSession(path, mustChange.SessionId), null, HttpStatusCode.Forbidden, "auth.password_change_required", $"{route} session-signed for a session that must set a password");
            }

            if (permission == PermissionMetadata.None)
            {
                using var open = await SendAsync(factory, method, path, token: null);
                open.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized, $"{route} is unauthenticated");
                open.StatusCode.Should().NotBe(HttpStatusCode.Forbidden, $"{route} is unauthenticated");
                return;
            }

            await AssertProblemAsync(factory, method, path, null, HttpStatusCode.Unauthorized, "auth.required", $"{route} without a token");
            await AssertProblemAsync(factory, method, path, "not-a-token", HttpStatusCode.Unauthorized, "auth.required", $"{route} with a malformed token");
            await AssertProblemAsync(factory, method, path, forged, HttpStatusCode.Unauthorized, "auth.required", $"{route} with a forged token");
            await AssertProblemAsync(factory, method, path, expired, HttpStatusCode.Unauthorized, "auth.required", $"{route} with an expired token");
            await AssertProblemAsync(factory, method, path, revoked.AccessToken, HttpStatusCode.Unauthorized, "auth.session_expired", $"{route} with a revoked session");
            await AssertProblemAsync(factory, method, path, disabled.AccessToken, HttpStatusCode.Unauthorized, "auth.session_expired", $"{route} as a disabled user");

            if (duringPasswordChange)
            {
                // A fresh session each time: one of these routes is sign-out.
                await AssertAllowedAsync(factory, method, path, (await CreateMustChangeUserAsync(factory)).AccessToken, $"{route} while the password must be set");
            }
            else
            {
                await AssertProblemAsync(factory, method, path, mustChange.AccessToken, HttpStatusCode.Forbidden, "auth.password_change_required", $"{route} while the password must be set");
            }

            if (permission == PermissionMetadata.Superadmin)
            {
                await AssertProblemAsync(factory, method, path, outsider.AccessToken, HttpStatusCode.Forbidden, "auth.forbidden", $"{route} as a user with no permissions");
                await AssertProblemAsync(factory, method, path, everything.AccessToken, HttpStatusCode.Forbidden, "auth.forbidden", $"{route} as a non-Superadmin with every permission");
                await AssertAllowedAsync(factory, method, path, owner.AccessToken, $"{route} as the Superadmin");
                return;
            }

            if (permission == PermissionMetadata.Authenticated)
            {
                // A fresh user each time: one of these routes is sign-out, which ends the session it's called with.
                var anyone = await factory.CreateUserAsync(Ct);
                await AssertAllowedAsync(factory, method, path, anyone.AccessToken, $"{route} as any signed-in user");
                return;
            }

            await AssertProblemAsync(factory, method, path, outsider.AccessToken, HttpStatusCode.Forbidden, "auth.forbidden", $"{route} without '{permission}'");
            var holder = await holders.GetOrAdd(permission!, p => factory.CreateUserAsync(Ct, p));

            await AssertAllowedAsync(factory, method, path, holder.AccessToken, $"{route} with only '{permission}'");
        });
    }

    private static async Task AssertProblemAsync(
        MediaManFactory factory, string method, string path, string? token, HttpStatusCode status, string code, string because)
    {
        using var response = await SendAsync(factory, method, path, token);

        response.StatusCode.Should().Be(status, because);
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        body.RootElement.GetProperty("code").GetString().Should().Be(code, because);
        body.RootElement.GetProperty("action").GetString().Should().NotBeNullOrWhiteSpace(because);
        if (status == HttpStatusCode.Unauthorized)
        {
            response.Headers.WwwAuthenticate.Should().ContainSingle(h => h.Scheme == "Bearer", because);
        }
    }

    private static async Task AssertAllowedAsync(MediaManFactory factory, string method, string path, string? token, string because)
    {
        using var response = await SendAsync(factory, method, path, token);

        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized, because);
        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden, because);
    }

    /// <summary>Sends an empty JSON body to anything but GET; reads only the headers, since <c>/events</c> never ends.</summary>
    private static async Task<HttpResponseMessage> SendAsync(MediaManFactory factory, string method, string path, string? token)
    {
        using var client = CreateClient(factory);
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (method != "GET")
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
    }

    /// <summary>The routes are checked in parallel, and the factory keeps its clients in a list that isn't thread-safe.</summary>
    private static HttpClient CreateClient(MediaManFactory factory)
    {
        lock (factory)
        {
            return factory.CreateClient();
        }
    }

    private static async Task<TestUser> SignInSuperadminAsync(MediaManFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        // Whoever the Superadmin is: the dev configuration seeds its own.
        var superadminId = await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Users
            .Where(u => u.IsSuperadmin).Select(u => u.Id).SingleAsync(Ct);
        var tokens = await scope.ServiceProvider.GetRequiredService<SessionService>().StartAsync(superadminId, "Test", Ct);
        var claims = (await scope.ServiceProvider.GetRequiredService<AccessTokens>().ValidateAsync(tokens.AccessToken))!;
        return new TestUser(claims.UserId, claims.SessionId, tokens.AccessToken);
    }

    /// <summary>A user with every permission whose session must set a password before anything else.</summary>
    private static async Task<TestUser> CreateMustChangeUserAsync(MediaManFactory factory)
    {
        var user = await factory.CreateUserAsync(Ct, [.. MediaMan.Core.Permissions.All]);
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<MediaManDbContext>().Sessions.Where(s => s.Id == user.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.PasswordChangeRequired, true), Ct);
        return user;
    }

    /// <summary>A token the server signed for a live session, but long expired.</summary>
    private static string ExpiredToken(MediaManFactory factory, TestUser user)
    {
        var key = factory.Services.GetRequiredService<InstallKey>().Derive(InstallKey.AccessTokens);
        var clock = new FakeClock(DateTimeOffset.UtcNow - TimeSpan.FromDays(1));
        return new AccessTokens(key, clock).Issue(user.UserId, user.SessionId).Token;
    }

    /// <summary>A well-formed token for a live session, signed with a key other than this install's.</summary>
    private static string ForgedToken(TestUser user)
    {
        var key = InstallKey.FromBytes(new byte[InstallKey.SizeBytes]).Derive(InstallKey.AccessTokens);
        return new AccessTokens(key, new FakeClock(DateTimeOffset.UtcNow)).Issue(user.UserId, user.SessionId).Token;
    }

    [GeneratedRegex(@"\{[^}]+\}")]
    private static partial Regex RouteParameter();
}
