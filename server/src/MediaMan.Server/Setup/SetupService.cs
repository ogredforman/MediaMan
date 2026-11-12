using MediaMan.Auth;
using MediaMan.Core;
using MediaMan.Core.Domain;
using MediaMan.Data;
using MediaMan.Server.Hosting;
using MediaMan.Server.LibraryApi;
using MediaMan.Server.Scanning;
using Microsoft.Extensions.Options;

namespace MediaMan.Server.Setup;

public sealed record SetupRequest(
    string? Username, string? Password, string? Mode, SetupLibraryRequest? Library, string? DeviceName,
    SetupPasswordPolicy? PasswordPolicy = null);

/// <summary>The policy chosen in the wizard; an option left out keeps <see cref="Auth.PasswordPolicy.Default"/>'s value.</summary>
public sealed record SetupPasswordPolicy(bool? RequirePasswords, bool? StrongPasswords);

public sealed record SetupLibraryRequest(string? Path, string? ContentType, string? Name);

public enum SetupFailure
{
    /// <summary>Some fields are invalid; <see cref="SetupOutcome.Errors"/> says which.</summary>
    Invalid,

    /// <summary>A Superadmin already exists.</summary>
    AlreadyComplete,
}

public sealed record SetupOutcome(AuthTokens? Tokens, SetupFailure? Failure, IDictionary<string, string[]>? Errors);

/// <summary>
/// First-run setup (SPEC §7.1): creates the Superadmin, records the mode and adds the first library as one transaction,
/// then signs the Superadmin in and queues the first scan. A typed library folder is only read, never written (SPEC §5);
/// without one, the first library is Managed, in a folder MediaMan creates (PLAN 3.5.6).
/// </summary>
public sealed class SetupService(
    MediaManDbContext db,
    AccountService accounts,
    SessionService sessions,
    SetupState state,
    ScanCoordinator scans,
    IOptions<MediaManOptions> options,
    IClock clock)
{
    private static readonly SetupOutcome _alreadyComplete = new(null, SetupFailure.AlreadyComplete, null);

    public async Task<SetupOutcome> CompleteAsync(SetupRequest request, string? fallbackDeviceName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await state.IsCompleteAsync(db, cancellationToken))
        {
            return _alreadyComplete;
        }

        var policy = new PasswordPolicy(
            request.PasswordPolicy?.RequirePasswords ?? PasswordPolicy.Default.RequirePasswords,
            request.PasswordPolicy?.StrongPasswords ?? PasswordPolicy.Default.StrongPasswords);
        var errors = Validate(request, policy, options.Value, out var mode, out var contentType, out var rootPath);
        var managed = request.Library?.Path is null;
        if (errors.Count > 0)
        {
            return new SetupOutcome(null, SetupFailure.Invalid, errors);
        }

        await state.Lock.WaitAsync(cancellationToken);
        try
        {
            if (await state.IsCompleteAsync(db, cancellationToken))
            {
                return _alreadyComplete;
            }

            // Made only under the lock, so a setup that lost the race leaves no empty folders behind.
            if (managed && (LibraryRoots.WriteProblem(rootPath) ?? LibraryRoots.WriteProblem(LibraryService.DownloadFolderOf(rootPath))) is { } writeProblem)
            {
                return new SetupOutcome(null, SetupFailure.Invalid, new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["library.path"] = [$"{writeProblem} (MediaMan tried {rootPath}.)"],
                });
            }

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            User user;
            try
            {
                user = await accounts.CreateSuperadminAsync(request.Username!, request.Password, policy, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                return _alreadyComplete; // another process set up first; the transaction rolls back on dispose
            }

            await PasswordPolicy.SaveAsync(db, policy, cancellationToken);
            await ServerModes.RecordAsync(db, mode, cancellationToken);
            var name = request.Library!.Name?.Trim();
            var library = new Core.Domain.Library
            {
                Id = Ids.New(clock),
                Name = string.IsNullOrEmpty(name) ? LibraryRoots.NameOf(rootPath) : name,
                Kind = managed ? LibraryKind.Managed : LibraryKind.External,
                ContentType = contentType,
                RootPaths = [rootPath],
                ScanIntervalMinutes = LibraryService.DefaultScanIntervalMinutes,
                DownloadPath = managed ? LibraryService.DownloadFolderOf(rootPath) : null,
            };
            db.Libraries.Add(library);
            await db.SaveChangesAsync(cancellationToken);

            var tokens = await sessions.StartAsync(user.Id, request.DeviceName ?? fallbackDeviceName, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            state.MarkComplete();

            if (scans.IsAvailable)
            {
                scans.Request(library.Id);
            }

            return new SetupOutcome(tokens, null, null);
        }
        finally
        {
            state.Lock.Release();
        }
    }

    /// <summary>Every invalid field at once, keyed as the contract names them, so the wizard can show each inline.</summary>
    private static Dictionary<string, string[]> Validate(
        SetupRequest request, PasswordPolicy policy, MediaManOptions options, out ServerMode mode, out ContentType contentType, out string rootPath)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        contentType = default;
        rootPath = "";

        var username = request.Username?.Trim() ?? "";
        if (username.Length is 0 or > AccountService.MaximumUsernameLength)
        {
            errors["username"] = [$"Enter a username of 1 to {AccountService.MaximumUsernameLength} characters."];
        }

        if (string.IsNullOrEmpty(request.Password))
        {
            if (policy.RequirePasswords)
            {
                errors["password"] = ["Choose a password, or turn off \"Require passwords\"."];
            }
        }
        else if (policy.ProblemWith(request.Password) is { } passwordProblem)
        {
            errors["password"] = [passwordProblem];
        }

        if (!Wire.TryParse(request.Mode, out mode))
        {
            errors["mode"] = ["Choose 'local' (this computer only) or 'server' (the local network)."];
        }

        if (request.Library is not { } library)
        {
            errors["library"] = ["Add a first library: a folder and what it contains."];
            return errors;
        }

        if (!Wire.TryParse(library.ContentType, out contentType))
        {
            errors["library.contentType"] = ["Choose what the folder contains: movies, shows, anime or mixed."];
        }

        if (library.Path is not null)
        {
            if ((LibraryRoots.PathProblem(library.Path, out rootPath) ?? LibraryRoots.DataDirectoryProblem(rootPath, options.DataDirectory)) is { } problem)
            {
                errors["library.path"] = [problem];
            }

            return errors;
        }

        // "Create a folder for me" (PLAN 3.5.6): a Managed library; CompleteAsync makes its folders under the setup lock.
        if (errors.Count > 0)
        {
            return errors;
        }

        var mediaDirectory = options.DefaultMediaDirectory;
        if (LibraryRoots.DefaultManagedRoot(mediaDirectory, contentType, []) is not { } created)
        {
            errors["library.path"] = [LibraryRoots.NoFreeFolder(mediaDirectory)];
        }
        else
        {
            rootPath = created;
        }

        return errors;
    }

}
