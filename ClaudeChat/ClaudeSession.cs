using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace ClaudeChat;

public sealed record ResultInfo(
    bool IsError,
    string Subtype,
    string Text,
    string? SessionId,
    IReadOnlyList<string> Denials,
    bool UsageLimit,
    DateTimeOffset? ResetsAt);

/// <summary>Claude Code asks whether a tool may run (control request "can_use_tool", measured
/// 2026-11-13 with --permission-prompt-tool stdio). Suggestion is the first of Claude Code's
/// "permission_suggestions": what "allow all of this kind" would add, or null.</summary>
public sealed record PermissionRequest(
    string RequestId,
    string Tool,
    string DisplayName,
    string Description,
    string? BlockedPath,
    JsonObject Input,
    JsonObject? Suggestion,
    string ToolUseId);

/// <summary>
/// One claude.exe process in print mode with stream-json on both ends.
/// Each line on stdout is one JSON record; each user message is one JSON line on stdin.
/// Every event is raised through <see cref="_post"/>, i.e. on the UI thread.
/// </summary>
public sealed class ClaudeSession : IDisposable
{
    private readonly Action<Action> _post;
    private Process? _process;
    private volatile Process? _killedProcess;
    private StreamWriter? _stdin;
    private readonly object _writeLock = new();
    private readonly LinkedList<string> _stderrTail = new();
    private readonly Dictionary<string, string> _toolNames = new();
    private DateTimeOffset? _lastResetsAt;
    private bool _lastLimitRejected;
    private int _requestCounter;
    private readonly HashSet<string> _deniedByUser = new();

    public string? SessionId { get; private set; }
    public bool IsRunning => _process is { HasExited: false };

    public event Action<string, string>? Initialized;          // sessionId, model
    public event Action<string>? TextDelta;                     // streamed text
    public event Action<string>? AssistantText;                 // one complete text block
    public event Action<string, string>? ToolStarted;           // tool name, summary
    public event Action<string, bool>? ToolFinished;            // tool name, isError
    public event Action<ResultInfo>? Result;
    public event Action<int, string>? Exited;                   // exit code, stderr tail
    /// <summary>5-hour and 7-day usage (0..1) with their reset times; null when not reported.</summary>
    public event Action<double?, DateTimeOffset?, double?, DateTimeOffset?>? Limits;
    /// <summary>Tokens in the context after the last request, and the model's context window.</summary>
    public event Action<long, long>? Context;
    public event Action<string, string>? RemoteEnabled;         // phone session url, its id
    public event Action<string>? RemoteFailed;                  // why
    public event Action<string>? BridgeState;                   // ready, connected, failed…
    public event Action<string, int>? RemoteMessage;            // text typed on the phone, images
    public event Action<PermissionRequest>? PermissionAsked;    // must be answered with AnswerPermission
    /// <summary>A question is no longer open (answered on the phone): request id, or the id of the
    /// tool whose result has arrived. Either may be empty.</summary>
    public event Action<string, string>? PermissionSettled;

    public ClaudeSession(Action<Action> post) { _post = post; }

    public void Start(string exe, string workingDir, IEnumerable<string> args, IDictionary<string, string> env)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        psi.Arguments = Compat.JoinArguments(args);
        foreach (var (k, v) in env) psi.Environment[k] = v;

        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.Start();
        _process = p;
        // ProcessStartInfo has no input encoding here: without this, Croatian letters reach Claude as ANSI.
        _stdin = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

        new Thread(() => ReadStdout(p)) { IsBackground = true, Name = "claude-stdout" }.Start();
        new Thread(() => ReadStderr(p)) { IsBackground = true, Name = "claude-stderr" }.Start();
    }

    public void SendUserMessage(string text)
    {
        var msg = new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = text },
        };
        WriteLine(msg.ToJsonString());
    }

    /// <summary>Asks Claude Code to stop the current turn (SDK control request).</summary>
    public void Interrupt()
    {
        var msg = new JsonObject
        {
            ["type"] = "control_request",
            ["request_id"] = $"cc-{Interlocked.Increment(ref _requestCounter)}",
            ["request"] = new JsonObject { ["subtype"] = "interrupt" },
        };
        WriteLine(msg.ToJsonString());
    }

    /// <summary>Makes this process reachable from the Claude mobile app. With reattachId it returns
    /// to the phone session of an earlier process, which stays open after this one ends.</summary>
    public void EnableRemoteControl(string name, string? reattachId)
    {
        var request = new JsonObject { ["subtype"] = "remote_control", ["enabled"] = true, ["name"] = name, ["keep_session_on_exit"] = true };
        if (reattachId != null) request["reattach_session_id"] = reattachId;
        SendControl("rc", request);
    }

    public void DisableRemoteControl() => SendControl("rc", new JsonObject { ["subtype"] = "remote_control", ["enabled"] = false });

    /// <summary>The answer to a permission request. With widen, the suggestion goes along and
    /// Claude Code applies it, so it does not ask again for the same kind of thing.</summary>
    public void AnswerPermission(PermissionRequest r, bool allow, JsonObject? widen, string denyMessage)
    {
        JsonObject answer;
        if (allow)
        {
            answer = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = r.Input.DeepClone() };
            if (widen != null) answer["updatedPermissions"] = new JsonArray { widen.DeepClone() };
        }
        else
        {
            answer = new JsonObject { ["behavior"] = "deny", ["message"] = denyMessage };
            lock (_deniedByUser) _deniedByUser.Add(r.ToolUseId); // History already says so; the result need not repeat it
        }
        Respond(r.RequestId, answer);
    }

    private void Respond(string requestId, JsonObject answer) => WriteLine(new JsonObject
    {
        ["type"] = "control_response",
        ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = requestId, ["response"] = answer },
    }.ToJsonString());

    private void SendControl(string prefix, JsonObject request)
    {
        var msg = new JsonObject
        {
            ["type"] = "control_request",
            ["request_id"] = $"{prefix}-{Interlocked.Increment(ref _requestCounter)}",
            ["request"] = request,
        };
        WriteLine(msg.ToJsonString());
    }

    private void WriteLine(string line)
    {
        lock (_writeLock)
        {
            try { _stdin?.WriteLine(line); }
            catch (IOException) { /* process gone; Exited reports it */ }
            catch (ObjectDisposedException) { }
        }
    }

    public void Kill()
    {
        var p = _process;
        _process = null;
        if (p == null) return;
        _killedProcess = p; // a deliberate stop is not reported as an unexpected exit
        try { _stdin?.Close(); } catch { }
        try { if (!p.HasExited) Compat.KillTree(p); } catch { }
    }

    public void Dispose() => Kill();

    // ------------------------------------------------------------------ reading

    private void ReadStdout(Process p)
    {
        try
        {
            string? line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                JsonNode? node;
                try { node = JsonNode.Parse(line); }
                catch (JsonException) { continue; }
                if (node is JsonObject obj) Handle(obj);
            }
        }
        catch { }

        try { p.WaitForExit(); } catch { }
        int code = 0;
        try { code = p.ExitCode; } catch { }
        string tail;
        lock (_stderrTail) tail = string.Join(Environment.NewLine, _stderrTail);
        if (!ReferenceEquals(p, _killedProcess))
            _post(() => Exited?.Invoke(code, tail));
    }

    private void ReadStderr(Process p)
    {
        try
        {
            string? line;
            while ((line = p.StandardError.ReadLine()) != null)
                lock (_stderrTail)
                {
                    _stderrTail.AddLast(line);
                    while (_stderrTail.Count > 20) _stderrTail.RemoveFirst();
                }
        }
        catch { }
    }

    private void Handle(JsonObject obj)
    {
        string type = Str(obj, "type");
        switch (type)
        {
            case "system" when Str(obj, "subtype") == "init":
            {
                string id = Str(obj, "session_id");
                string model = Str(obj, "model");
                _post(() => { SessionId = id; Initialized?.Invoke(id, model); });
                break;
            }

            case "system" when Str(obj, "subtype") == "bridge_state":
            {
                string state = Str(obj, "state");
                _post(() => BridgeState?.Invoke(state));
                break;
            }

            case "control_request":
            {
                string requestId = Str(obj, "request_id");
                var request = obj["request"] as JsonObject;
                if (request != null && Str(request, "subtype") == "can_use_tool")
                {
                    var suggestions = request["permission_suggestions"] as JsonArray;
                    JsonObject? first = null;
                    if (suggestions != null) foreach (var s in suggestions) { first = s as JsonObject; if (first != null) break; }
                    string blocked = Str(request, "blocked_path");
                    var asked = new PermissionRequest(requestId, Str(request, "tool_name"),
                        Str(request, "display_name"), Str(request, "description"), blocked.Length > 0 ? blocked : null,
                        request["input"] as JsonObject ?? new JsonObject(), first, Str(request, "tool_use_id"));
                    _post(() => PermissionAsked?.Invoke(asked));
                }
                else
                {
                    // Anything else the window does not handle is answered at once, so Claude Code never waits for it.
                    WriteLine(new JsonObject
                    {
                        ["type"] = "control_response",
                        ["response"] = new JsonObject { ["subtype"] = "error", ["request_id"] = requestId, ["error"] = "Not supported by this host." },
                    }.ToJsonString());
                }
                break;
            }

            case "control_cancel_request":
            {
                // Claude Code withdraws a question it sent, e.g. when it was answered in the mobile app.
                string withdrawn = Str(obj, "request_id");
                _post(() => PermissionSettled?.Invoke(withdrawn, ""));
                break;
            }

            case "control_response":
            {
                if (obj["response"] is not JsonObject response || !Str(response, "request_id").StartsWith("rc-", StringComparison.Ordinal)) break;
                if (Str(response, "subtype") != "success")
                {
                    string why = Str(response, "error");
                    _post(() => RemoteFailed?.Invoke(why));
                }
                else if (response["response"] is JsonObject on && Str(on, "session_url").Length > 0)
                {
                    string url = Str(on, "session_url"), bridge = Str(on, "bridge_session_id");
                    _post(() => RemoteEnabled?.Invoke(url, bridge));
                }
                break;
            }

            case "stream_event":
            {
                var ev = obj["event"] as JsonObject;
                if (ev != null && Str(ev, "type") == "content_block_delta"
                    && ev["delta"] is JsonObject delta && Str(delta, "type") == "text_delta")
                {
                    string text = Str(delta, "text");
                    if (text.Length > 0) _post(() => TextDelta?.Invoke(text));
                }
                break;
            }

            case "assistant":
            {
                if (obj["message"]?["content"] is JsonArray content)
                    foreach (var item in content)
                    {
                        if (item is not JsonObject block) continue;
                        switch (Str(block, "type"))
                        {
                            case "text":
                                string t = Str(block, "text");
                                if (t.Length > 0) _post(() => AssistantText?.Invoke(t));
                                break;
                            case "tool_use":
                                string name = Str(block, "name");
                                string id = Str(block, "id");
                                string summary = Summarize(name, block["input"] as JsonObject);
                                _post(() => { _toolNames[id] = name; ToolStarted?.Invoke(name, summary); });
                                break;
                        }
                    }
                break;
            }

            case "user":
            {
                // Replayed: a message typed here (nothing to do) or on the phone (it carries "origin").
                if (obj["isReplay"]?.GetValueKind() == JsonValueKind.True)
                {
                    if (obj["origin"] is JsonObject)
                    {
                        var (typed, images) = Typed(obj["message"]?["content"]);
                        _post(() => RemoteMessage?.Invoke(typed, images));
                    }
                    break;
                }
                if (obj["message"]?["content"] is JsonArray content)
                    foreach (var item in content)
                        if (item is JsonObject block && Str(block, "type") == "tool_result")
                        {
                            string id = Str(block, "tool_use_id");
                            bool isError = block["is_error"]?.GetValueKind() == JsonValueKind.True;
                            _post(() => PermissionSettled?.Invoke("", id)); // a tool that has a result needs no answer any more
                            _post(() =>
                            {
                                string name = _toolNames.TryGetValue(id, out var n) ? n : "?";
                                ToolFinished?.Invoke(name, isError);
                            });
                        }
                break;
            }

            case "rate_limit_event":
            {
                // { rate_limit_info: { status: "allowed" | "allowed_warning" | "rejected", resetsAt: <epoch s> } }
                var info = obj["rate_limit_info"] as JsonObject ?? obj;
                var reset = FindEpoch(info);
                string status = Str(info, "status");
                // unifiedWindows: { five_hour: { utilization: 0.85, resetsAt }, seven_day: { … } }
                var windows = info["unifiedWindows"] as JsonObject;
                var (five, fiveAt) = Window(windows?["five_hour"] as JsonObject);
                var (week, weekAt) = Window(windows?["seven_day"] as JsonObject);
                _post(() =>
                {
                    if (reset != null) _lastResetsAt = reset;
                    _lastLimitRejected = status == "rejected";
                    if (five != null || week != null) Limits?.Invoke(five, fiveAt, week, weekAt);
                });
                break;
            }

            case "result":
            {
                bool isError = obj["is_error"]?.GetValueKind() == JsonValueKind.True;
                string subtype = Str(obj, "subtype");
                string text = Str(obj, "result");
                if (text.Length == 0 && obj["errors"] is JsonArray errs) text = string.Join(" ", errs);
                string sid = Str(obj, "session_id");

                var denials = new List<string>();
                if (obj["permission_denials"] is JsonArray arr)
                    foreach (var d in arr)
                        if (d is JsonObject dj)
                        {
                            lock (_deniedByUser) if (_deniedByUser.Remove(Str(dj, "tool_use_id"))) continue;
                            string tool = Str(dj, "tool_name");
                            string what = Summarize(tool, dj["tool_input"] as JsonObject);
                            denials.Add(what.Length > 0 ? $"{tool} ({what})" : tool);
                        }

                var (used, window) = ContextOf(obj);
                if (window > 0) _post(() => Context?.Invoke(used, window));

                bool limitByText = isError && LimitDetector.LooksLikeUsageLimit(text);
                var resetFromText = limitByText ? LimitDetector.ParseReset(text, DateTimeOffset.Now) : null;

                _post(() =>
                {
                    bool limit = limitByText || (isError && _lastLimitRejected);
                    var resets = resetFromText ?? (limit ? _lastResetsAt : null);
                    if (sid.Length > 0) SessionId = sid;
                    Result?.Invoke(new ResultInfo(isError, subtype, text, sid.Length > 0 ? sid : null, denials, limit, resets));
                    _lastLimitRejected = false;
                });
                break;
            }
        }
    }

    private static (string Text, int Images) Typed(JsonNode? content)
    {
        if (content is JsonValue v && v.GetValueKind() == JsonValueKind.String) return (v.GetValue<string>(), 0);
        var text = new StringBuilder();
        int images = 0;
        if (content is JsonArray blocks)
            foreach (var item in blocks)
            {
                if (item is not JsonObject block) continue;
                if (Str(block, "type") == "text") text.Append(Str(block, "text"));
                else if (Str(block, "type") == "image") images++;
            }
        return (text.ToString(), images);
    }

    private static string Str(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : "";

    private static (double?, DateTimeOffset?) Window(JsonObject? w)
    {
        if (w == null) return (null, null);
        double? u = w["utilization"] is JsonValue v && v.TryGetValue<double>(out double d) ? d : null;
        return (u, FindEpoch(w));
    }

    /// <summary>
    /// The context after the turn = what the last request sent (fresh, cached and newly cached
    /// input) plus what it answered; the window comes from modelUsage.
    /// </summary>
    private static (long used, long window) ContextOf(JsonObject result)
    {
        long N(JsonNode? n, string k) => n?[k] is JsonValue v && v.TryGetValue<long>(out long x) ? x : 0;
        var usage = result["usage"] as JsonObject;
        JsonNode? last = usage?["iterations"] is JsonArray it && it.Count > 0 ? it[it.Count - 1] : usage;
        long used = N(last, "input_tokens") + N(last, "cache_read_input_tokens")
                  + N(last, "cache_creation_input_tokens") + N(last, "output_tokens");
        long window = 0;
        if (result["modelUsage"] is JsonObject models)
            foreach (var (_, m) in models) window = Math.Max(window, N(m, "contextWindow"));
        return (used, window);
    }

    private static DateTimeOffset? FindEpoch(JsonObject obj)
    {
        foreach (var key in new[] { "resetsAt", "resets_at", "reset_at", "resetAt" })
            if (obj[key] is JsonValue v)
            {
                if (v.TryGetValue<long>(out long s)) return DateTimeOffset.FromUnixTimeSeconds(s > 10_000_000_000 ? s / 1000 : s);
                if (v.TryGetValue<double>(out double d)) return DateTimeOffset.FromUnixTimeSeconds((long)d);
            }
        return null;
    }

    /// <summary>One short line about what a tool is doing, for the Live field.</summary>
    private static string Summarize(string tool, JsonObject? input)
    {
        if (input == null) return "";
        string[] preferred = tool switch
        {
            "Bash" or "PowerShell" => ["command"],
            "Read" or "Edit" or "Write" or "NotebookEdit" => ["file_path", "notebook_path"],
            "Grep" or "Glob" => ["pattern"],
            "WebFetch" => ["url"],
            "WebSearch" => ["query"],
            "Agent" or "Task" => ["description"],
            _ => ["description", "command", "file_path", "path", "url", "query", "pattern"],
        };
        foreach (var key in preferred)
            if (input[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String)
                return Shorten(v.GetValue<string>());
        foreach (var (_, value) in input)
            if (value is JsonValue v && v.GetValueKind() == JsonValueKind.String)
                return Shorten(v.GetValue<string>());
        return "";
    }

    private static string Shorten(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length > 140 ? s.Substring(0, 140) + "…" : s;
    }
}
