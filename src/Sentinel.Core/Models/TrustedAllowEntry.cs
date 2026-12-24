namespace Sentinel.Core.Models;

/// <summary>永久可信放行的范围。它独立于普通的 MatchKind.Whitelist 规则。</summary>
public enum TrustedAllowScope
{
    ExactUrl,
    Domain,
}

/// <summary>
/// 一个持久化的可信放行例外。
///
/// <para>
/// 这是用户确认过的长期例外，不是模型缓存，也不是普通白名单规则：命中它时跳过模型监督。
/// </para>
/// </summary>
public sealed class TrustedAllowEntry
{
    public string Id { get; set; } = "";

    /// <summary>限制在哪个目标上生效；空 = 所有目标。</summary>
    public string? TargetId { get; set; }

    public TrustedAllowScope Scope { get; set; }

    /// <summary>ExactUrl = 规范化 URL；Domain = 小写的主机名。</summary>
    public string Pattern { get; set; } = "";

    /// <summary>域名条目是否同时覆盖其子域名。</summary>
    public bool IncludeSubdomains { get; set; }

    public string Title { get; set; } = "";
    public string Rationale { get; set; } = "";
    public string TrustedSource { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
