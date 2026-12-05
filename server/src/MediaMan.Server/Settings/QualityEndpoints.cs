using MediaMan.Auth;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Data;
using MediaMan.Indexers.Quality;
using MediaMan.Server.Endpoints;
using MediaMan.Server.Hosting;
using MediaMan.Server.Releases;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace MediaMan.Server.Settings;

public sealed record BitrateTierInput(BitrateTierRow[]? Rows);

public sealed record BitrateTierSettings(IReadOnlyList<BitrateTierRow> Rows, IReadOnlyList<BitrateTierRow> Defaults);

public sealed record QualityProfileInput(string? Name, QualityFilterDto? Filter = null);

public sealed record QualityProfileDto(Guid Id, string Name, QualityFilterDto Filter);

/// <summary>
/// Saved quality profiles and the last-used chips, each user's own (SPEC §8 quality, §7.6 step 2), and the tier table
/// Get classifies with (<c>settings.manage</c>).
/// </summary>
public static class QualityEndpoints
{
    public const int MaxProfiles = 50;
    public const int MaxNameLength = 60;

    public static IEndpointRouteBuilder MapQualityEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/settings/quality/tiers", async (QualitySettings quality, CancellationToken ct) =>
                TypedResults.Ok(Tiers(await quality.GetTiersAsync(ct))))
            .RequiresPermission(Permissions.SettingsManage);
        app.MapPut("/settings/quality/tiers", SetTiersAsync).RequiresPermission(Permissions.SettingsManage);
        app.MapGet("/quality/profiles", ListProfilesAsync).RequiresPermission(PermissionMetadata.Authenticated);
        app.MapPost("/quality/profiles", CreateProfileAsync).RequiresPermission(PermissionMetadata.Authenticated);
        app.MapPut("/quality/profiles/{profileId}", UpdateProfileAsync).RequiresPermission(PermissionMetadata.Authenticated);
        app.MapDelete("/quality/profiles/{profileId}", DeleteProfileAsync).RequiresPermission(PermissionMetadata.Authenticated);
        app.MapGet("/quality/last-filter", GetLastFilterAsync).RequiresPermission(PermissionMetadata.Authenticated);
        app.MapPut("/quality/last-filter", SetLastFilterAsync).RequiresPermission(PermissionMetadata.Authenticated);
        return app;
    }

    private static BitrateTierSettings Tiers(BitrateTierTable table) =>
        new(QualitySettings.RowsOf(table), QualitySettings.RowsOf(BitrateTierTable.Default));

    private static async Task<Results<Ok<BitrateTierSettings>, ValidationProblem>> SetTiersAsync(
        BitrateTierInput request, QualitySettings quality, CancellationToken ct)
    {
        var (table, field, problem) = QualitySettings.TableOf(request.Rows);
        if (table is null)
        {
            return Invalid(new() { [field!] = [problem!] }, "Fix the highlighted row, then save.");
        }

        await quality.SetTiersAsync(table, ct);
        return TypedResults.Ok(Tiers(table));
    }

    private static async Task<Ok<QualityProfileList>> ListProfilesAsync(HttpContext http, MediaManDbContext db, CancellationToken ct)
    {
        var userId = UserId(http);
        var profiles = await db.SavedQualityProfiles.AsNoTracking().Where(p => p.UserId == userId).ToListAsync(ct);
        return TypedResults.Ok(new QualityProfileList([.. profiles.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).Select(ToDto)]));
    }

    private static async Task<Results<Created<QualityProfileDto>, ValidationProblem, ProblemHttpResult>> CreateProfileAsync(
        QualityProfileInput request, HttpContext http, MediaManDbContext db, CancellationToken ct)
    {
        var userId = UserId(http);
        var mine = await db.SavedQualityProfiles.Where(p => p.UserId == userId).ToListAsync(ct);
        var (name, filter, errors) = Validate(request, mine, null);
        if (errors.Count > 0)
        {
            return Invalid(errors, "Fix the highlighted fields, then save.");
        }

        if (mine.Count >= MaxProfiles)
        {
            return Problems.Result(StatusCodes.Status409Conflict, "quality.profile_limit", "Too many profiles.",
                $"You already have {MaxProfiles} saved quality profiles.", "Delete one you no longer use, then save again.");
        }

        var profile = new SavedQualityProfile { Id = Guid.NewGuid(), UserId = userId, Name = name, Filter = filter };
        db.SavedQualityProfiles.Add(profile);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Lost a race with a concurrent create of the same name: the unique index allowed only one.
            if (await db.SavedQualityProfiles.AnyAsync(p => p.UserId == userId && p.Id != profile.Id && p.Name == name, ct))
            {
                return Invalid(new() { ["name"] = [NameTaken(name)] }, "Fix the highlighted fields, then save.");
            }

            throw;
        }

        return TypedResults.Created($"/quality/profiles/{profile.Id}", ToDto(profile));
    }

    private static async Task<Results<Ok<QualityProfileDto>, ValidationProblem, ProblemHttpResult>> UpdateProfileAsync(
        Guid profileId, QualityProfileInput request, HttpContext http, MediaManDbContext db, CancellationToken ct)
    {
        var userId = UserId(http);
        var mine = await db.SavedQualityProfiles.Where(p => p.UserId == userId).ToListAsync(ct);
        if (mine.Find(p => p.Id == profileId) is not { } profile)
        {
            return NotFound();
        }

        var (name, filter, errors) = Validate(request, mine, profileId);
        if (errors.Count > 0)
        {
            return Invalid(errors, "Fix the highlighted fields, then save.");
        }

        profile.Name = name;
        profile.Filter = filter;
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(ToDto(profile));
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteProfileAsync(
        Guid profileId, HttpContext http, MediaManDbContext db, CancellationToken ct)
    {
        var userId = UserId(http);
        var deleted = await db.SavedQualityProfiles.Where(p => p.Id == profileId && p.UserId == userId).ExecuteDeleteAsync(ct);
        return deleted > 0 ? TypedResults.NoContent() : NotFound();
    }

    private static async Task<Ok<QualityFilterDto>> GetLastFilterAsync(HttpContext http, MediaManDbContext db, CancellationToken ct)
    {
        var userId = UserId(http);
        var filter = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.LastQualityFilter).SingleOrDefaultAsync(ct);
        return TypedResults.Ok(QualityFilterDto.From(filter ?? new QualityFilter()));
    }

    private static async Task<Results<Ok<QualityFilterDto>, ValidationProblem, ProblemHttpResult>> SetLastFilterAsync(
        QualityFilterDto request, HttpContext http, MediaManDbContext db, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var filter = request.Parse("", errors);
        if (errors.Count > 0)
        {
            return Invalid(errors, "Pick from the chips shown, then try again.");
        }

        var userId = UserId(http);
        var updated = await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.LastQualityFilter, filter), ct);
        if (updated == 0)
        {
            // The account was deleted after the permission check let the request through.
            return Problems.Result(StatusCodes.Status401Unauthorized, "auth.session_expired", "Your session has ended.",
                "Your account no longer exists, so the chips weren't saved.", "Sign in again.");
        }

        return TypedResults.Ok(QualityFilterDto.From(filter));
    }

    private static (string Name, QualityFilter Filter, Dictionary<string, string[]> Errors) Validate(
        QualityProfileInput request, List<SavedQualityProfile> mine, Guid? self)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var name = request.Name?.Trim() ?? "";
        if (name.Length is 0 or > MaxNameLength)
        {
            errors["name"] = [$"Give the profile a name of up to {MaxNameLength} characters."];
        }
        else if (mine.Exists(p => p.Id != self && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            errors["name"] = [NameTaken(name)];
        }

        var filter = (request.Filter ?? new QualityFilterDto()).Parse("filter.", errors);
        return (name, filter, errors);
    }

    private static string NameTaken(string name) => $"You already have a profile called '{name}'. Pick another name, or edit that one.";

    private static QualityProfileDto ToDto(SavedQualityProfile p) => new(p.Id, p.Name, QualityFilterDto.From(p.Filter));

    private static Guid UserId(HttpContext http) =>
        (http.Features.Get<CurrentUser>() ?? throw new InvalidOperationException("Quality profiles need a signed-in user.")).UserId;

    private static ProblemHttpResult NotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, "quality.not_found", "Profile not found.",
            "You have no quality profile with this id; it may have been deleted.", "Reload your profiles and pick one from the list.");

    private static ValidationProblem Invalid(Dictionary<string, string[]> errors, string action) =>
        TypedResults.ValidationProblem(errors, "Some choices aren't valid.", title: "Check your choices.",
            extensions: new Dictionary<string, object?>
            {
                [Problems.CodeKey] = "quality.invalid",
                [Problems.ActionKey] = action,
            });
}

public sealed record QualityProfileList(IReadOnlyList<QualityProfileDto> Items);
