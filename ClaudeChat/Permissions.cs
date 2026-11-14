using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ClaudeChat.Native;

namespace ClaudeChat;

/// <summary>
/// The permission dialog (author, 2026-11-13): what the user's Claude Code settings do not allow is
/// asked here instead of being refused. Allow, Allow all of this kind, Do not allow; the question and
/// the wider choice are worded after the tool and Claude Code's own suggestion. Claude Code waits
/// for the answer, so several requests at once are asked one after another.
/// </summary>
internal sealed partial class MainWindow
{
    private const int PermAlways = FormSaveLater; // the third bottom button of a form
    private readonly Queue<(ClaudeSession Session, PermissionRequest Request)> _permQueue = new();
    private bool _permOpen;
    /// <summary>"All file changes in this conversation" lives here as well: the window restarts the
    /// process (model, effort, Chrome), and Claude Code's own "session" ends with the process.</summary>
    private bool _acceptEditsHere;
    // The question on screen, so that it can be closed when it is answered elsewhere.
    private Form? _permForm;
    private PermissionRequest? _permShown;
    private bool _permWithdrawn;

    private void OnPermissionAsked(PermissionRequest r)
    {
        if (_session == null) return;
        _permQueue.Enqueue((_session, r));
        if (!_permOpen) ShowPendingPermissions();
    }

    /// <summary>Answered on the phone (Claude Code withdraws the question), or the tool already has a
    /// result: the dialog closes by itself, and a waiting question is dropped. Both ids may be empty.</summary>
    private void OnPermissionSettled(string requestId, string toolUseId)
    {
        bool Matches(PermissionRequest r) =>
            (requestId.Length > 0 && r.RequestId == requestId) || (toolUseId.Length > 0 && r.ToolUseId == toolUseId);
        if (_permShown != null && _permForm != null && Matches(_permShown))
        {
            _permWithdrawn = true;
            _permForm.Done = true;
            Win32.PostMessageW(_permForm.Hwnd, 0 /* WM_NULL: wake the dialog's loop */, IntPtr.Zero, IntPtr.Zero);
        }
        if (_permQueue.Any(q => Matches(q.Request)))
        {
            var keep = _permQueue.Where(q => !Matches(q.Request)).ToList();
            _permQueue.Clear();
            foreach (var q in keep) _permQueue.Enqueue(q);
        }
    }

    /// <summary>At the end of a turn nothing can still be waiting for an answer.</summary>
    private void SettleAllPermissions()
    {
        _permQueue.Clear();
        if (_permShown != null) OnPermissionSettled(_permShown.RequestId, "");
    }

    private void ShowPendingPermissions()
    {
        while (_permQueue.Count > 0)
        {
            var (session, r) = _permQueue.Dequeue();
            if (session != _session || !session.IsRunning) continue;
            var (question, summary) = DescribePermission(r);
            string? wider = WiderLabel(r);

            _permOpen = true;
            UpdateTypingSound();
            AddLive(_loc["live.permission"]);
            PlayQuestion();
            if (!WindowActive) { FlashTaskbar(); _speech.Speak(_loc["perm.background"], false); }
            _permShown = r;
            _permWithdrawn = false;
            int choice = AskPermission(question, wider);
            _permOpen = false;
            _permShown = null;
            if (_permWithdrawn)
            {
                // Claude Code has its answer already; answering again would be an error.
                AddEntry(_loc["role.system"], _loc.Format("perm.elsewhere", summary));
                UpdateTypingSound();
                continue;
            }

            bool allow = choice != FormCancel, widen = allow && choice == PermAlways && wider != null;
            if (widen && Str(r.Suggestion, "type") == "setMode") _acceptEditsHere = true;
            session.AnswerPermission(r, allow, widen ? Widened(r.Suggestion!) : null, "The user declined this in the permission dialog.");
            AddEntry(_loc["role.system"], _loc.Format(!allow ? "perm.denied" : widen ? "perm.allowedAll" : "perm.allowed", summary));
            UpdateTypingSound();
        }
    }

    private static string Str(JsonObject? o, string key) => o?[key]?.ToString() ?? "";

    /// <summary>The question for the dialog and one line for History.</summary>
    private (string Question, string Summary) DescribePermission(PermissionRequest r)
    {
        string In(string key) => Str(r.Input, key);
        string FirstLine(string s, int max) { s = s.Split('\n')[0].Trim(); return s.Length > max ? s.Substring(0, max) + "…" : s; }
        string question, summary;
        switch (r.Tool)
        {
            case "Write":
            case "Edit":
            case "MultiEdit":
            case "NotebookEdit":
            {
                string path = In("file_path").Length > 0 ? In("file_path") : In("notebook_path");
                string key = r.Tool == "Write" && !File.Exists(path) ? "perm.write" : "perm.edit";
                question = _loc.Format(key, Path.GetFileName(path), Path.GetDirectoryName(path) ?? "");
                summary = _loc.Format(key + ".short", path);
                break;
            }
            case "Bash":
            case "PowerShell":
            {
                string command = In("command");
                (question, summary) = DescribeCommand(command, In("description"));
                // The exact command last, for whoever wants to check it (author: plain words first).
                question += "\n" + _loc.Format("perm.cmd.exact", command);
                return (question, summary);
            }
            case "WebFetch":
                question = _loc.Format("perm.fetch", In("url"));
                summary = question;
                break;
            case "WebSearch":
                question = _loc.Format("perm.search", In("query"));
                summary = question;
                break;
            case "Read":
            case "Glob":
            case "Grep":
            {
                string path = r.BlockedPath ?? (In("file_path").Length > 0 ? In("file_path") : In("path"));
                question = _loc.Format("perm.read", path.Length > 0 ? path : r.Description);
                summary = question;
                break;
            }
            default:
            {
                string name = r.DisplayName.Length > 0 ? r.DisplayName : r.Tool;
                question = _loc.Format("perm.other", name);
                if (r.Description.Length > 0) question += "\n" + r.Description;
                summary = _loc.Format("perm.other", name);
                break;
            }
        }
        if (r.BlockedPath != null && r.Tool is not ("Read" or "Glob" or "Grep"))
            question += "\n" + _loc.Format("perm.outside", r.BlockedPath);
        return (question, summary);
    }

    /// <summary>Told to Claude on every start: the description of a shell command is what the
    /// permission dialog shows when it cannot word the command itself.</summary>
    private const string PermissionNote =
        "When you run a shell command, write its description field in the language the user writes in, as one short plain " +
        "sentence a person who does not program understands, without paths or code where possible (for example: Obriši probnu datoteku). " +
        "It is read aloud in the permission dialog.";

    /// <summary>A shell command in plain words (author, 2026-11-14: the raw command was "Egyptian and
    /// Sanskrit"). The usual file and git commands are worded here; anything else by Claude's description.</summary>
    private (string Question, string Summary) DescribeCommand(string command, string why)
    {
        // Only the first statement decides; a check or an echo after it does not change what is asked.
        string first = Regex.Split(command.Trim(), @"\s*(?:;|&&|\|\||\r?\n)\s*")[0].Trim();
        var m = Regex.Match(first, @"^(?<verb>[\w-]+)(?<rest>.*)$");
        string verb = m.Groups["verb"].Value.ToLowerInvariant(), rest = m.Groups["rest"].Value;
        var paths = PathArguments(rest);

        string? key = verb switch
        {
            "remove-item" or "rm" or "del" or "erase" or "rmdir" or "rd" or "ri" when paths.Count > 0 => "perm.cmd.delete",
            "mkdir" or "md" when paths.Count > 0 => "perm.cmd.mkdir",
            "new-item" when paths.Count > 0 && Regex.IsMatch(rest, @"-ItemType\s+['""]?Directory", RegexOptions.IgnoreCase) => "perm.cmd.mkdir",
            "move-item" or "mv" or "move" or "mi" when paths.Count == 2 => "perm.cmd.move",
            "copy-item" or "cp" or "copy" or "cpi" when paths.Count == 2 => "perm.cmd.copy",
            "git" when Regex.IsMatch(rest, @"^\s+push\b") => "perm.cmd.push",
            "git" when Regex.IsMatch(rest, @"^\s+commit\b") => "perm.cmd.commit",
            _ => null,
        };
        if (key == "perm.cmd.mkdir")
            return (_loc.Format(key, Item(paths[0], folderKnown: true)), _loc.Format(key + ".short", paths[0]));
        if (key is "perm.cmd.move" or "perm.cmd.copy")
            return (_loc.Format(key, Item(paths[0]), paths[1]), _loc.Format(key + ".short", paths[0], paths[1]));
        if (key == "perm.cmd.delete")
        {
            string what = paths.Count == 1 ? Item(paths[0]) : _loc.Format("perm.items", paths.Count, string.Join(", ", paths.Select(p => Path.GetFileName(p.TrimEnd('\\', '/')))));
            return (_loc.Format(key, what), _loc.Format(key + ".short", string.Join(", ", paths)));
        }
        if (key != null) return (_loc[key], _loc[key + ".short"]);

        why = why.Trim().TrimEnd('.');
        if (why.Length > 0) return (_loc.Format("perm.cmd.described", why), _loc.Format("perm.cmd.described.short", why));
        string shortCommand = first.Length > 100 ? first.Substring(0, 100) + "…" : first;
        return (_loc["perm.command"], _loc.Format("perm.command.short", shortCommand));
    }

    /// <summary>The paths among a command's arguments: quoted or bare words that are not switches
    /// (nor the value of a switch that is not about paths).</summary>
    private static List<string> PathArguments(string rest)
    {
        var result = new List<string>();
        var tokens = Regex.Matches(rest, @"'([^']*)'|""([^""]*)""|(\S+)").Cast<Match>()
            .Select(t => t.Groups[1].Success ? t.Groups[1].Value : t.Groups[2].Success ? t.Groups[2].Value : t.Groups[3].Value).ToList();
        string[] pathSwitches = { "-path", "-literalpath", "-destination", "-name" };
        for (int i = 0; i < tokens.Count; i++)
        {
            string t = tokens[i];
            if (t.StartsWith("-", StringComparison.Ordinal) || (t.StartsWith("/", StringComparison.Ordinal) && t.Length <= 3))
            {
                // A switch with a value that is not a path: skip the value too.
                if (!pathSwitches.Contains(t.ToLowerInvariant()) && !t.Contains(':') && i + 1 < tokens.Count
                    && Regex.IsMatch(t, "^-(ItemType|ErrorAction|Filter|Include|Exclude|Depth|Encoding|Value|Force)$", RegexOptions.IgnoreCase)
                    && !t.Equals("-Force", StringComparison.OrdinalIgnoreCase))
                    i++;
                continue;
            }
            if (t.StartsWith("$", StringComparison.Ordinal) || t == "|") continue;
            result.Add(t);
        }
        return result;
    }

    /// <summary>"the file proba.txt in the folder Nemoviz CC", as far as the disk can tell.</summary>
    private string Item(string path, bool folderKnown = false)
    {
        string full;
        try { full = Path.IsPathRooted(path) ? path : Path.Combine(_project, path); } catch (ArgumentException) { return path; }
        string name = Path.GetFileName(full.TrimEnd('\\', '/')), dir = Path.GetFileName(Path.GetDirectoryName(full.TrimEnd('\\', '/')) ?? "");
        if (name.Length == 0) return path;
        if (folderKnown) return _loc.Format("perm.item.newFolder", name, dir);
        if (Directory.Exists(full)) return _loc.Format("perm.item.folder", name, dir);
        if (File.Exists(full)) return _loc.Format("perm.item.file", name, dir);
        return _loc.Format("perm.item.plain", name, dir);
    }

    /// <summary>The text of the wider choice, from Claude Code's suggestion; null when there is none.</summary>
    private string? WiderLabel(PermissionRequest r)
    {
        var s = r.Suggestion;
        if (s == null) return null;
        switch (Str(s, "type"))
        {
            case "setMode" when Str(s, "mode") == "acceptEdits":
                return _loc["perm.all.edits"];
            case "setMode":
                return null; // another mode is not a choice to make in passing
            case "addDirectories":
            {
                // Only the folder's name on the button; the question above has the whole path.
                string dir = (s["directories"] as JsonArray)?.FirstOrDefault()?.ToString() ?? "";
                string name = Path.GetFileName(dir.TrimEnd('\\', '/'));
                return _loc.Format("perm.all.folder", name.Length > 0 ? name : dir);
            }
            case "addRules":
            {
                var rule = (s["rules"] as JsonArray)?.FirstOrDefault() as JsonObject;
                string tool = Str(rule, "toolName"), content = Str(rule, "ruleContent");
                if (tool == "WebFetch" && content.StartsWith("domain:", StringComparison.Ordinal))
                    return _loc.Format("perm.all.site", content.Substring(7));
                if (tool is "Bash" or "PowerShell" && content.Length > 0)
                    return _loc.Format("perm.all.command", content.EndsWith(":*", StringComparison.Ordinal) ? content.Substring(0, content.Length - 2) : content);
                return _loc.Format("perm.all.tool", tool.Length > 0 ? tool : r.DisplayName);
            }
            default:
                return _loc["perm.all.kind"];
        }
    }

    /// <summary>Rules and folders are kept for the project (.claude\settings.local.json), as Claude Code
    /// does with "don't ask again"; a mode stays for the conversation (see _acceptEditsHere).</summary>
    private static JsonObject Widened(JsonObject suggestion)
    {
        var copy = (JsonObject)suggestion.DeepClone();
        if (Str(copy, "type") is "addRules" or "addDirectories") copy["destination"] = "localSettings";
        return copy;
    }

    private int AskPermission(string question, string? wider)
    {
        var f = BeginForm(_loc["perm.title"]);
        f.BigLabel = FormLabel(f, _loc["perm.label"]);
        f.Big = FormChild(f, "EDIT", ToEdit(question),
            Win32.ES_MULTILINE | Win32.ES_AUTOVSCROLL | Win32.WS_VSCROLL | Win32.WS_TABSTOP | Win32.ES_READONLY, Win32.WS_EX_CLIENTEDGE);
        FButton(f, FormOk, _loc["perm.allow"], true);
        if (wider != null) FButton(f, PermAlways, wider);
        FButton(f, FormCancel, _loc["perm.deny"]);
        f.CustomLayout = () =>
        {
            int pad = S(10), gap = S(6), lineH = Measure("Ag").cy, rowH = lineH + S(12), labelH = lineH + S(4);
            int[] widths = f.Buttons.Select(b => Math.Max(S(90), Measure(Win32.GetText(b)).cx + S(24))).ToArray();
            int clientW = Math.Max(S(560), widths.Sum() + gap * (widths.Length - 1) + 2 * pad);
            int clientH = SizeForm(f, clientW, S(250));
            int by = clientH - pad - rowH, boxY = pad + labelH;
            Move(f.BigLabel, pad, pad, clientW - 2 * pad, labelH);
            Move(f.Big, pad, boxY, clientW - 2 * pad, by - gap - boxY);
            int x = clientW - pad;
            for (int i = f.Buttons.Count - 1; i >= 0; i--)
            {
                x -= widths[i];
                Move(f.Buttons[i], x, by, widths[i], rowH);
                x -= gap;
            }
        };
        _permForm = f;
        try { return RunForm(f, f.Big); }
        finally { _permForm = null; }
    }
}
