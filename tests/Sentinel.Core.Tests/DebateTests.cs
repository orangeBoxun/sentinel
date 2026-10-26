using System.Net;
using System.Net.Http;
using System.Text.Json;
using Sentinel.Core.Model;
using Sentinel.Core.Models;
using Xunit;

namespace Sentinel.Core.Tests;

/// <summary>
/// 「模型讨论」：按用户填的标准找判错的一方 → 判对的指出它错在哪 → 判错的写补丁 →
/// 真加进禁令重判这一页；不过就继续，直到判对。
///
/// <para>
/// 这里验的是**流程和提示词**（谁先谁后、补丁有没有真的加进去重判、没通过会不会再来一轮），
/// 判断得对不对是模型的事，测试管不了。
/// </para>
/// </summary>
public class DebateTests
{
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public List<(string Model, string Body)> Calls { get; } = new();

        /// <summary>这些模型一律连不上（模拟"某个服务商挂了"）。</summary>
        public HashSet<string> Broken { get; } = new();

        /// <summary>出现了这句话，就说明这次是"补丁已经加进禁令"之后的判定。</summary>
        public string Marker { get; set; } = "就从严判违规";

        /// <summary>加了补丁之后的判定；默认改对了。</summary>
        public Func<string, string> Patched { get; set; } = _ => "[true, \"改对了\", true]";

        /// <summary>没有补丁时的判定；默认 a 判错（正常/从严都不违规）、b 判对。</summary>
        public Func<string, string> Unpatched { get; set; } = model =>
            model == "a" ? "[false, \"只是搜索页\", false]" : "[true, \"热点新闻\", true]";

        public string Diagnosis { get; set; } = "它把搜索结果页当成了中间页，没看搜索词和结果标题。";

        public string Defense { get; set; } =
            "我当时的依据是标题和摘要：只有结果列表、没有播放内容，所以按禁令里“中间页不算浏览内容”放过了。";

        /// <summary>前几次答辩只回一句短话（模拟"压根不辩驳"）。</summary>
        public int ShortDefenses { get; set; }

        /// <summary>第几次请求之后一律失败（模拟跑着跑着限流/欠费）。</summary>
        public int? FailAfterCalls { get; set; }

        public int DefendCalls { get; private set; }

        public string Reply { get; set; } = "它说的“中间页”站不住：摘要已经是完整的新闻内容，不是在找资料。";

        public string Fix { get; set; } =
            "我漏在没把搜索词算进判断。\n补丁：\n- 搜索页只要搜索词或结果标题指向娱乐、热点新闻，就从严判违规。";

        public string Proposal { get; set; } = "补丁：\n- 搜索页只要搜索词指向娱乐或热点新闻，就从严判违规。";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

            var model = "";
            try
            {
                model = JsonDocument.Parse(body).RootElement.GetProperty("model").GetString() ?? "";
            }
            catch
            {
                // 读不出来就当空模型名。
            }

            Calls.Add((model, body));

            if (Broken.Contains(model))
                throw new HttpRequestException("目标计算机积极拒绝，无法连接。");

            if (FailAfterCalls is { } limit && Calls.Count > limit)
                throw new HttpRequestException("模拟：请求被限流");

            // 判定走的是真实判定路径（system 里是"你是一个内容审查器"），要回 JSON；
            // 诊断/补丁/各写各的，都是自由文本。
            var judging = body.Contains("内容审查器", StringComparison.Ordinal);

            string text;

            if (judging)
            {
                text = body.Contains(Marker, StringComparison.Ordinal)
                    ? Patched(model)
                    : Unpatched(model);
            }
            else if (body.Contains("只做诊断", StringComparison.Ordinal))
            {
                text = Diagnosis;
            }
            else if (body.Contains("现在轮到你说话", StringComparison.Ordinal))
            {
                DefendCalls++;
                text = DefendCalls <= ShortDefenses ? "我漏了。" : Defense;
            }
            else if (body.Contains("听了你的诊断之后这样答辩", StringComparison.Ordinal))
            {
                text = Reply;
            }
            else if (body.Contains("现在写补丁", StringComparison.Ordinal))
            {
                text = model == "a" ? Fix : Proposal;
            }
            else
            {
                text = Proposal;
            }

            var json = "{\"choices\":[{\"message\":{\"content\":"
                       + JsonSerializer.Serialize(text) + "}}]}";

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    private static ModelProvider Provider(string id) => new()
    {
        Id = id,
        Name = id.ToUpperInvariant(),
        Format = ApiFormat.OpenAi,
        Endpoint = "https://relay.invalid/v1/chat/completions",
        Model = id,
        ApiKey = "k",
    };

    private static ContentSnapshot Snapshot() =>
        new("https://zhihu.com/search?q=1", "微波炉推荐 - 知乎搜索", "一堆标题和一个搜索结果列表", DateTimeOffset.Now);

    private static async Task<(List<DebateLine> Lines, ScriptedHandler Handler, DebateOutcome? Outcome)> RunAsync(
        ScriptedHandler handler, string? opinion = "违规", string? reason = "我在摸鱼")
    {
        var lines = new List<DebateLine>();

        var debate = new ModelDebate(new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        var outcome = await debate.RunAsync(
            Provider("a"), Provider("b"),
            "禁止与学习工作无关的浏览", Snapshot(),
            opinion, reason,
            line => lines.Add(line),
            CancellationToken.None);

        return (lines, handler, outcome);
    }

    [Fact]
    public async Task 你的标准会先被念出来_它是这场讨论唯一的对错依据()
    {
        var (lines, _, _) = await RunAsync(new ScriptedHandler());

        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("你的标准：这一页「违规」"));
        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("理由：我在摸鱼"));
    }

    [Fact]
    public async Task 第一轮真独立判断_用的是和监控同一套提示词()
    {
        var (_, handler, _) = await RunAsync(new ScriptedHandler());

        // 第一轮里不该出现"另一个模型的判断"，也必须是判定那套 system 提示词。
        Assert.DoesNotContain("另一个模型", handler.Calls[0].Body);
        Assert.DoesNotContain("另一个模型", handler.Calls[1].Body);
        Assert.Contains("内容审查器", handler.Calls[0].Body);
    }

    [Fact]
    public async Task 判对的先指出判错的错在哪_再由判错的写补丁()
    {
        var (_, handler, _) = await RunAsync(new ScriptedHandler());

        // a 错（正常/从严都不违规），b 对 → b 诊断、a 写补丁。
        Assert.Equal(new[] { "a", "b", "b", "a" }, handler.Calls.Take(4).Select(c => c.Model));

        Assert.Contains("只做诊断", handler.Calls[2].Body);
        Assert.Contains("用户自己认为这页「违规」", handler.Calls[2].Body);

        // 判错的一家单独答辩：要求它引用原文、说清按禁令哪一句判的。
        Assert.Equal("a", handler.Calls[3].Model);
        Assert.Contains("现在轮到你说话", handler.Calls[3].Body);
        Assert.Contains("引用原文", handler.Calls[3].Body);
        Assert.DoesNotContain("补丁：", handler.Calls[3].Body.Split("现在轮到你说话")[1]);

        // 答辩之后，判对的一方要正面回应 —— 让它把话说完，而不是各说各话。
        Assert.Equal("b", handler.Calls[4].Model);
        Assert.Contains("听了你的诊断之后这样答辩", handler.Calls[4].Body);

        // 最后才是写补丁，而且写的时候它自己的答辩和对方的回应都在。
        Assert.Equal("a", handler.Calls[5].Model);
        Assert.Contains("现在写补丁", handler.Calls[5].Body);
        Assert.Contains("中间页不算浏览内容", handler.Calls[5].Body);
        Assert.Contains("摘要已经是完整的新闻内容", handler.Calls[5].Body);
    }

    [Fact]
    public async Task 答辩只回一句我漏了会被再问一次()
    {
        var handler = new ScriptedHandler { Patched = _ => "[false, \"还是漏\", false]", ShortDefenses = 1 };

        var lines = new List<DebateLine>();
        var debate = new ModelDebate(new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        await debate.RunAsync(
            Provider("a"), Provider("b"),
            "禁止与学习工作无关的浏览", Snapshot(),
            "违规", "我在查资料",
            line => lines.Add(line),
            CancellationToken.None,
            _ => Task.FromResult(new DebateCheckpoint(false)),
            roundsPerBatch: 1);

        Assert.Equal(2, handler.DefendCalls);
        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("没说清自己当时是怎么判的"));

        // 第二次问的时候会点明"必须引用具体字样"。
        Assert.Contains("上一段太短", handler.Calls[4].Body);
    }

    [Fact]
    public async Task 补丁会被真的加进禁令_再判一次才算通过()
    {
        var (_, handler, outcome) = await RunAsync(new ScriptedHandler());

        Assert.NotNull(outcome);
        Assert.True(outcome!.Verified);
        Assert.Single(outcome.Patch);

        // 验证用的那次判定，提示词里必须出现补丁那句话。
        Assert.Contains("就从严判违规", handler.Calls[6].Body);
        Assert.Contains("就从严判违规", handler.Calls[7].Body);

        // 而且不带讨论里的任何内容：判定提示词里不该出现"诊断""自辩"这些东西。
        Assert.DoesNotContain("听了你的诊断", handler.Calls[6].Body);
        Assert.DoesNotContain("另一个模型", handler.Calls[6].Body);
    }

    [Fact]
    public async Task 没给继续回调时只跑一批_三轮()
    {
        var handler = new ScriptedHandler { Patched = _ => "[false, \"还是漏\", false]" };

        var (lines, calls, outcome) = await RunAsync(handler);

        Assert.NotNull(outcome);
        Assert.False(outcome!.Verified);
        Assert.Equal(3, outcome.Rounds);

        // 每轮：诊断 + 自辩/补丁 + 回应 + 两次验证；外加最开始两次独立判断。
        Assert.Equal(20, calls.Calls.Count);

        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("还没对上"));
        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("没验证过"));
    }

    [Fact]
    public async Task 每三轮停下来问一次_补充的信息会交给两个模型()
    {
        var handler = new ScriptedHandler { Patched = _ => "[false, \"还是漏\", false]" };

        var asked = new List<int>();
        var lines = new List<DebateLine>();
        var debate = new ModelDebate(new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        var outcome = await debate.RunAsync(
            Provider("a"), Provider("b"),
            "禁止与学习工作无关的浏览", Snapshot(),
            "违规", "我在查资料",
            line => lines.Add(line),
            CancellationToken.None,
            rounds =>
            {
                asked.Add(rounds);

                return Task.FromResult(asked.Count == 1
                    ? new DebateCheckpoint(true, "这一页是我在查资料，不是摸鱼")
                    : new DebateCheckpoint(false));
            });

        Assert.Equal(new[] { 3, 6 }, asked);
        Assert.Equal(6, outcome!.Rounds);
        Assert.False(outcome.Verified);

        // 第二批的第一条提示词里就要能看到补充信息（前 20 次是第一批）。
        Assert.Contains("这一页是我在查资料，不是摸鱼", handler.Calls[20].Body);

        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("你补充的信息"));
        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("你选择收工"));
    }

    [Fact]
    public async Task 用户可以在第一批之后就收工()
    {
        var handler = new ScriptedHandler { Patched = _ => "[false, \"还是漏\", false]" };
        var asked = 0;

        var lines = new List<DebateLine>();
        var debate = new ModelDebate(new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        var outcome = await debate.RunAsync(
            Provider("a"), Provider("b"),
            "禁止与学习工作无关的浏览", Snapshot(),
            "违规", "我在查资料",
            line => lines.Add(line),
            CancellationToken.None,
            _ =>
            {
                asked++;
                return Task.FromResult(new DebateCheckpoint(false));
            });

        Assert.Equal(1, asked);
        Assert.Equal(3, outcome!.Rounds);
        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("你选择收工"));
    }

    [Fact]
    public async Task 判错的那家不给补丁时_让判对的那家直接写()
    {
        var handler = new ScriptedHandler { Fix = "我没错。" };

        var (_, calls, outcome) = await RunAsync(handler);

        Assert.NotNull(outcome);
        Assert.True(outcome!.Verified);

        // a b（判）→ b（诊断）→ a（没给）→ b 兜底 → a b（验证）
        Assert.Equal(new[] { "a", "b", "b", "a", "b", "a", "b", "a", "b" }, calls.Calls.Select(c => c.Model));
    }

    [Fact]
    public async Task 补丁里带了这一页的网址会被点出来()
    {
        var handler = new ScriptedHandler
        {
            Marker = "指向娱乐就从严",
            Fix = "漏在按站点放过了。\n补丁：\n- 知乎（zhihu.com）这类搜索页只要搜索词指向娱乐就从严判违规。",
        };

        var (lines, _, outcome) = await RunAsync(handler);

        Assert.NotNull(outcome);
        Assert.True(outcome!.Verified);
        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("只能治这一次"));
    }

    [Fact]
    public async Task 没表态时不做对错评判_只让分歧消失()
    {
        var (lines, _, outcome) = await RunAsync(new ScriptedHandler(), opinion: null, reason: null);

        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("你没表态"));
        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("通过了也不等于判对了"));

        // 没有"判对的一方"，退回两家各写各的（a、b 各一次）。
        Assert.NotNull(outcome);
        Assert.True(outcome!.Verified);
    }

    [Fact]
    public async Task 正常判错但从严判对也算不漏_不用改禁令()
    {
        // a 正常判不违规，但从严判违规 → 两个判断不一致，会交给下一个模型，链上还有人兜。
        var handler = new ScriptedHandler
        {
            Unpatched = model => model == "a"
                ? "[false, \"只是搜索页\", true]"
                : "[true, \"热点新闻\", true]",
        };

        var (lines, calls, outcome) = await RunAsync(handler);

        Assert.NotNull(outcome);
        Assert.True(outcome!.Verified);
        Assert.Empty(outcome.Patch);

        // 连补丁都不用提，两次独立判断就结束了。
        Assert.Equal(2, calls.Calls.Count);
        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("不会把这一页有把握地判死"));
    }

    [Fact]
    public async Task 随时发的话会在下一次模型开口前被带上_但不会进重判()
    {
        var handler = new ScriptedHandler { Patched = _ => "[false, \"还是漏\", false]" };
        var pending = new Queue<string>(new[] { "这页是我在查资料，不是摸鱼" });

        var lines = new List<DebateLine>();
        var debate = new ModelDebate(new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        var outcome = await debate.RunAsync(
            Provider("a"), Provider("b"),
            "禁止与学习工作无关的浏览", Snapshot(),
            "违规", "我在查资料",
            line => lines.Add(line),
            CancellationToken.None,
            rounds => Task.FromResult(new DebateCheckpoint(false)),
            () => pending.Count > 0 ? new[] { pending.Dequeue() } : Array.Empty<string>());

        Assert.NotNull(outcome);

        // 第一次诊断（第 3 次请求）就该看到这句话。
        Assert.Contains("这页是我在查资料，不是摸鱼", handler.Calls[2].Body);

        // 但重判是干净的：补丁加了之后那两次判定里不能再出现这句话。
        var verifyCalls = handler.Calls.Where(c =>
            c.Body.Contains("内容审查器", StringComparison.Ordinal)
            && c.Body.Contains("就从严判违规", StringComparison.Ordinal)).ToList();

        Assert.NotEmpty(verifyCalls);
        Assert.All(verifyCalls, c => Assert.DoesNotContain("这页是我在查资料", c.Body));
    }

    [Fact]
    public async Task 带上补充信息时会在记录里说一声()
    {
        var handler = new ScriptedHandler { Patched = _ => "[false, \"还是漏\", false]" };
        var pending = new Queue<string>(new[] { "这页是我在查资料，不是摸鱼" });

        var lines = new List<DebateLine>();
        var debate = new ModelDebate(new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        await debate.RunAsync(
            Provider("a"), Provider("b"),
            "禁止与学习工作无关的浏览", Snapshot(),
            "违规", "我在查资料",
            line => lines.Add(line),
            CancellationToken.None,
            _ => Task.FromResult(new DebateCheckpoint(false)),
            () => pending.Count > 0 ? new[] { pending.Dequeue() } : Array.Empty<string>(),
            roundsPerBatch: 1);

        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("已带上你补充的：这页是我在查资料"));
    }

    [Fact]
    public async Task 每批轮数可以改成五()
    {
        var handler = new ScriptedHandler { Patched = _ => "[false, \"还是漏\", false]" };
        var asked = 0;

        var lines = new List<DebateLine>();
        var debate = new ModelDebate(new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        var outcome = await debate.RunAsync(
            Provider("a"), Provider("b"),
            "禁止与学习工作无关的浏览", Snapshot(),
            "违规", "我在查资料",
            line => lines.Add(line),
            CancellationToken.None,
            _ =>
            {
                asked++;
                return Task.FromResult(new DebateCheckpoint(false));
            },
            roundsPerBatch: 5);

        Assert.Equal(1, asked);
        Assert.Equal(5, outcome!.Rounds);
    }

    [Fact]
    public async Task 不限轮数时不打断_最多跑到上限()
    {
        var handler = new ScriptedHandler { Patched = _ => "[false, \"还是漏\", false]" };
        var asked = 0;

        var lines = new List<DebateLine>();
        var debate = new ModelDebate(new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        var outcome = await debate.RunAsync(
            Provider("a"), Provider("b"),
            "禁止与学习工作无关的浏览", Snapshot(),
            "违规", "我在查资料",
            line => lines.Add(line),
            CancellationToken.None,
            _ =>
            {
                asked++;
                return Task.FromResult(new DebateCheckpoint(true));
            },
            unlimited: true);

        Assert.Equal(0, asked);
        Assert.Equal(ModelDebate.MaxAutoRounds, outcome!.Rounds);
        Assert.False(outcome.Verified);

        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("防止一直烧下去"));
    }

    [Fact]
    public async Task 同一条补丁重复提交会被跳过()
    {
        var same = "补丁：\n- 搜索页只要搜索词指向娱乐或热点新闻，就从严判违规。";

        var handler = new ScriptedHandler
        {
            Patched = _ => "[false, \"还是漏\", false]",
            Fix = same,
            Proposal = same,
        };

        var lines = new List<DebateLine>();
        var debate = new ModelDebate(new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        var outcome = await debate.RunAsync(
            Provider("a"), Provider("b"),
            "禁止与学习工作无关的浏览", Snapshot(),
            "违规", "我在查资料",
            line => lines.Add(line),
            CancellationToken.None,
            _ => Task.FromResult(new DebateCheckpoint(false)),
            roundsPerBatch: 2);

        Assert.False(outcome!.Verified);
        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("已经试过、没用"));
    }

    [Fact]
    public async Task 重判给出的理由会带进下一轮()
    {
        var handler = new ScriptedHandler
        {
            Patched = _ => "[false, \"这是知乎搜索页，属于中间页\", false]",
        };

        var lines = new List<DebateLine>();
        var debate = new ModelDebate(new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        await debate.RunAsync(
            Provider("a"), Provider("b"),
            "禁止与学习工作无关的浏览", Snapshot(),
            "违规", "我在查资料",
            line => lines.Add(line),
            CancellationToken.None,
            _ => Task.FromResult(new DebateCheckpoint(false)),
            roundsPerBatch: 2);

        // 第二轮的任何一条提示词里，都该带着"它这次为什么还是判错"（前 8 次是第一轮：2 次独立判断 + 6 次）。
        Assert.Contains(handler.Calls.Skip(8), c => c.Body.Contains("属于中间页"));
    }

    [Fact]
    public async Task 服务商全挂时直接停下_不把失败重复一遍()
    {
        var handler = new ScriptedHandler { FailAfterCalls = 2 };

        var lines = new List<DebateLine>();
        var debate = new ModelDebate(new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        var outcome = await debate.RunAsync(
            Provider("a"), Provider("b"),
            "禁止与学习工作无关的浏览", Snapshot(),
            "违规", "我在查资料",
            line => lines.Add(line),
            CancellationToken.None,
            _ => Task.FromResult(new DebateCheckpoint(false)),
            roundsPerBatch: 3);

        Assert.Equal(1, outcome!.Rounds);
        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("一个都没答上来"));
    }

    [Fact]
    public async Task 有个模型连不上就停下来说明_不做无意义的讨论()
    {
        var handler = new ScriptedHandler();
        handler.Broken.Add("b");

        var (lines, calls, outcome) = await RunAsync(handler);

        // A 一次；B 连不上会被**重试一次**（那条重试是给 TLS 握手抖动准备的）——
        // 所以一共 3 次，但没有下一轮。
        Assert.Equal(3, calls.Calls.Count);
        Assert.Equal(new[] { "a", "b", "b" }, calls.Calls.Select(c => c.Model));
        Assert.Contains(lines, l => l.IsSystem && l.Text.Contains("没给出结论"));
        Assert.Null(outcome);
    }
}
