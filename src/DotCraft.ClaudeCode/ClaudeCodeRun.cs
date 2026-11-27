using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using DotCraft.Configuration;
using Microsoft.Extensions.AI;

namespace DotCraft.ClaudeCode;

internal sealed class ClaudeCodeRun : IAsyncDisposable
{
    private const string WebSearch = "WebSearch";
    private readonly PrivateDirectory _files;
    private readonly ClaudeCodeSettings _settings;
    private readonly string _work;
    private readonly string? _resume;
    private readonly bool _forkSession;
    private readonly ClaudeCodeLimits _limits;
    private readonly CancellationTokenSource _stopping;
    private readonly ClaudeCodeMcpServer _mcp;
    private readonly object _state = new();
    private ClaudeCodeProcess? _process;
    private Task? _reader;
    private ClaudeCodeRequest _request;
    private ClaudeCodeStreamDecoder _decoder;
    private Channel<ChatResponseUpdate> _output = NewChannel();
    private JsonArray? _expected;
    private PendingControl? _control;
    private int _busy = 1;
    private int _disposed;
    public DateTimeOffset LastUsed { get; private set; } = DateTimeOffset.UtcNow;
    public bool IsBusy => Volatile.Read(ref _busy) != 0;
    public bool IsWaiting => _expected is not null && !_stopping.IsCancellationRequested;
    public ChannelReader<ChatResponseUpdate> Output => _output.Reader;
    public string? SessionId { get; private set; }
    public string Fingerprint => _request.Fingerprint;
    public JsonArray? Expected => _expected;
    public bool CanShelve => IsWaiting && !AwaitingTools && SessionId is not null;

    public ClaudeCodeRun(ClaudeCodeSettings settings, string root, string work, ClaudeCodeLimits limits,
        ClaudeCodeRequest request, CancellationToken stopping, string? resume = null, bool forkSession = false)
    {
        _settings = settings;
        _work = work;
        _resume = resume;
        _forkSession = forkSession;
        SessionId = forkSession ? null : resume;
        _limits = limits;
        _request = request;
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _files = new(root);
        _mcp = new(request.Tools, _stopping.Token);
        _decoder = new(request.Tools, _mcp, _limits);
    }

    public async Task<bool> StartAsync(JsonObject input, CancellationToken ct)
    {
        await _mcp.StartAsync(ct);
        var prompt = await _files.WriteAsync("system.txt", _request.SystemPrompt, ct);
        var config = await _files.WriteAsync("mcp.json", _mcp.Configuration.ToJsonString(), ct);
        var arguments = new List<string>
        {
            "-p", "--input-format", "stream-json", "--output-format", "stream-json",
            "--include-partial-messages", "--verbose", "--model", _request.Runtime.Model,
            "--tools", _request.Tools.Count > 0 ? WebSearch : "", "--strict-mcp-config", "--mcp-config", config,
            "--setting-sources", "", "--append-system-prompt-file", prompt
        };
        if (_resume is not null)
        {
            arguments.Add("--resume");
            arguments.Add(_resume);
            if (_forkSession) arguments.Add("--fork-session");
        }
        if (_request.Tools.Count > 0)
        {
            arguments.Add("--allowedTools");
            arguments.Add(string.Join(",", _request.Tools.WireNames.Append(WebSearch)));
        }
        var environment = new Dictionary<string, string> { ["CLAUDE_CODE_DISABLE_GIT_INSTRUCTIONS"] = "1" };
        if (_request.MaxOutputTokens is { } maximum)
            environment["CLAUDE_CODE_MAX_OUTPUT_TOKENS"] = maximum.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (_request.Effort == ProviderReasoningEffort.None) environment["CLAUDE_CODE_DISABLE_THINKING"] = "1";
        else if (_request.Effort is { } effort)
        {
            arguments.Add("--effort");
            arguments.Add(effort.ToToken());
        }
        _process = new(_settings, _work, arguments, environment);
        _reader = ReadAsync();
        if (_resume is not null)
        {
            try
            {
                if (!await ControlAsync("initialize", ct)) return false;
            }
            catch (Exception exception) when (exception is IOException or TimeoutException) { return false; }
        }
        await _process.WriteAsync(input, ct);
        return true;
    }

    public async Task<bool> TryResumeAsync(ClaudeCodeRequest request, CancellationToken ct)
    {
        JsonObject? input = null;
        FunctionResultContent[] results = [];
        lock (_state)
        {
            if (!IsWaiting || _request.Fingerprint != request.Fingerprint || request.After(_expected!) is not { } added) return false;
            var pending = _decoder.CallIds;
            if (pending.Count > 0)
            {
                if (_request.TurnId != request.TurnId) return false;
                var toolResults = added.TakeWhile(n => n?["role"]?.GetValue<string>() == "tool" && n["content"]?["CallId"] is not null).Count();
                if (toolResults != pending.Count) return false;
                results = request.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().TakeLast(toolResults).ToArray();
                if (results.Length != toolResults || !pending.ToHashSet(StringComparer.Ordinal).SetEquals(results.Select(r => r.CallId))) return false;
                if (added.Length > toolResults && (input = ClaudeCodeRequest.UserInput(added[toolResults..])) is null) return false;
            }
            else if ((input = ClaudeCodeRequest.UserInput(added)) is null) return false;
            Volatile.Write(ref _busy, 1);
            _request = request;
            _expected = null;
            _output = NewChannel();
            _decoder = new(request.Tools, _mcp, _limits);
        }

        if (input is not null)
        {
            try
            {
                await _process!.WriteAsync(input, ct);
                // A control reply confirms the CLI consumed the preceding input before MCP can unblock it.
                if (results.Length > 0 && !await ControlAsync("mcp_status", ct)) return false;
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException) { return false; }
        }
        foreach (var result in results) _mcp.Complete(result.CallId, result.Result, result.Exception is not null);
        return true;
    }

    private async Task<bool> ControlAsync(string subtype, CancellationToken ct)
    {
        var control = new PendingControl(Guid.NewGuid().ToString("N"));
        Volatile.Write(ref _control, control);
        try
        {
            await _process!.WriteAsync(new() { ["type"] = "control_request", ["request_id"] = control.Id,
                ["request"] = new JsonObject { ["subtype"] = subtype } }, ct);
            return await control.Reply.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        finally { Volatile.Write(ref _control, null); }
    }

    public bool AwaitingTools => _decoder.CallIds.Count > 0;

    public void Release()
    {
        LastUsed = DateTimeOffset.UtcNow;
        Volatile.Write(ref _busy, 0);
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _process!.Output.ReadLineAsync(_stopping.Token) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var document = JsonDocument.Parse(line);
                var message = document.RootElement;
                switch (message.GetProperty("type").GetString())
                {
                    case "system" when message.TryGetProperty("session_id", out var session) && session.ValueKind == JsonValueKind.String:
                        SessionId = session.GetString();
                        break;
                    case "control_response":
                        var response = message.GetProperty("response");
                        if (Volatile.Read(ref _control) is { } control &&
                            response.GetProperty("request_id").GetString() == control.Id)
                            control.Reply.TrySetResult(response.GetProperty("subtype").GetString() == "success");
                        continue;
                }
                var decoder = _decoder;
                var output = _output;
                foreach (var update in decoder.Read(message))
                    await output.Writer.WriteAsync(update, _stopping.Token);
                lock (_state)
                {
                    if (!ReferenceEquals(decoder, _decoder)) continue;
                    if (decoder.ToolBoundary || decoder.FinalResult)
                    {
                        _expected = ClaudeCodeRequest.Snapshot(_request.Messages.Append(new ChatMessage(ChatRole.Assistant, decoder.Contents)), reasoning: false);
                        output.Writer.TryComplete();
                    }
                }
            }
            throw new IOException("ClaudeCode.UnexpectedExit: The CLI closed its output.");
        }
        catch (Exception exception)
        {
            Volatile.Read(ref _control)?.Reply.TrySetException(new IOException("ClaudeCode.UnexpectedExit: The CLI ended before replying.", exception));
            lock (_state)
            {
                _expected = null;
                _output.Writer.TryComplete(exception);
            }
        }
    }

    private sealed record PendingControl(string Id)
    {
        public TaskCompletionSource<bool> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static Channel<ChatResponseUpdate> NewChannel() => Channel.CreateBounded<ChatResponseUpdate>(new BoundedChannelOptions(256)
    {
        SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = false
    });

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _stopping.CancelAsync();
        if (_process is not null) await _process.DisposeAsync();
        if (_reader is not null) await _reader;
        await _mcp.DisposeAsync();
        await _files.DisposeAsync();
        _stopping.Dispose();
    }
}
