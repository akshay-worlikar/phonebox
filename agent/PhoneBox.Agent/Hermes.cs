using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>What the phone gets back for a Hermes question: the answer, or a short reason without server details.</summary>
public sealed record HermesResult(bool Ok, string? Text, string? Error);

/// <summary>
/// Hermes Agent over its OpenAI-compatible API server (Settings › General › Hermes). Hermes runs on a computer the user
/// chose, never on the phone. The phone only taps a prompt that is written in a Hermes widget on this computer and
/// sends its position; the prompt text sent to Hermes, the address and the key are read from this computer's settings, and the key never goes to the phone.
/// Every request is one user action: no polling, no background work, no automatic retry (a Hermes turn may have side
/// effects, so asking twice is the user's decision). Prompts, answers and the key are not logged; an answer waits in memory only until the phone has fetched it or the next question starts.
/// </summary>
public sealed class HermesClient
{
    public const int MaxPrompts = 12;
    public const int MaxPromptChars = 2000;
    public const int MaxAnswerChars = 4000;
    /// <summary>One hold of a result request; the phone's bridge gives up on a request after 20 seconds.</summary>
    internal static readonly TimeSpan HoldFor = TimeSpan.FromSeconds(12);

    private readonly ConfigStore _config;
    private readonly ILogger<HermesClient> _log;
    private readonly HttpClient _http;
    private readonly object _gate = new();
    private Job? _job;

    private sealed class Job(string id, CancellationTokenSource cts)
    {
        public string Id { get; } = id;
        public CancellationTokenSource Cts { get; } = cts;
        public Task<HermesResult> Work { get; set; } = Task.FromResult(new HermesResult(false, null, "Not started"));
    }

    public HermesClient(ConfigStore config, ILogger<HermesClient> log) : this(config, log, null) { }

    internal HermesClient(ConfigStore config, ILogger<HermesClient> log, HttpMessageHandler? handler)
    {
        _config = config;
        _log = log;
        // no redirects: a redirect must not carry the key to another host. The deadline is per request (see RunAsync).
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>The address as Hermes serves it: http(s) only, no user name or password, no trailing slash or /v1.</summary>
    public static string? NormalizeUrl(string? url)
    {
        var text = url?.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.UserInfo.Length > 0
            || u.Query.Length > 0 || u.Fragment.Length > 0) return null;
        var path = u.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) path = path[..^3];
        return u.GetLeftPart(UriPartial.Authority) + path;
    }

    /// <summary>
    /// The prompts of a Hermes widget, one per line: "Label=Prompt", or just the prompt (its first words are the label).
    /// The phone refers to one by its position in this list.
    /// </summary>
    public static IReadOnlyList<(string Label, string Prompt)> PromptsOf(WidgetConfig w)
    {
        var list = new List<(string, string)>();
        if (w.Opt("prompts") is { ValueKind: JsonValueKind.Array } lines)
            foreach (var line in lines.EnumerateArray())
            {
                if (line.ValueKind != JsonValueKind.String) continue;
                var text = line.GetString()!.Trim();
                if (text.Length == 0) continue;
                var eq = text.IndexOf('=');
                var label = eq > 0 ? text[..eq].Trim() : "";
                var prompt = eq > 0 ? text[(eq + 1)..].Trim() : text;
                if (prompt.Length == 0) continue;
                if (label.Length == 0) label = prompt.Length <= 24 ? prompt : prompt[..24].TrimEnd() + "…";
                list.Add((label, prompt.Length <= MaxPromptChars ? prompt : prompt[..MaxPromptChars]));
                if (list.Count >= MaxPrompts) break;
            }
        return list;
    }

    private static WidgetConfig? FindWidget(AgentConfig cfg, string widgetId) =>
        cfg.Widgets(enabledPagesOnly: true).FirstOrDefault(w => w.Type == "hermes" && w.Id == widgetId);

    /// <summary>Starts one question. Only one runs at a time; returns the job id, or why it did not start.</summary>
    public (string? JobId, string? Error) Start(string widgetId, int index)
    {
        var cfg = _config.Get();
        var h = cfg.Hermes;
        if (!h.Enabled) return (null, "Hermes is turned off in Settings › General");
        if (NormalizeUrl(h.Url) is not { } baseUrl) return (null, "Set the Hermes address in Settings › General");
        if (FindWidget(cfg, widgetId) is not { } w) return (null, "This Hermes widget is not on an enabled page");
        var prompts = PromptsOf(w);
        if (index < 0 || index >= prompts.Count) return (null, "That prompt no longer exists");
        lock (_gate)
        {
            if (_job is { Work.IsCompleted: false }) return (null, "Hermes is still answering the last question");
            var cts = new CancellationTokenSource();
            var job = new Job(Guid.NewGuid().ToString("N"), cts);
            job.Work = RunAsync(baseUrl, h.Key, string.IsNullOrWhiteSpace(h.Model) ? "hermes-agent" : h.Model!,
                prompts[index].Prompt, TimeSpan.FromSeconds(h.TimeoutSeconds), cts.Token);
            _job = job;
            return (job.Id, null);
        }
    }

    /// <summary>
    /// Waits up to <see cref="HoldFor"/> for the job: one request that returns the moment Hermes answers, so the phone
    /// does not poll. Null while it still runs; the result is handed out once and then dropped.
    /// </summary>
    public async Task<HermesResult?> WaitAsync(string jobId, CancellationToken ct, TimeSpan? hold = null)
    {
        Job? job;
        lock (_gate) job = _job is { } j && j.Id == jobId ? j : null;
        if (job is null) return new HermesResult(false, null, "That question is no longer running");
        try { await job.Work.WaitAsync(hold ?? HoldFor, ct); }
        catch (TimeoutException) { return null; }
        catch (OperationCanceledException) { return null; } // the phone went away; the job keeps its own deadline
        var result = await job.Work;
        lock (_gate) if (_job == job) _job = null;
        job.Cts.Dispose();
        return result;
    }

    /// <summary>Stops the running question (the widget went away or the user cancelled).</summary>
    public void Cancel(string jobId)
    {
        lock (_gate)
            if (_job is { } j && j.Id == jobId)
            {
                try { j.Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
    }

    private async Task<HermesResult> RunAsync(string baseUrl, string? key, string model, string prompt, TimeSpan timeout, CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(timeout);
        try
        {
            // stateless, a single user turn, and no "tools" field: the phone adds nothing beyond the user's own prompt
            var body = JsonSerializer.Serialize(new
            {
                model,
                messages = new[] { new { role = "user", content = prompt } },
                stream = false,
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/v1/chat/completions") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (!string.IsNullOrEmpty(key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!resp.IsSuccessStatusCode) return new HermesResult(false, null, StatusMessage(resp.StatusCode));
            await using var stream = await resp.Content.ReadAsStreamAsync(deadline.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token);
            return ParseAnswer(doc.RootElement);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return new HermesResult(false, null, "Cancelled"); }
        catch (OperationCanceledException) { return new HermesResult(false, null, "Hermes did not answer in time"); }
        catch (HttpRequestException) { return new HermesResult(false, null, "Could not reach Hermes"); }
        catch (JsonException) { return new HermesResult(false, null, "Hermes sent an answer this app cannot read"); }
        catch (Exception e)
        {
            _log.LogWarning("Hermes request failed: {Type}", e.GetType().Name); // the type only: never the text of the request or answer
            return new HermesResult(false, null, "Hermes request failed");
        }
    }

    internal static HermesResult ParseAnswer(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0 || choices[0].ValueKind != JsonValueKind.Object)
            return new HermesResult(false, null, "Hermes sent an answer this app cannot read");
        var choice = choices[0];
        var finish = choice.TryGetProperty("finish_reason", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        if (finish == "cancelled") return new HermesResult(false, null, "Hermes cancelled the run");
        if (finish == "error") return new HermesResult(false, null, "Hermes could not finish the run");
        var text = choice.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object
            && m.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(text)) return new HermesResult(false, null, "Hermes sent an empty answer");
        // "length" with text is a usable answer that stopped short (Hermes' iteration budget)
        return new HermesResult(true, text.Length <= MaxAnswerChars ? text : text[..MaxAnswerChars] + "…", null);
    }

    internal static string StatusMessage(HttpStatusCode code) => (int)code switch
    {
        401 or 403 => "Hermes refused the key",
        404 => "Hermes has no API server at this address",
        408 or 504 => "Hermes did not answer in time",
        429 => "Hermes is busy; try again in a moment",
        >= 500 => "Hermes had an error",
        _ => "Hermes refused the request (" + (int)code + ")",
    };

    /// <summary>Settings › General › Hermes › Test: asks for the model list (no agent run), with the settings on the page.</summary>
    public async Task<string> TestAsync(HermesConfig c, CancellationToken ct)
    {
        if (NormalizeUrl(c.Url) is not { } baseUrl) return "Enter an http:// or https:// address, for example http://192.168.1.20:8642";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/v1/models");
            if (!string.IsNullOrWhiteSpace(c.Key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", c.Key.Trim());
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            return resp.IsSuccessStatusCode ? "ok" : StatusMessage(resp.StatusCode);
        }
        catch (OperationCanceledException) { return "Hermes did not answer in time"; }
        catch (HttpRequestException) { return "Could not reach Hermes"; }
    }
}
