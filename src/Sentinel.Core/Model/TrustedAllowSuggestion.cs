using System.Text.Json;
using System.Text.Json.Serialization;
using Sentinel.Core.Models;

namespace Sentinel.Core.Model;

public enum TrustedAllowSuggestionOutcome
{
    Answered,
    NoSuggestion,
    NoAnswer,
}

public sealed record TrustedAllowSuggestion(
    TrustedAllowSuggestionOutcome Outcome,
    TrustedAllowScope Scope = TrustedAllowScope.ExactUrl,
    string Pattern = "",
    bool IncludeSubdomains = false,
    string Rationale = "",
    string? Message = null)
{
    public static TrustedAllowSuggestion No(string message) =>
        new(TrustedAllowSuggestionOutcome.NoSuggestion, Message: message);

    public static bool TryParse(string text, out TrustedAllowSuggestion suggestion) =>
        TryParse(text, out suggestion, out _);

    public static bool TryParse(string text, out TrustedAllowSuggestion suggestion, out string? error)
    {
        error = null;
        suggestion = No("可信模型没有给出可用的放行范围。");

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "可信模型没有返回内容。";
            suggestion = No(error);
            return false;
        }

        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');

        if (start < 0 || end <= start)
        {
            error = "可信模型没有返回 JSON 对象。";
            suggestion = No(error);
            return false;
        }

        Dto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<Dto>(text[start..(end + 1)]);
        }
        catch (JsonException)
        {
            error = "可信模型返回的 JSON 无法解析。";
            suggestion = No(error);
            return false;
        }

        if (dto is null)
        {
            error = "可信模型返回了空的 JSON 对象。";
            suggestion = No(error);
            return false;
        }

        var scopeText = dto.Scope?.Trim().ToLowerInvariant() ?? "";
        if (scopeText == "none")
        {
            suggestion = No(dto.Reason?.Trim() is { Length: > 0 } reason
                ? reason
                : "可信模型认为不应该建立永久放行。");
            return true;
        }

        var scope = scopeText switch
        {
            "exact_url" or "exacturl" => TrustedAllowScope.ExactUrl,
            "domain" => TrustedAllowScope.Domain,
            _ => (TrustedAllowScope?)null,
        };

        if (scope is null)
        {
            error = $"可信模型返回了不支持的放行范围「{scopeText}」，只能是 exact_url、domain 或 none。";
            suggestion = No(error);
            return false;
        }

        var resolvedScope = scope.Value;
        var valid = resolvedScope == TrustedAllowScope.ExactUrl
            ? Engine.TrustedAllowlistMatcher.TryNormalizeUrl(dto.Pattern, out var normalized)
            : Engine.TrustedAllowlistMatcher.TryNormalizeDomain(dto.Pattern, out normalized);

        if (!valid)
        {
            var label = resolvedScope == TrustedAllowScope.ExactUrl ? "URL" : "域名";
            error = $"可信模型给出的{label}「{dto.Pattern?.Trim() ?? ""}」未通过安全规范化。";
            suggestion = No(error);
            return false;
        }

        suggestion = new TrustedAllowSuggestion(
            TrustedAllowSuggestionOutcome.Answered,
            resolvedScope,
            normalized,
            resolvedScope == TrustedAllowScope.Domain && dto.IncludeSubdomains,
            dto.Reason?.Trim() ?? "");

        return true;
    }

    private sealed class Dto
    {
        [JsonPropertyName("scope")] public string? Scope { get; set; }
        [JsonPropertyName("pattern")] public string? Pattern { get; set; }
        [JsonPropertyName("include_subdomains")] public bool IncludeSubdomains { get; set; }
        [JsonPropertyName("reason")] public string? Reason { get; set; }
    }
}
