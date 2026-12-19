using System.Text;

namespace Argus.Core;

/// <summary>An error whose message is meant for the model: it says what went wrong and what to do next.</summary>
public sealed class ToolError(string message) : Exception(message)
{
    /// <summary>
    /// Why the call did not happen, for callers that branch on it (argus call / argus run exit codes): "refused" (policy,
    /// observe mode), "not_approved" (the person said no or could not be asked), "halted" (emergency stop), "busy"
    /// (another session holds the input). Null: an ordinary failure. The message the model reads is the same either way.
    /// </summary>
    public string? Kind { get; init; }

    public static ToolError Refused(string message) => new(message) { Kind = "refused" };
    public static ToolError NotApproved(string message) => new(message) { Kind = "not_approved" };
    public static ToolError Halted(string message) => new(message) { Kind = "halted" };
    public static ToolError Busy(string message) => new(message) { Kind = "busy" };
}

internal static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter? _file;
    public static bool Verbose;
    /// <summary>Only the log file, not stderr: a command-line tool whose stderr belongs to its own messages.</summary>
    public static bool Quiet;

    public static void Init(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "argus.log");
            try
            {
                // Keep the log bounded: at 5 MB it becomes argus.1.log (older ones shift up to argus.3.log, the oldest is dropped).
                if (new FileInfo(path) is { Exists: true, Length: > 5 * 1024 * 1024 })
                {
                    for (int i = 2; i >= 1; i--)
                    {
                        var older = Path.Combine(dir, $"argus.{i}.log");
                        if (File.Exists(older)) File.Move(older, Path.Combine(dir, $"argus.{i + 1}.log"), overwrite: true);
                    }
                    File.Move(path, Path.Combine(dir, "argus.1.log"), overwrite: true);
                }
            }
            catch { /* another running instance holds the file: rotate next time */ }
            _file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch { /* logging must never take the server down */ }
    }

    public static void Info(string msg) => Write("INF", msg);
    public static void Warn(string msg) => Write("WRN", msg);
    public static void Error(string msg) => Write("ERR", msg);
    public static void Debug(string msg) { if (Verbose) Write("DBG", msg); }

    private static void Write(string level, string msg)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {msg}";
        lock (Gate)
        {
            if (!Quiet) { try { Console.Error.WriteLine(line); } catch { } }
            // Several Argus processes share the file: each keeps its own position, so go to the end before every line.
            try { if (_file != null) { _file.BaseStream.Seek(0, SeekOrigin.End); _file.WriteLine(line); } } catch { }
        }
    }
}

internal static class Txt
{
    /// <summary>
    /// Quote UI-derived text so it can never forge structure in our output:
    /// control characters and newlines are escaped, quotes are escaped, length is capped.
    /// </summary>
    public static string Q(string? s, int max = 80)
    {
        if (string.IsNullOrEmpty(s)) return "\"\"";
        var sb = new StringBuilder(Math.Min(s.Length, max) + 8);
        sb.Append('"');
        int n = 0;
        foreach (var ch in s)
        {
            if (n >= max) { sb.Append('…'); break; }
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': break;
                case '\t': sb.Append(' '); break;
                default:
                    if (char.IsControl(ch) || (int)ch is 0x200B or 0x200E or 0x200F or 0xFEFF || ((int)ch >= 0x202A && (int)ch <= 0x202E)) break;
                    sb.Append(ch); break;
            }
            n++;
        }
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>Head…tail truncation for long values, keeps both ends visible.</summary>
    public static string Mid(string s, int max)
    {
        if (s.Length <= max) return s;
        int head = max * 2 / 3, tail = max - head;
        return s[..head] + "…" + s[^tail..];
    }

    public static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>Drop characters that render as nothing but break words and searches (word joiner, zero-width space, soft hyphen, object placeholder).</summary>
    public static string Visible(string s)
    {
        if (s.AsSpan().IndexOfAny("\uFFFC\u2060\u200B\u200C\u200D\u00AD\uFEFF") < 0) return s;
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s) if (ch is not ('\uFFFC' or '\u2060' or '\u200B' or '\u200C' or '\u200D' or '\u00AD' or '\uFEFF')) sb.Append(ch);
        return sb.ToString();
    }

    public static bool Wild(string pattern, string text)
    {
        // Case-insensitive glob with '*' and '?'.
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(text[t]))) { p++; t++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
            else if (star != -1) { p = star + 1; t = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}
