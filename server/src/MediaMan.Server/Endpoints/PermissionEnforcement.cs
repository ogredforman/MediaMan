using MediaMan.Auth;
using MediaMan.Data;
#if MEDIAMAN_DEV
using MediaMan.Server.Dev;
#endif
using MediaMan.Server.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.Net.Http.Headers;

namespace MediaMan.Server.Endpoints;

/// <summary>The signed-in user of a request, set by <see cref="PermissionEnforcement"/>.</summary>
/// <param name="SessionId">The session the access token belongs to (for the dev configuration's auto sign-in, the dev
/// account's session); null only if the dev account has none.</param>
/// <param name="ProfileId">The profile the session has picked (SPEC §7.11 step 3); null until one is picked.</param>
/// <param name="PasswordChangeRequired">The session must set a password before anything else (SPEC §7.11).</param>
public sealed record CurrentUser(
    Guid UserId, Guid? SessionId, IReadOnlySet<string> Permissions, Guid? ProfileId = null,
    bool IsSuperadmin = false, bool PasswordChangeRequired = false);

/// <summary>
/// Enforces the <see cref="PermissionMetadata"/> every route declares (SPEC §5, §9). Routes other than
/// <see cref="PermissionMetadata.None"/> need a valid access token (checked by JwtBearer) whose session isn't revoked
/// and whose user isn't disabled, and then the route's permission. A route that declares nothing is refused.
/// </summary>
public sealed class PermissionEnforcement(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http)
    {
        // Framework endpoints (e.g. 405 Method Not Allowed) aren't routes and run nothing of ours.
        if (http.GetEndpoint() is not RouteEndpoint endpoint)
        {
            await next(http);
            return;
        }

        var permission = endpoint.Metadata.GetMetadata<PermissionMetadata>()?.Permission;
        // A route open before setup (SetupGate) needs no token until a Superadmin exists.
        if (permission == PermissionMetadata.None || http.Features.Get<SetupPendingFeature>() is not null)
        {
            await next(http);
            return;
        }

        if (permission is null)
        {
            await Problems.Result(StatusCodes.Status500InternalServerError, "internal_error", "This request can't be checked.",
                "The route doesn't declare the permission it needs, so the server refuses it.",
                "Report this as a bug in MediaMan.").ExecuteAsync(http);
            return;
        }

        // A signed URL stands in for a token (e.g. artwork in <img>). One that doesn't verify falls through to the token check.
        // It carries no session, so the password-change gate below doesn't apply: it was issued to a caller already let through.
        var signedUrl = endpoint.Metadata.GetMetadata<SignedUrlMetadata>();
        if (signedUrl is { BoundToSession: false }
            && http.Request.Query.ContainsKey(UrlSigner.SignatureParameter)
            && http.RequestServices.GetRequiredService<UrlSigner>().IsValid(http.Request.Path.Value ?? "",
                http.Request.Query[UrlSigner.ExpiresParameter].ToString(), http.Request.Query[UrlSigner.SignatureParameter].ToString()))
        {
            await next(http);
            return;
        }

        // A session-bound signed URL (e.g. a stream MPV loads) counts as its session's token, permissions and all.
        var (user, failure) = signedUrl is { BoundToSession: true } && SignedSessionOf(http) is { } signedSessionId
            ? await ResolveSessionAsync(http, signedSessionId)
            : await ResolveAsync(http);
        if (user is null)
        {
            http.Response.Headers[HeaderNames.WWWAuthenticate] = "Bearer";
            await failure!.ExecuteAsync(http);
            return;
        }

        if (user.PasswordChangeRequired && endpoint.Metadata.GetMetadata<AllowedDuringPasswordChangeMetadata>() is null)
        {
            await Problems.Result(StatusCodes.Status403Forbidden, "auth.password_change_required", "Set a new password first.",
                "Your password doesn't meet this server's password policy, or your account has none while passwords are required.",
                "Set a password that meets the policy, then carry on.").ExecuteAsync(http);
            return;
        }

        if (permission == PermissionMetadata.Superadmin && !user.IsSuperadmin)
        {
            await Problems.Result(StatusCodes.Status403Forbidden, "auth.forbidden", "Only the owner can do this.",
                "Only the Superadmin, who owns this server, can change this.",
                "Ask the Superadmin to make the change.").ExecuteAsync(http);
            return;
        }

        if (permission is not (PermissionMetadata.Authenticated or PermissionMetadata.Superadmin) && !user.Permissions.Contains(permission))
        {
            await Problems.Result(StatusCodes.Status403Forbidden, "auth.forbidden", "You don't have access to this.",
                $"Your account doesn't have the '{permission}' permission this needs.",
                "Ask an admin to give your role this permission.").ExecuteAsync(http);
            return;
        }

        http.Features.Set(user);
        await next(http);
    }

    private static async Task<(CurrentUser? User, IResult? Failure)> ResolveAsync(HttpContext http)
    {
        var db = http.RequestServices.GetRequiredService<MediaManDbContext>();
        var ct = http.RequestAborted;

        if (http.User.Identity?.IsAuthenticated == true)
        {
            var user = Guid.TryParse(http.User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out var userId)
                && Guid.TryParse(http.User.FindFirst(AccessTokens.SessionIdClaim)?.Value, out var sessionId)
                    ? await LoadAsync(db, userId, sessionId, ct)
                    : null;
            return user is null ? (null, SessionExpired) : (user, null);
        }

#if MEDIAMAN_DEV
        // Dev configuration only (SPEC §8 setup [P]): a request with no token at all is the dev Superadmin.
        if (!http.Request.Headers.ContainsKey(HeaderNames.Authorization)
            && http.RequestServices.GetService<DevAccount>() is { AutoSignIn: true, UserId: { } devUserId } devAccount)
        {
            var user = await LoadAsync(db, devUserId, devAccount.SessionId, ct);
            return user is null ? (null, SessionExpired) : (user, null);
        }
#endif

        return (null, Problems.Result(StatusCodes.Status401Unauthorized, "auth.required", "Sign in to continue.",
            "This needs a signed-in user, and the request has no valid access token. It may have expired.",
            "Refresh the session, or sign in again."));
    }

    /// <summary>The session a valid session-bound signature on the request was made for; null without one.</summary>
    private static Guid? SignedSessionOf(HttpContext http) =>
        http.Request.Query.ContainsKey(UrlSigner.SignatureParameter)
            ? http.RequestServices.GetRequiredService<UrlSigner>().SessionOf(http.Request.Path.Value ?? "",
                http.Request.Query[UrlSigner.SessionParameter].ToString(), http.Request.Query[UrlSigner.ExpiresParameter].ToString(),
                http.Request.Query[UrlSigner.SignatureParameter].ToString())
            : null;

    private static async Task<(CurrentUser? User, IResult? Failure)> ResolveSessionAsync(HttpContext http, Guid sessionId)
    {
        var db = http.RequestServices.GetRequiredService<MediaManDbContext>();
        var userId = await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => (Guid?)s.UserId)
            .SingleOrDefaultAsync(http.RequestAborted);
        var user = userId is { } id ? await LoadAsync(db, id, sessionId, http.RequestAborted) : null;
        return user is null ? (null, SessionExpired) : (user, null);
    }

    /// <summary>The user if they exist and aren't disabled, and (with a session) the session is theirs and live.</summary>
    private static async Task<CurrentUser?> LoadAsync(MediaManDbContext db, Guid userId, Guid? sessionId, CancellationToken ct)
    {
        Guid? profileId = null;
        var passwordChangeRequired = false;
        if (sessionId is { } sid)
        {
            var session = await db.Sessions.AsNoTracking()
                .Where(s => s.Id == sid && s.UserId == userId && !s.Revoked)
                .Select(s => new { s.ActiveProfileId, s.PasswordChangeRequired })
                .SingleOrDefaultAsync(ct);
            if (session is null)
            {
                return null;
            }

            profileId = session.ActiveProfileId;
            passwordChangeRequired = session.PasswordChangeRequired;
        }

        var row = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Join(db.Roles.AsNoTracking(), u => u.RoleId, r => r.Id, (u, r) => new { User = u, Role = r })
            .SingleOrDefaultAsync(ct);
        return row is null || row.User.Disabled
            ? null
            : new CurrentUser(userId, sessionId, AccountService.PermissionsOf(row.User, row.Role), profileId,
                row.User.IsSuperadmin, passwordChangeRequired);
    }

    // A new result each time: problem details are filled in per request.
    private static IResult SessionExpired => Problems.Result(StatusCodes.Status401Unauthorized, "auth.session_expired",
        "Your session has ended.", "The session was signed out, or the account is disabled.", "Sign in again.");
}
