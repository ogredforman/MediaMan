namespace MediaMan.Core.Domain;

public class User
{
    public Guid Id { get; set; }
    public required string Username { get; set; }

    /// <summary>The Argon2id hash; null for an account made while passwords were off that hasn't set one (SPEC §7.11).</summary>
    public string? PasswordHash { get; set; }

    public Guid RoleId { get; set; }
    public bool IsSuperadmin { get; set; }
    public string? TotpSecret { get; set; }
    public bool Disabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The quality chips this user last got a release with, to pre-fill Get (SPEC §7.6 step 2); null until the first.</summary>
    public QualityFilter? LastQualityFilter { get; set; }
}

/// <summary>A named bundle of permissions from <see cref="Core.Permissions"/>.</summary>
public class Role
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public List<string> Permissions { get; set; } = [];
    public bool IsPreset { get; set; }
}

/// <summary>A Netflix-style viewer under an account.</summary>
public class Profile
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string Name { get; set; }
    public string? Avatar { get; set; }
    public string? PinHash { get; set; }
    public string? MaxRating { get; set; }
    public List<string> AudioLangPrefs { get; set; } = [];
    public List<string> SubtitleLangPrefs { get; set; } = [];

    /// <summary>Whether playback turns on a subtitle track by itself (SPEC §7.4 step 3); off for a new profile.</summary>
    public bool SubtitlesOnByDefault { get; set; }
}

/// <summary>A signed-in device.</summary>
public class Session
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string DeviceName { get; set; }
    public required string RefreshTokenHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public bool Revoked { get; set; }

    /// <summary>The profile picked on this device after sign-in (SPEC §7.11 step 3); null until one is picked.</summary>
    public Guid? ActiveProfileId { get; set; }

    /// <summary>
    /// Set at sign-in when the password didn't meet the policy, or the account had none while passwords are required:
    /// the session can only set a password until it does (SPEC §7.11).
    /// </summary>
    public bool PasswordChangeRequired { get; set; }
}

public class Invite
{
    public Guid Id { get; set; }
    public required string TokenHash { get; set; }
    public Guid RoleId { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public int MaxUses { get; set; }
    public int Uses { get; set; }
}

/// <summary>A profile's progress on a Playable.</summary>
public class WatchState
{
    public Guid ProfileId { get; set; }
    public Guid PlayableId { get; set; }
    public double PositionSeconds { get; set; }
    public double DurationSeconds { get; set; }
    public bool Watched { get; set; }
    public DateTimeOffset LastWatchedAt { get; set; }
}

/// <summary>
/// A profile's preferred version of a Title (SPEC §7.4 step 2). <see cref="MediaFileId"/> is the file picked; its
/// <see cref="Resolution"/> and <see cref="HdrFormat"/> pick the matching version of every other episode, and still
/// apply once the file itself is gone.
/// </summary>
public class VersionPreference
{
    public Guid ProfileId { get; set; }
    public Guid TitleId { get; set; }
    public Guid? MediaFileId { get; set; }
    public string? Resolution { get; set; }
    public string? HdrFormat { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>What a <see cref="TrackPreference"/> says about subtitles.</summary>
public enum SubtitleChoice
{
    /// <summary>Nothing picked yet: the profile's defaults apply.</summary>
    None,
    Off,
    Track,
}

/// <summary>
/// A profile's audio and subtitle track choice for a Title (SPEC §7.4 step 3), carried to every episode of a show.
/// Tracks are described, not indexed, since indexes differ between files. A language is the ISO 639-1 code when
/// <see cref="Languages.CodeOf"/> knows the tag, else the tag lowercased.
/// </summary>
public class TrackPreference
{
    public Guid ProfileId { get; set; }
    public Guid TitleId { get; set; }
    public bool AudioChosen { get; set; }
    public string? AudioLanguage { get; set; }
    public string? AudioTitle { get; set; }
    public bool AudioForced { get; set; }
    public bool AudioExternal { get; set; }
    public SubtitleChoice SubtitleChoice { get; set; }
    public string? SubtitleLanguage { get; set; }
    public string? SubtitleTitle { get; set; }
    public bool SubtitleForced { get; set; }
    public bool SubtitleExternal { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A security-relevant action. <see cref="UserId"/> is null for anonymous actions such as a failed login.</summary>
public class AuditEvent
{
    public Guid Id { get; set; }
    public Guid? UserId { get; set; }
    public required string Action { get; set; }
    public required string Target { get; set; }
    public DateTimeOffset At { get; set; }
}
