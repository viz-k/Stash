using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace ClipboardManager.Core;

internal enum Filter { All, Text, Images, Links }

internal record Entry(long Id, string Preview, string Source, long Created, int Width=0, int Height=0, string Thumb="", bool Rich=false)
{
    public string? Domain { get; } = WebDomain(Preview);
    public bool IsImage => Width > 0;
    public string Dimensions => $"{Width} × {Height}";
    public string Text => IsImage ? "Image" : Domain ?? Preview;
    public bool IsLink => Domain != null;
    public bool IsCode => !IsLink && (Preview.Contains("=>") || Preview.Contains("();") ||
        Preview.Contains(";\n") || Preview.Contains(";\r") ||
        Preview.TrimStart().StartsWith("def ",StringComparison.Ordinal));
    public bool Pinned { get; init; }
    public bool Collected { get; init; }
    public string Query { get; init; } = "";
    internal static readonly Dictionary<string,string> Names=new(StringComparer.OrdinalIgnoreCase)
    {
        ["msedge"]="Microsoft Edge", ["chrome"]="Google Chrome", ["code"]="Visual Studio Code",
        ["windowsterminal"]="Windows Terminal", ["notepad"]="Notepad", ["winword"]="Word",
        ["outlook"]="Outlook", ["excel"]="Excel"
    };
    public static string DisplayName(string source) => Names.TryGetValue(source,out var name) ? name :
        string.IsNullOrWhiteSpace(source) ? "Unknown" : source;
    public string AppName => DisplayName(Source);
    public string Age
    {
        get
        {
            var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(Created);
            if (age.TotalMinutes < 1) return "now";
            if (age.TotalHours < 1) return $"{(int)age.TotalMinutes} min";
            return age.TotalDays < 1 ? $"{(int)age.TotalHours} h" : $"{(int)age.TotalDays} d";
        }
    }

    static string? WebDomain(string text)
    {
        var value = text.Trim();
        if (value.AsSpan().IndexOfAny(" \t\r\n") >= 0) return null;
        if (value.StartsWith("www.",StringComparison.OrdinalIgnoreCase)) value = "https://" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Scheme is "https" or "http" && uri.Host.Length > 0 ? uri.Host : null;
    }
}

internal static class Policy
{
    internal const long Week = 168L * 3600000;
    internal const int MaxChars = 5_000_000;
    static readonly Regex Secret = new(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----|(?:sk-|gh[pousr]_|github_pat_|AIza|xox[baprs]-)[\w-]{12,}|(?:AKIA|ASIA)[A-Z0-9]{16}|(?:api[_-]?key|access[_-]?token|password)\s*[:=]\s*\S+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(400));

    internal enum Decision { Reject, CardPattern, Allow }
    internal static bool Allowed(string text, string source,AppExclusions? apps=null) => Inspect(text,source,false,apps)==Decision.Allow;

    internal static Decision Inspect(string text, string source, bool rich,AppExclusions? apps=null)
    {
        if ((apps ?? AppExclusions.Defaults).Blocks(source) ||
            text.Length > (rich ? 10_000_000 : MaxChars) || string.IsNullOrWhiteSpace(text) || text.Contains('\0')) return Decision.Reject;
        try
        {
            if (Secret.IsMatch(text)) return Decision.Reject;
            return ContainsCard(text) ? Decision.CardPattern : Decision.Allow;
        }
        catch (RegexMatchTimeoutException) { return Decision.Reject; }
    }

    static bool ContainsCard(string text)
    {
        Span<int> digits = stackalloc int[19];
        int count = 0;
        foreach (char c in text)
        {
            if (c is ' ' or '-') continue;
            if (!char.IsAsciiDigit(c)) { count = 0; continue; }
            if (count == 19) { digits[1..].CopyTo(digits); count--; }
            digits[count++] = c - '0';
            if (count < 13) continue;
            int sum = 0;
            for (int i = 0; i < count; i++)
            {
                int n = digits[count - i - 1] * (1 + i % 2);
                sum += n > 9 ? n - 9 : n;
                if (i >= 12 && sum % 10 == 0) return true;
            }
        }
        return false;
    }
}
