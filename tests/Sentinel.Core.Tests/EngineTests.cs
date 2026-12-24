using Sentinel.Core.Engine;
using Sentinel.Core.Models;
using Xunit;

namespace Sentinel.Core.Tests;

public class MatchEvaluatorTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public void Keyword_url_matches_case_insensitive()
    {
        var spec = new MatchSpec { Type = MatchKind.Keyword, Fields = { MatchField.Url }, Patterns = { "bilibili" } };
        var snap = new ContentSnapshot("https://www.BILIBILI.com/video", null, null, Now);
        Assert.True(MatchEvaluator.Matches(spec, snap));
    }

    [Fact]
    public void Keyword_is_case_sensitive_when_requested()
    {
        var spec = new MatchSpec { Type = MatchKind.Keyword, CaseSensitive = true, Fields = { MatchField.Title }, Patterns = { "Game" } };
        var snap = new ContentSnapshot(null, "game over", null, Now);
        Assert.False(MatchEvaluator.Matches(spec, snap));
    }

    [Fact]
    public void Regex_matches_title()
    {
        var spec = new MatchSpec { Type = MatchKind.Regex, Fields = { MatchField.Title }, Patterns = { @"(?i)(抖音|快手|微博)" } };
        var snap = new ContentSnapshot(null, "刷抖音", null, Now);
        Assert.True(MatchEvaluator.Matches(spec, snap));
    }

    [Fact]
    public void Body_matches_when_field_selected()
    {
        var spec = new MatchSpec { Type = MatchKind.Keyword, Fields = { MatchField.Body }, Patterns = { "游戏" } };
        var snap = new ContentSnapshot(null, null, "这是一段关于游戏的正文", Now);
        Assert.True(MatchEvaluator.Matches(spec, snap));
    }

    [Fact]
    public void 停用的目标匹配不上任何窗口()
    {
        // 用户报过："规则明明配好了、读取测试也看到内容符合，为什么就是不拦。"
        // 原因是目标在「目标」页被停用了 —— 停用的目标连窗口都匹配不上，规则根本不会跑。
        var target = new Target
        {
            Id = "t",
            DisplayName = "Harness",
            ProcessNames = { "DeepSeek Harness" },
            Enabled = false,
        };

        var window = new WindowRef(1, "DeepSeek Harness", "某页面", "", 0x1);

        Assert.False(TargetMatcher.Matches(target, window));

        target.Enabled = true;

        Assert.True(TargetMatcher.Matches(target, window));
    }

    [Fact]
    public void Empty_fields_default_to_url_and_title()
    {
        var spec = new MatchSpec { Type = MatchKind.Keyword, Patterns = { "hello" } };
        Assert.True(MatchEvaluator.Matches(spec, new ContentSnapshot(null, "hello world", null, Now)));
        Assert.False(MatchEvaluator.Matches(spec, new ContentSnapshot(null, null, "hello in body", Now)));
    }
}

public class RuleEngineTests
{
    [Fact]
    public void Trusted_exact_url_allows_before_any_model_or_rule()
    {
        var target = new Target
        {
            Id = "t1",
            Rules =
            {
                new Rule { Id = "block", Priority = 100, Match = new MatchSpec { Type = MatchKind.Keyword, Fields = { MatchField.Url }, Patterns = { "example.com" } }, PolicyId = "p1" },
            },
        };

        var trusted = new TrustedAllowEntry
        {
            Id = "a1", TargetId = "t1", Scope = TrustedAllowScope.ExactUrl,
            Pattern = "https://example.com/page", Title = "Example",
        };

        var engine = new RuleEngine(Array.Empty<Schedule>(), trustedAllowlist: new[] { trusted });
        var verdict = engine.Evaluate(target,
            new ContentSnapshot("https://example.com/page", "Example", null, DateTimeOffset.UtcNow),
            DateTimeOffset.UtcNow);

        Assert.False(verdict.IsBlocked);
        Assert.Equal("可信 URL/域名放行表", verdict.Provenance);
    }

    [Fact]
    public void Trusted_domain_uses_host_boundary_and_target_scope()
    {
        var target = new Target { Id = "t1" };
        var trusted = new TrustedAllowEntry
        {
            Id = "a1", TargetId = "t1", Scope = TrustedAllowScope.Domain,
            Pattern = "example.com", IncludeSubdomains = true,
        };
        var engine = new RuleEngine(Array.Empty<Schedule>(), trustedAllowlist: new[] { trusted });

        Assert.False(engine.Evaluate(target,
            new ContentSnapshot("https://docs.example.com/a", null, null, DateTimeOffset.UtcNow),
            DateTimeOffset.UtcNow).IsBlocked);

        var otherTarget = new Target { Id = "t2" };
        Assert.False(engine.Evaluate(otherTarget,
            new ContentSnapshot("https://docs.example.com/a", null, null, DateTimeOffset.UtcNow),
            DateTimeOffset.UtcNow).IsBlocked);

        // If no blocking rule is present, this is still allow; the important assertion is provenance.
        Assert.Null(engine.Evaluate(otherTarget,
            new ContentSnapshot("https://docs.example.com/a", null, null, DateTimeOffset.UtcNow),
            DateTimeOffset.UtcNow).Provenance);

        Assert.False(TrustedAllowlistMatcher.Matches(trusted,
            new ContentSnapshot("https://notexample.com/a", null, null, DateTimeOffset.UtcNow), "t1"));
    }

    [Fact]
    public void Highest_priority_block_wins()
    {
        var target = new Target
        {
            Id = "t1",
            Rules =
            {
                new Rule { Id = "r-low", Priority = 1, Match = new MatchSpec { Type = MatchKind.Keyword, Fields = { MatchField.Title }, Patterns = { "low" } }, PolicyId = "p1" },
                new Rule { Id = "r-high", Priority = 10, Match = new MatchSpec { Type = MatchKind.Keyword, Fields = { MatchField.Title }, Patterns = { "high" } }, PolicyId = "p2" },
            },
        };
        var engine = new RuleEngine(Array.Empty<Schedule>());
        var snap = new ContentSnapshot(null, "low high", null, DateTimeOffset.UtcNow);

        var verdict = engine.Evaluate(target, snap, DateTimeOffset.UtcNow);

        Assert.True(verdict.IsBlocked);
        Assert.Equal("r-high", verdict.RuleId);
        Assert.Equal("p2", verdict.PolicyId);
    }

    [Fact]
    public void Whitelist_overrides_block_by_priority()
    {
        var target = new Target
        {
            Rules =
            {
                new Rule { Id = "block", Priority = 10, Match = new MatchSpec { Type = MatchKind.Keyword, Fields = { MatchField.Url }, Patterns = { "youtube" } }, PolicyId = "p1" },
                new Rule { Id = "allow", Priority = 100, Match = new MatchSpec { Type = MatchKind.Whitelist, Fields = { MatchField.Url }, Patterns = { "youtube.com/edu" } }, PolicyId = "p0" },
            },
        };
        var engine = new RuleEngine(Array.Empty<Schedule>());
        var snap = new ContentSnapshot("https://youtube.com/edu/course", null, null, DateTimeOffset.UtcNow);

        Assert.False(engine.Evaluate(target, snap, DateTimeOffset.UtcNow).IsBlocked);
    }

    [Fact]
    public void No_match_yields_allow()
    {
        var target = new Target
        {
            Rules =
            {
                new Rule { Id = "r1", Match = new MatchSpec { Type = MatchKind.Keyword, Fields = { MatchField.Url }, Patterns = { "bilibili" } }, PolicyId = "p1" },
            },
        };
        var engine = new RuleEngine(Array.Empty<Schedule>());
        var snap = new ContentSnapshot("https://example.com", null, null, DateTimeOffset.UtcNow);

        Assert.False(engine.Evaluate(target, snap, DateTimeOffset.UtcNow).IsBlocked);
    }

    [Fact]
    public void Schedule_gates_rule()
    {
        var schedule = new Schedule { Id = "work", DaysOfWeek = { DayOfWeek.Monday }, TimeWindows = { new TimeWindow("09:00", "17:00") } };
        var target = new Target
        {
            Rules =
            {
                new Rule { Id = "r1", ScheduleId = "work", Priority = 1, Match = new MatchSpec { Type = MatchKind.Keyword, Fields = { MatchField.Url }, Patterns = { "x" } }, PolicyId = "p1" },
            },
        };
        var engine = new RuleEngine(new[] { schedule });
        var snap = new ContentSnapshot("https://x.com", null, null, DateTimeOffset.UtcNow);

        var mondayMorning = new DateTimeOffset(2026, 1, 5, 10, 0, 0, TimeSpan.Zero); // Monday
        var mondayNight = new DateTimeOffset(2026, 1, 5, 20, 0, 0, TimeSpan.Zero);
        var saturday = new DateTimeOffset(2026, 1, 10, 10, 0, 0, TimeSpan.Zero); // Saturday

        Assert.True(engine.Evaluate(target, snap, mondayMorning).IsBlocked);
        Assert.False(engine.Evaluate(target, snap, mondayNight).IsBlocked);
        Assert.False(engine.Evaluate(target, snap, saturday).IsBlocked);
    }
}

public class ScheduleEvaluatorTests
{
    [Fact]
    public void Overnight_window_spans_midnight()
    {
        var schedule = new Schedule { DaysOfWeek = { DayOfWeek.Monday }, TimeWindows = { new TimeWindow("22:00", "06:00") } };
        var monday23 = new DateTimeOffset(2026, 1, 5, 23, 0, 0, TimeSpan.Zero);
        var monday02 = new DateTimeOffset(2026, 1, 5, 2, 0, 0, TimeSpan.Zero);
        var monday12 = new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);

        Assert.True(ScheduleEvaluator.IsActive(schedule, monday23));
        Assert.True(ScheduleEvaluator.IsActive(schedule, monday02));
        Assert.False(ScheduleEvaluator.IsActive(schedule, monday12));
    }

    [Fact]
    public void Empty_days_means_every_day()
    {
        var schedule = new Schedule { TimeWindows = { new TimeWindow("00:00", "23:59") } };
        var anyDay = new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
        Assert.True(ScheduleEvaluator.IsActive(schedule, anyDay));
    }
}

public class ActionControllerTests
{
    private static readonly Policy Immediate = new() { GraceSeconds = 0, CooldownSeconds = 0, DebounceCount = 1 };

    [Fact]
    public void Grace_notifies_then_enforces()
    {
        var ctl = new ActionController();
        var policy = new Policy { GraceSeconds = 10, CooldownSeconds = 0, DebounceCount = 1 };
        var t0 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(ActionStage.Notify, ctl.Decide("k", true, policy, t0).Stage);
        Assert.Equal(ActionStage.None, ctl.Decide("k", true, policy, t0.AddSeconds(5)).Stage);
        Assert.Equal(ActionStage.Enforce, ctl.Decide("k", true, policy, t0.AddSeconds(10)).Stage);
    }

    [Fact]
    public void Zero_grace_enforces_immediately()
    {
        var ctl = new ActionController();
        var t0 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(ActionStage.Enforce, ctl.Decide("k", true, Immediate, t0).Stage);
    }

    [Fact]
    public void Debounce_requires_n_consecutive_hits()
    {
        var ctl = new ActionController();
        var policy = new Policy { DebounceCount = 3, GraceSeconds = 0, CooldownSeconds = 0 };
        var t0 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(ActionStage.None, ctl.Decide("k", true, policy, t0).Stage);
        Assert.Equal(ActionStage.None, ctl.Decide("k", true, policy, t0.AddSeconds(1)).Stage);
        Assert.Equal(ActionStage.Enforce, ctl.Decide("k", true, policy, t0.AddSeconds(2)).Stage);
    }

    [Fact]
    public void Cooldown_suppresses_reenforce()
    {
        var ctl = new ActionController();
        var policy = new Policy { DebounceCount = 1, GraceSeconds = 0, CooldownSeconds = 30 };
        var t0 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(ActionStage.Enforce, ctl.Decide("k", true, policy, t0).Stage);
        Assert.Equal(ActionStage.None, ctl.Decide("k", true, policy, t0.AddSeconds(10)).Stage);
        Assert.Equal(ActionStage.Enforce, ctl.Decide("k", true, policy, t0.AddSeconds(31)).Stage);
    }

    [Fact]
    public void 一次不违规不撤宽限期_到点照样执行()
    {
        // 踩过的坑：模型规则下，同一个页面的两次判定可能一个说违规、一个说不违规（正文一直在动）。
        // 以前一次"不违规"就撤销宽限期，于是每一轮都重新弹一次"即将执行"，而操作永远走不到
        // 执行那一步 —— 用户看到的就是"每秒弹一次提醒，窗口一直不关"。
        var ctl = new ActionController();
        var policy = new Policy { DebounceCount = 1, GraceSeconds = 10, CooldownSeconds = 0 };
        var t0 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(ActionStage.Notify, ctl.Decide("k", true, policy, t0).Stage);

        // 中间闪了一下"不违规"：不能因此重来
        Assert.Equal(ActionStage.None, ctl.Decide("k", false, policy, t0.AddSeconds(3)).Stage);
        Assert.Equal(ActionStage.None, ctl.Decide("k", true, policy, t0.AddSeconds(4)).Stage);

        // 到点执行，而不是再弹一次
        Assert.Equal(ActionStage.Enforce, ctl.Decide("k", true, policy, t0.AddSeconds(10)).Stage);
    }

    [Fact]
    public void 连着两轮不违规才算真的走开()
    {
        // 两轮都判"不违规"才说明人真的换页了；那时撤销，别再动手。
        var ctl = new ActionController();
        var policy = new Policy { DebounceCount = 1, GraceSeconds = 10, CooldownSeconds = 0 };
        var t0 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(ActionStage.Notify, ctl.Decide("k", true, policy, t0).Stage);
        Assert.Equal(ActionStage.None, ctl.Decide("k", false, policy, t0.AddSeconds(3)).Stage);
        Assert.Equal(ActionStage.None, ctl.Decide("k", false, policy, t0.AddSeconds(4)).Stage);

        // 撤掉之后，再命中就是新的一轮（而不是接着上一轮执行）
        Assert.Equal(ActionStage.Notify, ctl.Decide("k", true, policy, t0.AddSeconds(5)).Stage);
    }

    [Fact]
    public void A_reminding_policy_ignores_its_grace_period()
    {
        // Grace exists to give the user a moment before something is done to their window. A policy
        // that only reminds does nothing to it, so waiting would just say the same thing twice.
        var ctl = new ActionController();
        var policy = new Policy { Id = "p", Actions = { ActionType.Notify }, GraceSeconds = 30 };
        var t0 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

        var decision = ctl.Decide("k", true, policy, t0);

        Assert.Equal(ActionStage.Enforce, decision.Stage);
        Assert.Equal(1, decision.Episode);
    }

    [Fact]
    public void An_acting_policy_still_honours_its_grace_period()
    {
        var ctl = new ActionController();
        var policy = new Policy { Id = "p", Actions = { ActionType.Minimize }, GraceSeconds = 30 };
        var t0 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(ActionStage.Notify, ctl.Decide("k", true, policy, t0).Stage);
    }

    [Fact]
    public void Cooldown_blocks_a_whole_new_episode_not_just_the_enforce_step()
    {
        // A page whose content keeps changing must not be able to re-notify + re-enforce its way
        // straight through the cooldown.
        var ctl = new ActionController();
        var policy = new Policy { DebounceCount = 1, GraceSeconds = 3, CooldownSeconds = 60 };
        var t0 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(ActionStage.Notify, ctl.Decide("k", true, policy, t0).Stage);
        Assert.Equal(ActionStage.Enforce, ctl.Decide("k", true, policy, t0.AddSeconds(3)).Stage);

        // New blocked page, well inside the cooldown: silently ignored, no second notification.
        Assert.Equal(ActionStage.None, ctl.Decide("k", true, policy, t0.AddSeconds(10)).Stage);
        Assert.Equal(ActionStage.None, ctl.Decide("k", true, policy, t0.AddSeconds(59)).Stage);

        // Cooldown expired: a fresh episode may start.
        Assert.Equal(ActionStage.Notify, ctl.Decide("k", true, policy, t0.AddSeconds(64)).Stage);
    }

    [Fact]
    public void Episode_ordinal_is_shared_by_both_stages_and_counts_each_hit()
    {
        var ctl = new ActionController();
        var policy = new Policy { GraceSeconds = 5, CooldownSeconds = 0 };
        var t0 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

        // One hit: the grace notice and the enforcement must carry the same number, or they read as
        // two separate occurrences.
        var warning = ctl.Decide("k", true, policy, t0);
        Assert.Equal(ActionStage.Notify, warning.Stage);
        Assert.Equal(1, warning.Episode);

        var enforced = ctl.Decide("k", true, policy, t0.AddSeconds(5));
        Assert.Equal(ActionStage.Enforce, enforced.Stage);
        Assert.Equal(1, enforced.Episode);

        // Navigated away and back: a genuinely new hit, numbered as such.
        ctl.Decide("k", false, policy, t0.AddSeconds(6));
        Assert.Equal(2, ctl.Decide("k", true, policy, t0.AddSeconds(7)).Episode);
    }

    [Fact]
    public void Hit_count_survives_content_becoming_allowed_again()
    {
        var ctl = new ActionController();
        var policy = new Policy { GraceSeconds = 0, CooldownSeconds = 0 };
        var t0 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(i + 1, ctl.Decide("k", true, policy, t0.AddSeconds(i * 2)).Episode);
            ctl.Decide("k", false, policy, t0.AddSeconds(i * 2 + 1));
        }
    }
}
