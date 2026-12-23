using System.Text.RegularExpressions;

namespace DanmuApi.Core;

public static class DiagnosticRedactor
{
    public static string Mask(string text)
    {
        const RegexOptions options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;
        text = Regex.Replace(text, @"(https?://)[^/\s@]+@", "$1***@", options);
        text = Regex.Replace(text, @"(https?://[^\s?#]+)\?[^\s]+", "$1?***", options);
        text = Regex.Replace(text, @"(\bBearer\s+)[^\s,;]+", "$1***", options);
        return Regex.Replace(text,
            "([\\w-]*(?:TOKEN|COOKIE|PASSWORD|SECRET|API[_-]?KEY|_KEY|AUTHORIZATION)[\\\"']?\\s*[:=]\\s*)[^\\r\\n]+",
            "$1***", options);
    }
}
