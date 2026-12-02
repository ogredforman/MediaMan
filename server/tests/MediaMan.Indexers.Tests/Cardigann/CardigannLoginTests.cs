using System.Net;
using System.Net.Http.Headers;
using MediaMan.Core.Modules;
using MediaMan.Fakes;
using MediaMan.Indexers.Cardigann;

namespace MediaMan.Indexers.Tests.Cardigann;

public class CardigannLoginTests
{
    private static readonly IndexerHttpOptions _direct = new(UseFlareSolverr: false);
    private static readonly Dictionary<string, string> _session = new() { ["Set-Cookie"] = "session=abc123; Path=/; HttpOnly" };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<CardigannLoginResult> LoginAsync(FakeIndexerHttp http, string key = "examplehtml", string? yaml = null)
    {
        var definition = yaml is null ? CardigannDefinitionLoaderTests.Fixture(key) : CardigannDefinitionLoader.Load(yaml);
        var config = CardigannSettings.Resolve(
            definition, new Dictionary<string, string> { ["username"] = "alice", ["password"] = "s3cret&=", ["cookie"] = "uid=7; pass=abc" });
        return CardigannLogin.LoginAsync(definition, config, new CardigannSession(http, _direct), Ct);
    }

    [Fact]
    public async Task A_form_login_posts_the_forms_hidden_fields_with_the_credentials_and_keeps_the_session_cookie()
    {
        var http = new FakeIndexerHttp()
            .Serve("login.php", "examplehtml-login.html", _session)
            .Serve("index.php", "examplehtml-index.html");

        var result = await LoginAsync(http);

        result.Should().Be(CardigannLoginResult.Ok);
        http.Requests.Select(r => (r.Method, r.Url.AbsoluteUri, r.Body, r.Cookie)).Should().Equal(
            (HttpMethod.Get, "https://examplehtml.invalid/login.php", null, null),
            (HttpMethod.Post, "https://examplehtml.invalid/login.php",
                "csrf=fixture-csrf-token&username=alice&password=s3cret%26%3D&keeplogged=1", "session=abc123"),
            (HttpMethod.Get, "https://examplehtml.invalid/index.php", null, "session=abc123"));
        http.Requests.Should().OnlyContain(r => r.Options == _direct);
    }

    [Fact]
    public async Task A_redirect_is_followed_as_a_get_that_carries_the_cookie_it_set_and_the_requests_headers()
    {
        var http = new FakeIndexerHttp()
            .ServeContent("login.php", "", "text/html", HttpStatusCode.Found,
                new Dictionary<string, string> { ["Set-Cookie"] = "session=abc123; Path=/", ["Location"] = "/index.php" })
            .Serve("index.php", "examplehtml-index.html");

        var page = await new CardigannSession(http, _direct).FetchAsync(
            new HttpRequestMessage(HttpMethod.Post, "https://examplehtml.invalid/login.php")
            {
                Content = new StringContent("a=1"),
                Headers = { Referrer = new Uri("https://examplehtml.invalid/login.php") },
            }, Ct);

        page.Status.Should().Be(HttpStatusCode.OK);
        page.Url.AbsoluteUri.Should().Be("https://examplehtml.invalid/index.php");
        http.Requests.Select(r => (r.Method, r.Url.AbsoluteUri, r.Cookie)).Should().Equal(
            (HttpMethod.Post, "https://examplehtml.invalid/login.php", null),
            (HttpMethod.Get, "https://examplehtml.invalid/index.php", "session=abc123"));
        foreach (var r in http.Requests)
        {
            r.Headers.Should().ContainKey("Referer").WhoseValue.Should().Be("https://examplehtml.invalid/login.php");
        }
    }

    [Fact]
    public async Task A_cross_origin_redirect_drops_the_authorization_header_but_keeps_the_others()
    {
        var http = new FakeIndexerHttp()
            .ServeContent("start", "", "text/html", HttpStatusCode.Found, new Dictionary<string, string> { ["Location"] = "https://other.invalid/landing" })
            .Serve("landing", "examplehtml-index.html");

        await new CardigannSession(http, _direct).FetchAsync(
            new HttpRequestMessage(HttpMethod.Get, "https://examplehtml.invalid/start")
            {
                Headers =
                {
                    Authorization = new AuthenticationHeaderValue("Bearer", "secret"),
                    Referrer = new Uri("https://examplehtml.invalid/"),
                },
            }, Ct);

        http.Requests.Should().HaveCount(2);
        http.Requests[0].Headers.Should().ContainKey("Authorization");
        http.Requests[1].Url.Host.Should().Be("other.invalid");
        http.Requests[1].Headers.Should().NotContainKey("Authorization").And.ContainKey("Referer");
    }

    [Fact]
    public async Task A_same_origin_redirect_keeps_the_authorization_header()
    {
        var http = new FakeIndexerHttp()
            .ServeContent("start", "", "text/html", HttpStatusCode.Found, new Dictionary<string, string> { ["Location"] = "/landing" })
            .Serve("landing", "examplehtml-index.html");

        await new CardigannSession(http, _direct).FetchAsync(
            new HttpRequestMessage(HttpMethod.Get, "https://examplehtml.invalid/start")
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", "secret") },
            }, Ct);

        http.Requests.Select(r => r.Url.AbsoluteUri).Should().Equal(
            "https://examplehtml.invalid/start", "https://examplehtml.invalid/landing");
        foreach (var r in http.Requests)
        {
            r.Headers.Should().ContainKey("Authorization").WhoseValue.Should().Be("Bearer secret");
        }
    }

    [Fact]
    public async Task A_307_repeats_the_post_and_a_redirect_loop_stops_after_the_limit()
    {
        var http = new FakeIndexerHttp()
            .ServeContent("start", "", "text/html", HttpStatusCode.TemporaryRedirect, new Dictionary<string, string> { ["Location"] = "/loop" })
            .ServeContent("loop", "", "text/html", HttpStatusCode.Found, new Dictionary<string, string> { ["Location"] = "/loop" });

        var page = await new CardigannSession(http, _direct).FetchAsync(
            new HttpRequestMessage(HttpMethod.Post, "https://examplehtml.invalid/start") { Content = new StringContent("a=1") }, Ct);

        page.Status.Should().Be(HttpStatusCode.Found);
        http.Requests.Should().HaveCount(CardigannSession.MaxRedirects + 1);
        http.Requests[1].Should().Match<FakeIndexerRequest>(r => r.Method == HttpMethod.Post && r.Body == "a=1");
        http.Requests.Skip(2).Should().OnlyContain(r => r.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task An_error_on_the_login_page_fails_with_the_sites_message()
    {
        var http = new FakeIndexerHttp().Serve("login.php", "examplehtml-login-error.html");

        var result = await LoginAsync(http);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be(
            "Example HTML rejected the sign-in: Invalid username or password. Check the username and password in the indexer's settings.");
        result.Error.Should().NotContain("s3cret");
    }

    [Fact]
    public async Task A_test_page_without_the_signed_in_marker_fails_the_login()
    {
        var http = new FakeIndexerHttp()
            .Serve("login.php", "examplehtml-login.html")
            .Serve("index.php", "examplehtml-login.html");

        var result = await LoginAsync(http);

        result.Error.Should().StartWith("Example HTML didn't show the account as signed in");
    }

    [Fact]
    public async Task A_login_page_without_the_form_fails_and_names_the_selector()
    {
        var http = new FakeIndexerHttp().Serve("login.php", "examplehtml-index.html");

        var result = await LoginAsync(http);

        result.Error.Should().Contain("no login form (form#login)");
        http.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task An_error_status_fails_with_the_status()
    {
        var http = new FakeIndexerHttp().ServeContent("login.php", "<html>Forbidden</html>", "text/html", HttpStatusCode.Forbidden);

        var result = await LoginAsync(http);

        result.Error.Should().Contain("HTTP 403");
    }

    [Fact]
    public async Task A_public_definition_needs_no_login()
    {
        var http = new FakeIndexerHttp();

        (await LoginAsync(http, "examplejson")).Should().Be(CardigannLoginResult.Ok);
        http.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_post_login_posts_the_inputs_to_the_path()
    {
        var http = new FakeIndexerHttp().ServeContent("takelogin", "<p>Welcome</p>", "text/html", headers: _session);

        var result = await LoginAsync(http, yaml: """
            id: postlogin
            links: [https://post.invalid/]
            settings: [{name: username, type: text}, {name: password, type: password}]
            login:
              path: takelogin.php
              inputs: {user: "{{ .Config.username }}", pass: "{{ .Config.password }}"}
              error: [{selector: "p.error", message: {text: Wrong}}]
            search: {path: s}
            """);

        result.Should().Be(CardigannLoginResult.Ok);
        http.Requests.Single().Should().Be(new FakeIndexerRequest(
            HttpMethod.Post, new Uri("https://post.invalid/takelogin.php"), "user=alice&pass=s3cret%26%3D", _direct));
    }

    [Fact]
    public async Task A_get_login_sends_the_inputs_in_the_query()
    {
        var http = new FakeIndexerHttp().ServeContent("auth", "ok", "text/plain");

        var result = await LoginAsync(http, yaml: """
            id: getlogin
            links: [https://get.invalid/]
            settings: [{name: username, type: text}]
            login: {path: auth, method: get, inputs: {u: "{{ .Config.username }}"}}
            search: {path: s}
            """);

        result.Should().Be(CardigannLoginResult.Ok);
        http.Requests.Single().Url.AbsoluteUri.Should().Be("https://get.invalid/auth?u=alice");
    }

    private const string CookieLogin = """
        id: cookielogin
        links: [https://cookie.invalid/]
        settings: [{name: cookie, type: text}]
        login:
          method: cookie
          inputs: {cookie: "{{ .Config.cookie }}"}
          test: {path: my.php, selector: "a.logout"}
        search: {path: s}
        """;

    [Fact]
    public async Task A_cookie_login_sends_the_users_cookies_to_the_test_page()
    {
        var http = new FakeIndexerHttp().ServeContent("my.php", "<a class=\"logout\">Log out</a>", "text/html");

        var result = await LoginAsync(http, yaml: CookieLogin);

        result.Should().Be(CardigannLoginResult.Ok);
        http.Requests.Single().Cookie.Should().Be("uid=7; pass=abc");
    }

    [Fact]
    public async Task An_empty_cookie_fails_without_a_request()
    {
        var http = new FakeIndexerHttp();
        var definition = CardigannDefinitionLoader.Load(CookieLogin);

        var result = await CardigannLogin.LoginAsync(
            definition, CardigannSettings.Resolve(definition, new Dictionary<string, string>()), new CardigannSession(http, _direct), Ct);

        result.Error.Should().Contain("cookie for cookielogin isn't valid (it's empty)");
        http.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unsupported_login_method_fails_with_the_next_step()
    {
        var result = await LoginAsync(new FakeIndexerHttp(), yaml: """
            id: captcha
            name: Captcha Site
            links: [https://c.invalid/]
            login: {path: l, method: oauth}
            search: {path: s}
            """);

        result.Error.Should().Be(
            "Captcha Site signs in with the 'oauth' method, which MediaMan doesn't support yet. Add the site through Jackett or Prowlarr (Torznab) instead.");
    }

    [Fact]
    public async Task A_timeout_is_thrown_for_the_caller_to_report()
    {
        var login = () => LoginAsync(new FakeIndexerHttp().TimeOut("login.php"));

        await login.Should().ThrowAsync<TaskCanceledException>();
    }
}
