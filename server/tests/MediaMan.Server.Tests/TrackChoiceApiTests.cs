using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MediaMan.Data;
using MediaMan.Server.Endpoints;
using MediaMan.Server.PlaybackApi;
using MediaMan.Server.Tests.Conformance;
using Microsoft.Extensions.DependencyInjection;

namespace MediaMan.Server.Tests;

/// <summary>The audio and subtitle track choice kept per profile and title, and the sessions that carry it (SPEC §7.4 step 3).</summary>
public sealed class TrackChoiceApiTests : IAsyncLifetime
{
    private readonly MediaManFactory _factory = new();
    private readonly string _media = Path.Combine(Path.GetTempPath(), "mediaman-tests", Guid.NewGuid().ToString("N"));
    private HttpClient _client = null!;
    private WatchLibrary _library = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Guid Episode(string key) => _library.Episodes[key];

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_media);
        _client = await _factory.CreateSignedInClientAsync(Ct);
        await PickProfileAsync(_client, create: null);
        await using var scope = _factory.Services.CreateAsyncScope();
        _library = await WatchLibrary.SeedAsync(scope.ServiceProvider.GetRequiredService<MediaManDbContext>(), _media, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        Directory.Delete(_media, recursive: true);
    }

    [Fact]
    public async Task Without_a_choice_a_session_carries_none()
    {
        (await SessionAsync(_client, Episode("1x1"))).TrackChoice.Should().BeNull();
    }

    [Fact]
    public async Task A_choice_made_on_one_episode_comes_with_every_episode_of_the_show()
    {
        await SetAsync(_client, Episode("1x1"), new
        {
            audio = new { language = "jpn", forced = false, external = false },
            subtitle = new { language = "eng", title = " SDH ", forced = false, external = true },
        }, HttpStatusCode.NoContent);

        var expected = new TrackChoiceDto(
            new TrackMatchDto(["ja", "jpn"], null, false, false),
            new TrackMatchDto(["en", "eng"], "SDH", false, true),
            false);
        (await SessionAsync(_client, Episode("1x2"))).TrackChoice.Should().BeEquivalentTo(expected);
        (await SessionAsync(_client, Episode("2x1"))).TrackChoice.Should().BeEquivalentTo(expected);
        (await SessionAsync(_client, _library.Movie)).TrackChoice.Should().BeNull("the movie is another title");
    }

    [Fact]
    public async Task Sending_one_part_keeps_the_other()
    {
        await SetAsync(_client, Episode("1x1"), new { subtitle = new { language = "en", forced = true, external = false } }, HttpStatusCode.NoContent);
        await SetAsync(_client, Episode("1x2"), new { audio = new { language = "de", title = "Commentary", forced = false, external = false } }, HttpStatusCode.NoContent);

        var choice = (await SessionAsync(_client, Episode("1x1"))).TrackChoice!;
        choice.Audio.Should().BeEquivalentTo(new TrackMatchDto(["de", "ger", "deu"], "Commentary", false, false));
        choice.Subtitle.Should().BeEquivalentTo(new TrackMatchDto(["en", "eng"], null, true, false));
        choice.SubtitlesOff.Should().BeFalse();
    }

    [Fact]
    public async Task Turning_subtitles_off_replaces_the_subtitle_track_and_a_track_turns_them_on_again()
    {
        await SetAsync(_client, _library.Movie, new { subtitle = new { language = "en", forced = false, external = false } }, HttpStatusCode.NoContent);
        await SetAsync(_client, _library.Movie, new { subtitlesOff = true }, HttpStatusCode.NoContent);

        var choice = (await SessionAsync(_client, _library.Movie)).TrackChoice!;
        choice.Subtitle.Should().BeNull();
        choice.SubtitlesOff.Should().BeTrue();
        choice.Audio.Should().BeNull();

        await SetAsync(_client, _library.Movie, new { subtitle = new { language = "fr", forced = false, external = false } }, HttpStatusCode.NoContent);
        choice = (await SessionAsync(_client, _library.Movie)).TrackChoice!;
        choice.SubtitlesOff.Should().BeFalse();
        choice.Subtitle!.LanguageTags.Should().Equal("fr", "fre", "fra");
    }

    [Fact]
    public async Task An_unknown_or_missing_language_is_kept_as_given()
    {
        await SetAsync(_client, _library.Movie, new
        {
            audio = new { forced = false, external = false },
            subtitle = new { language = "TLH", forced = false, external = false },
        }, HttpStatusCode.NoContent);

        var choice = (await SessionAsync(_client, _library.Movie)).TrackChoice!;
        choice.Audio!.LanguageTags.Should().BeEmpty();
        choice.Subtitle!.LanguageTags.Should().Equal("tlh");
    }

    [Fact]
    public async Task Each_profile_keeps_its_own_choice()
    {
        await SetAsync(_client, Episode("1x1"), new { subtitlesOff = true }, HttpStatusCode.NoContent);

        // Same account, another profile picked on a session of its own.
        using var other = await _factory.CreateSignedInClientAsync(Ct);
        await PickProfileAsync(other, create: "Guest");

        (await SessionAsync(other, Episode("1x1"))).TrackChoice.Should().BeNull();
        await SetAsync(other, Episode("1x1"), new { subtitle = new { language = "es", forced = false, external = false } }, HttpStatusCode.NoContent);
        (await SessionAsync(_client, Episode("1x1"))).TrackChoice!.SubtitlesOff.Should().BeTrue();
    }

    public static TheoryData<string> InvalidChoices =>
    [
        "{}",
        """{"subtitlesOff":false}""",
        """{"subtitle":{"language":"en","forced":false,"external":false},"subtitlesOff":true}""",
        $$$"""{"audio":{"language":"{{{new string('a', 36)}}}","forced":false,"external":false}}""",
        $$$"""{"subtitle":{"title":"{{{new string('t', 201)}}}","forced":false,"external":false}}""",
    ];

    [Theory]
    [MemberData(nameof(InvalidChoices))]
    public async Task A_choice_that_says_nothing_or_too_much_is_refused(string body)
    {
        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        using var response = await _client.PutAsync(ChoicePath(_library.Movie), content, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertProblemAsync(response, "track_choice.invalid");
    }

    [Fact]
    public async Task An_unknown_playable_is_a_404()
    {
        using var response = await SetAsync(_client, Guid.CreateVersion7(), new { subtitlesOff = true }, HttpStatusCode.NotFound);
        await AssertProblemAsync(response, "playable.not_found");
    }

    [Fact]
    public async Task A_session_without_a_profile_is_told_to_pick_one()
    {
        using var client = await _factory.CreateSignedInClientAsync(Ct);

        using var response = await SetAsync(client, _library.Movie, new { subtitlesOff = true }, HttpStatusCode.Conflict);
        await AssertProblemAsync(response, "profile.required");
    }

    private static Uri ChoicePath(Guid playableId) => new($"/playables/{playableId}/track-choice", UriKind.Relative);

    private static async Task<HttpResponseMessage> SetAsync(HttpClient client, Guid playableId, object body, HttpStatusCode expected)
    {
        var response = await client.PutAsJsonAsync(ChoicePath(playableId), body, Ct);
        response.StatusCode.Should().Be(expected, await response.Content.ReadAsStringAsync(Ct));
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        return response;
    }

    private static async Task<PlaybackSessionDto> SessionAsync(HttpClient client, Guid playableId)
    {
        using var response = await client.PostAsJsonAsync("/playback/sessions", new { playableId, capabilities = new { player = "mpv" } }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        await ContractDocument.Instance.AssertConformsAsync(response, Ct);
        return (await response.Content.ReadFromJsonAsync<PlaybackSessionDto>(JsonSerializerOptions.Web, Ct))!;
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, string code)
    {
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        problem.RootElement.GetProperty("code").GetString().Should().Be(code);
        problem.RootElement.GetProperty("action").GetString().Should().NotBeNullOrWhiteSpace();
    }

    /// <summary>Picks the account's default profile, or creates <paramref name="create"/> and picks that.</summary>
    private static async Task PickProfileAsync(HttpClient client, string? create)
    {
        Guid profileId;
        if (create is null)
        {
            var profiles = await client.GetFromJsonAsync<ProfileList>("/profiles", JsonSerializerOptions.Web, Ct);
            profileId = profiles!.Items[0].Id;
        }
        else
        {
            using var created = await client.PostAsJsonAsync("/profiles", new CreateProfileRequest(create, null), Ct);
            created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
            profileId = (await created.Content.ReadFromJsonAsync<ProfileDto>(JsonSerializerOptions.Web, Ct))!.Id;
        }

        using var picked = await client.PutAsJsonAsync("/auth/session/profile", new SelectProfileRequest(profileId), Ct);
        picked.IsSuccessStatusCode.Should().BeTrue(await picked.Content.ReadAsStringAsync(Ct));
    }
}
