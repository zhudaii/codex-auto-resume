using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace CodexAutoResume;

public static class Logger
{
    private static readonly object Gate = new();
    private static string _dir = "";
    private static bool _ready;
    private const long MaxBytes = 5 * 1024 * 1024;

    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = text.Replace("\r", " ").Replace("\n", " ");
        s = Regex.Replace(s, @"(?i)Bearer\s+[A-Za-z0-9._~+/\-]+=*", "Bearer <redacted>");
        s = Regex.Replace(s, @"\bsk-[A-Za-z0-9_\-]{6,}", "<redacted-key>");
        s = Regex.Replace(s, @"eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{4,}", "<redacted-jwt>");
        s = Regex.Replace(s,
            @"(?i)(access_token|refresh_token|id_token|api[_-]?key|authorization|password|secret|OPENAI_API_KEY)(\s*[""']?\s*[:=]\s*[""']?)[^\s""',}]+",
            "$1$2<redacted>");
        return s.Length > 1000 ? s[..1000] : s;
    }

    public static void Init(string logDir)
    {
        lock (Gate)
        {
            _dir = logDir;
            Directory.CreateDirectory(_dir);
            _ready = true;
        }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {Sanitize(message)}";
        lock (Gate)
        {
            if (!_ready) return;
            try
            {
                var path = Path.Combine(_dir, "codex-auto-resume.log");
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > MaxBytes)
                {
                    for (int i = 4; i >= 1; i--)
                    {
                        var older = path + "." + i;
                        var newer = path + "." + (i + 1);
                        if (File.Exists(newer)) File.Delete(newer);
                        if (File.Exists(older)) File.Move(older, newer);
                    }
                    File.Move(path, path + ".1");
                }
                File.AppendAllText(path, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch
            {
                // Logging must never take down the daemon.
            }
        }
    }
}
