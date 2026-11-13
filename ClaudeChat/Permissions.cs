using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    private void OnPermissionAsked(PermissionRequest r)
    {
        if (_session == null) return;
        _permQueue.Enqueue((_session, r));
        if (!_permOpen) ShowPendingPermissions();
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
            int choice = AskPermission(question, wider);
            _permOpen = false;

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
                string command = In("command"), why = In("description");
                question = _loc.Format("perm.command", command);
                if (why.Length > 0) question += "\n" + _loc.Format("perm.why", why);
                summary = _loc.Format("perm.command.short", FirstLine(command, 100));
                break;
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
        return RunForm(f, f.Big);
    }
}
