using System.Globalization;
using System.Text;
using Sentinel.Core.Models;

namespace Sentinel.Core.Engine;

/// <summary>规范化并匹配持久化的可信 URL/域名放行例外。</summary>
public static class TrustedAllowlistMatcher
{
    public static bool TryNormalizeUrl(string? raw, out string normalized)
    {
        normalized = "";

        if (!Uri.TryCreate(raw?.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrWhiteSpace(uri.UserInfo))
            return false;

        var builder = new UriBuilder(uri)
        {
            Fragment = "",
            Host = uri.Host.ToLowerInvariant(),
        };

        if ((builder.Scheme == Uri.UriSchemeHttp && builder.Port == 80)
            || (builder.Scheme == Uri.UriSchemeHttps && builder.Port == 443))
            builder.Port = -1;

        normalized = builder.Uri.AbsoluteUri;
        return true;
    }

    public static bool TryNormalizeDomain(string? raw, out string domain)
    {
        domain = "";
        var value = raw?.Trim().TrimEnd('.') ?? "";

        if (value.Length == 0 || value.Contains('/') || value.Contains(':') || value.Contains('@'))
            return false;

        try
        {
            var ascii = new IdnMapping().GetAscii(value).ToLowerInvariant();

            if (ascii.Length == 0 || !ascii.Contains('.') || !ascii.All(IsHostChar))
                return false;

            domain = ascii;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static bool Matches(TrustedAllowEntry entry, ContentSnapshot snapshot, string? targetId)
    {
        if (entry.TargetId is not null && !string.Equals(entry.TargetId, targetId, StringComparison.Ordinal))
            return false;

        if (entry.Scope == TrustedAllowScope.ExactUrl)
            return TryNormalizeUrl(snapshot.Url, out var url)
                   && string.Equals(url, entry.Pattern, StringComparison.OrdinalIgnoreCase);

        if (!Uri.TryCreate(snapshot.Url, UriKind.Absolute, out var uri))
            return false;

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        var domain = entry.Pattern.TrimEnd('.').ToLowerInvariant();

        return host == domain
               || (entry.IncludeSubdomains && host.EndsWith("." + domain, StringComparison.Ordinal));
    }

    private static bool IsHostChar(char c) =>
        char.IsLetterOrDigit(c) || c == '-' || c == '.';
}
