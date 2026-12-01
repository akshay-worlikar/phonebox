using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>Hermes widget: off by default, the phone sends a position (never text), one request per tap, errors without server details.</summary>
public sealed class HermesTests : IDisposable
{
    private readonly string _configPath = Path.Combine(Path.GetTempPath(), $"phonebox-test-{Guid.NewGuid():N}.json");
    private readonly FakeHermes _server = new();

    public void Dispose() { try { File.Delete(_configPath); } catch { } }

    private sealed class FakeHermes : HttpMessageHandler
    {
        public readonly List<(string Method, string Url, string? Auth, string Body)> Calls = [];
        public Func<HttpRequestMessage, Task<HttpResponseMessage>> Respond { get; set; } = _ => Task.FromResult(Json(HttpStatusCode.OK,
            """{"choices":[{"message":{"role":"assistant","content":"  All quiet.  "},"finish_reason":"stop"}]}"""));

        public static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.Method.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return await Respond(request).WaitAsync(ct); // a real handler honours the token
        }
    }

    private HermesClient Client(bool enabled = true, bool pageEnabled = true, string url = "http://192.168.1.20:8642", string key = "k-test", int timeout = 60, object? prompts = null)
    {
        var cfg = new
        {
            hermes = new { enabled, url, key, timeoutSeconds = timeout },
            pages = new[]
            {
                new { id = "home", title = "Home", enabled = pageEnabled, widgets = new object[]
                {
                    new { id = "hm", type = "hermes", x = 0, y = 0, w = 6, h = 3, options = new { prompts = prompts ?? new[] { "Status=Summarize my server status", "Say hi" } } },
                } },
                new { id = "other", title = "Other", enabled = true, widgets = Array.Empty<object>() },
            },
        };
        File.WriteAllText(_configPath, JsonSerializer.Serialize(cfg));
        return new HermesClient(new ConfigStore(_configPath), NullLogger<HermesClient>.Instance, _server);
    }

    private static async Task<HermesResult> Answer(HermesClient c, (string? JobId, string? Error) started) =>
        Assert.IsType<HermesResult>(await c.WaitAsync(started.JobId!, CancellationToken.None, TimeSpan.FromSeconds(5)));

    [Fact]
    public void TheIntegrationIsOffByDefault()
    {
        var cfg = new AgentConfig();
        Assert.False(cfg.Hermes.Enabled);
        Assert.Null(cfg.Hermes.Url);
        Assert.Null(cfg.Hermes.Key);
    }

    [Fact]
    public void AddressesAreNormalizedAndUnsafeOnesRefused()
    {
        Assert.Equal("http://192.168.1.20:8642", HermesClient.NormalizeUrl(" http://192.168.1.20:8642/v1/ "));
        Assert.Equal("https://hermes.example.com/api", HermesClient.NormalizeUrl("https://hermes.example.com/api/"));
        Assert.Null(HermesClient.NormalizeUrl("ftp://host"));
        Assert.Null(HermesClient.NormalizeUrl("http://user:pass@host:8642")); // a password inside the address
        Assert.Null(HermesClient.NormalizeUrl("http://host:8642/?key=abc"));
        Assert.Null(HermesClient.NormalizeUrl(""));
    }

    [Fact]
    public void SettingsWithoutAnAddressSwitchTheIntegrationOff()
    {
        File.WriteAllText(_configPath, """{"hermes":{"enabled":true,"url":"not a url","timeoutSeconds":9999},"pages":[{"id":"home","title":"Home","enabled":true,"widgets":[]}]}""");
        var c = new ConfigStore(_configPath).Get();
        Assert.False(c.Hermes.Enabled);
        Assert.Equal(300, c.Hermes.TimeoutSeconds);
    }

    [Fact]
    public async Task NothingIsSentWhileDisabled()
    {
        var c = Client(enabled: false);
        var (job, error) = c.Start("hm", 0);
        Assert.Null(job);
        Assert.NotNull(error);
        Assert.Empty(_server.Calls);
        await Task.CompletedTask;
    }

    [Fact]
    public void AWidgetOnAHiddenPageGrantsNothing()
    {
        var c = Client(pageEnabled: false);
        Assert.Null(c.Start("hm", 0).JobId);
        Assert.Empty(_server.Calls);
    }

    [Fact]
    public void PromptsAreReadFromTheWidgetLines()
    {
        var w = new WidgetConfig { Options = new() { ["prompts"] = JsonSerializer.SerializeToElement(new[] { "Status=Server status", "  ", "A very long prompt without a label that goes on", "Empty=" }) } };
        var p = HermesClient.PromptsOf(w);
        Assert.Equal([("Status", "Server status"), ("A very long prompt witho…", "A very long prompt without a label that goes on")], p);
    }

    [Fact]
    public async Task AnAnswerIsOneAuthenticatedStatelessRequest()
    {
        var c = Client();
        var r = await Answer(c, c.Start("hm", 0));
        Assert.True(r.Ok);
        Assert.Equal("All quiet.", r.Text);
        var call = Assert.Single(_server.Calls);
        Assert.Equal("POST", call.Method);
        Assert.Equal("http://192.168.1.20:8642/v1/chat/completions", call.Url);
        Assert.Equal("Bearer k-test", call.Auth);
        var body = JsonDocument.Parse(call.Body).RootElement;
        Assert.False(body.GetProperty("stream").GetBoolean());
        Assert.False(body.TryGetProperty("tools", out _)); // no tool definitions from the phone's side
        Assert.Equal("Summarize my server status", body.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("hermes-agent", body.GetProperty("model").GetString());
    }

    [Fact]
    public async Task UnknownPromptPositionsSendNothing()
    {
        var c = Client();
        Assert.NotNull(c.Start("hm", 7).Error);
        Assert.NotNull(c.Start("hm", -1).Error);
        Assert.NotNull(c.Start("nope", 0).Error);
        Assert.Empty(_server.Calls);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task OnlyOneQuestionRunsAtATimeAndNothingIsRetried()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        _server.Respond = _ => gate.Task;
        var c = Client();
        var first = c.Start("hm", 0);
        Assert.NotNull(first.JobId);
        Assert.NotNull(c.Start("hm", 1).Error); // busy
        Assert.Null(await c.WaitAsync(first.JobId!, CancellationToken.None, TimeSpan.FromMilliseconds(50))); // still running: the hold ends empty
        gate.SetResult(FakeHermes.Json(HttpStatusCode.InternalServerError, "{\"error\":\"secret internals\"}"));
        var r = await Answer(c, first);
        Assert.False(r.Ok);
        Assert.Equal("Hermes had an error", r.Error); // the server's own text never reaches the phone
        Assert.Single(_server.Calls);                  // a failure is not retried
    }

    [Theory]
    [InlineData(401, "Hermes refused the key")]
    [InlineData(404, "Hermes has no API server at this address")]
    [InlineData(429, "Hermes is busy; try again in a moment")]
    public async Task HttpFailuresGetShortMessages(int status, string expected)
    {
        _server.Respond = _ => Task.FromResult(FakeHermes.Json((HttpStatusCode)status, "{\"error\":{\"message\":\"Bearer k-test rejected\"}}"));
        var c = Client();
        var r = await Answer(c, c.Start("hm", 0));
        Assert.Equal(expected, r.Error);
        Assert.DoesNotContain("k-test", r.Error);
    }

    [Fact]
    public async Task ASlowServerEndsAtTheConfiguredDeadline()
    {
        _server.Respond = async _ => { await Task.Delay(TimeSpan.FromSeconds(30)); return FakeHermes.Json(HttpStatusCode.OK, "{}"); };
        var c = Client(timeout: 5);
        // the deadline is clamped to 5 s by normalization; the fake never answers, so this proves the request is bounded
        var r = await Answer(c, c.Start("hm", 0));
        Assert.False(r.Ok);
        Assert.Equal("Hermes did not answer in time", r.Error);
    }

    [Fact]
    public async Task CancellingStopsTheRequest()
    {
        _server.Respond = async _ => { await Task.Delay(TimeSpan.FromSeconds(30)); return FakeHermes.Json(HttpStatusCode.OK, "{}"); };
        var c = Client();
        var job = c.Start("hm", 0);
        c.Cancel(job.JobId!);
        var r = await Answer(c, job);
        Assert.Equal("Cancelled", r.Error);
    }

    [Fact]
    public async Task AnUnreachableServerGetsAShortMessage()
    {
        _server.Respond = _ => throw new HttpRequestException("connect failed to 192.168.1.20 with key k-test");
        var c = Client();
        var r = await Answer(c, c.Start("hm", 0));
        Assert.Equal("Could not reach Hermes", r.Error);
    }

    [Theory]
    [InlineData("""{"choices":[{"message":{"content":"x"},"finish_reason":"error"}]}""", false)]
    [InlineData("""{"choices":[{"message":{"content":"x"},"finish_reason":"cancelled"}]}""", false)]
    [InlineData("""{"choices":[{"message":{"content":"partial"},"finish_reason":"length"}]}""", true)]
    [InlineData("""{"choices":[]}""", false)]
    [InlineData("""{"choices":[{"message":{"content":""},"finish_reason":"stop"}]}""", false)]
    public void AnswersAreReadByTheirFinishReason(string json, bool ok) =>
        Assert.Equal(ok, HermesClient.ParseAnswer(JsonDocument.Parse(json).RootElement).Ok);

    [Fact]
    public void LongAnswersAreCutForTheSmallScreen()
    {
        var r = HermesClient.ParseAnswer(JsonDocument.Parse(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = new string('a', 9000) }, finish_reason = "stop" } } })).RootElement);
        Assert.True(r.Ok);
        Assert.Equal(HermesClient.MaxAnswerChars + 1, r.Text!.Length);
    }

    [Fact]
    public async Task TheTestButtonOnlyAsksForTheModelList()
    {
        _server.Respond = _ => Task.FromResult(FakeHermes.Json(HttpStatusCode.OK, "{\"data\":[]}"));
        var c = Client();
        Assert.Equal("ok", await c.TestAsync(new HermesConfig { Url = "http://h:8642/v1", Key = "k-test" }, CancellationToken.None));
        var call = Assert.Single(_server.Calls);
        Assert.Equal(("GET", "http://h:8642/v1/models"), (call.Method, call.Url));
        Assert.Contains("http://", await c.TestAsync(new HermesConfig { Url = "ftp://h" }, CancellationToken.None));
    }

    [Fact]
    public void TheKeyIsNeverPartOfThePhonesConfig()
    {
        var c = new AgentConfig { Hermes = new HermesConfig { Enabled = true, Url = "http://h:8642", Key = "k-secret-value" } };
        Assert.DoesNotContain("k-secret-value", JsonSerializer.Serialize(c.ToPublic()));
    }

    [Fact]
    public void OnlyThePhonesThreeEndpointsAreOnTheWifiList()
    {
        foreach (var ok in new[] { "/api/hermes/ask/hm/0", "/api/hermes/result/abc", "/api/hermes/cancel/abc" })
            Assert.True(Lan.AllowedOverLan(new PathString(ok)), ok);
        Assert.False(Lan.AllowedOverLan(new PathString("/api/hermes/test")));
    }
}
