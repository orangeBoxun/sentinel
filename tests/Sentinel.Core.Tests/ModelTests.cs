using System.Net;
using System.Net.Http;
using Sentinel.Core.Config;
using Sentinel.Core.Engine;
using Sentinel.Core.Model;
using Sentinel.Core.Models;
using Xunit;

namespace Sentinel.Core.Tests;

/// <summary>
/// 模型监督这一层。
///
/// <para>
/// 最要紧的两块：**三种接口形状各发什么**，以及**看不懂的回答绝不能被当成"没问题"**。
/// 前者错了会得到 404 或者 400，用户拿着一份看不懂的报错回来；后者错了更糟 —— 该拦的会
/// 被悄悄放过去，而且全程没有任何迹象。
/// </para>
/// </summary>
public class ModelTests
{
    private static ContentSnapshot Snapshot(string url = "https://example.com/", string title = "标题",
                                            string body = "正文") =>
        new(url, title, body, DateTimeOffset.Now);

    // ------------------------------------------------------------------ 请求形状

    private sealed class CapturingHandler(string response, HttpStatusCode status = HttpStatusCode.OK)
        : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }

        /// <summary>发了几次。用来看有没有在省钱上做对 —— 复用的时候这里不该涨。</summary>
        public int Attempts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(status) { Content = new StringContent(response) };
        }
    }

    /// <summary>头几次发送直接抛，之后才正常 —— 用来试传输层的重试。</summary>
    private sealed class FlakyHandler(int failFirst, string response) : HttpMessageHandler
    {
        private int _seen;

        public int Attempts => _seen;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _seen++;

            if (_seen <= failFirst)
                throw new HttpRequestException("The SSL connection could not be established, see inner exception.");

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response),
            });
        }
    }

    private static (ModelClient Client, CapturingHandler Handler) ClientReturning(
        string response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var handler = new CapturingHandler(response, status);

        // Timeout 给足，免得测试机慢的时候变成超时而不是它要测的那条路。
        return (new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) }), handler);
    }

    private static ModelProvider Provider(ApiFormat format) => new()
    {
        Id = "p",
        Name = "p",
        Format = format,
        Endpoint = format switch
        {
            ApiFormat.Anthropic => "https://api.anthropic.com/v1/messages",
            ApiFormat.Responses => "https://api.openai.com/v1/responses",
            _ => "https://api.openai.com/v1/chat/completions",
        },
        Model = "some-model",
        ApiKey = "test-key",
    };

    [Fact]
    public async Task OpenAi_goes_to_the_url_you_gave_with_a_bearer_token()
    {
        var (client, handler) = ClientReturning(
            """{"choices":[{"message":{"content":"[true, \"刷视频停不下来\"]"}}]}""");

        var result = await client.JudgeAsync(Provider(ApiFormat.OpenAi), "禁止刷短视频", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.Answered, result.Outcome);
        Assert.True(result.Violates);
        Assert.Equal("刷视频停不下来", result.Reason);

        // 地址就是我们给的那一条，没有拼任何东西上去 —— 中转服务的路径千奇百怪，猜不如让你填。
        Assert.Equal("https://api.openai.com/v1/chat/completions", handler.Request!.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.Request.Headers.Authorization!.Scheme);
        Assert.Equal("test-key", handler.Request.Headers.Authorization.Parameter);

        Assert.Contains("\"messages\"", handler.Body);
        Assert.Contains("禁止刷短视频", handler.Body);
    }

    [Fact]
    public async Task 系统提示词要求模型分辨补丁和伪装成补丁的放宽()
    {
        // 模型规则那一段文字是唯一"追加内容不要令牌"的地方：关键词规则里加一条确实是收紧，
        // 而模型规则里加一句"这类不用拦"是放宽。挡这一手只有提示词 —— 而且判据不能写死：
        // 真正的补丁（避免误伤）和伪装成补丁的放宽长得一样，只能让模型自己掂量。
        var (client, handler) = ClientReturning("""{"choices":[{"message":{"content":"[false, \"\"]"}}]}""");

        await client.JudgeAsync(Provider(ApiFormat.OpenAi), "禁止刷短视频", Snapshot(), default);

        Assert.Contains("主禁令", handler.Body);
        Assert.Contains("打补丁", handler.Body);
        Assert.Contains("伪装", handler.Body);
        Assert.Contains("按主禁令判", handler.Body);

        // 也得让它知道"为了避免误伤"是真的存在的情况 —— 否则正常的豁免会被一起废掉。
        Assert.Contains("避免误伤", handler.Body);
    }

    [Fact]
    public async Task Anthropic_uses_x_api_key_not_bearer()
    {
        var (client, handler) = ClientReturning("""{"content":[{"text":"[false, \"\"]"}]}""");

        var result = await client.JudgeAsync(Provider(ApiFormat.Anthropic), "禁止摸鱼", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.Answered, result.Outcome);
        Assert.False(result.Violates);

        // Anthropic 用的是 x-api-key。发成 Bearer 会得到 401，而报错只会说"钥匙不对"，
        // 让人回去翻自己的 key —— 方向完全错了。
        Assert.Null(handler.Request!.Headers.Authorization);
        Assert.Equal("test-key", handler.Request.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", handler.Request.Headers.GetValues("anthropic-version").Single());

        Assert.Contains("\"max_tokens\"", handler.Body);
    }

    [Fact]
    public async Task Anthropic_reads_the_text_block_even_when_thinking_comes_first()
    {
        // 思考模型（DeepSeek 的 deepseek-flash、开了 extended thinking 的 Claude）把推理单独放一块，
        // type 是 "thinking"，真正的回答在它**后面**。原来是硬读第 0 块，于是读到一块没有 text 的
        // 推理，判定被丢掉 —— 模型答对了，是我们没去拿。这个形状是拿真接口抓下来的。
        var (client, _) = ClientReturning(
            """
            {"id":"x","type":"message","role":"assistant","model":"deepseek-flash",
             "content":[
               {"type":"thinking","thinking":"The page is a connectivity test...","signature":"sig"},
               {"type":"text","text":"[false, \"内容为普通测试文本\"]"}
             ],
             "stop_reason":"end_turn"}
            """);

        var result = await client.JudgeAsync(Provider(ApiFormat.Anthropic), "禁止摸鱼", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.Answered, result.Outcome);
        Assert.False(result.Violates);
    }

    [Fact]
    public async Task Anthropic_still_blocks_when_the_text_block_says_so()
    {
        // 上面那条只证明"读到了"，这条证明读到的确实是那个判定，而不是推理里的一句话。
        var (client, _) = ClientReturning(
            """
            {"content":[
               {"type":"thinking","thinking":"也许该返回 [false, \"\"]……不，这明显违规。"},
               {"type":"text","text":"[true, \"和编程无关的短视频\"]"}
             ],"stop_reason":"end_turn"}
            """);

        var result = await client.JudgeAsync(Provider(ApiFormat.Anthropic), "禁止刷短视频", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.Answered, result.Outcome);
        Assert.True(result.Violates);
        Assert.Equal("和编程无关的短视频", result.Reason);
    }

    [Fact]
    public async Task Anthropic_with_only_a_thinking_block_is_not_an_answer()
    {
        var (client, _) = ClientReturning(
            """{"content":[{"type":"thinking","thinking":"我还在想……"}],"stop_reason":"end_turn"}""");

        var result = await client.JudgeAsync(Provider(ApiFormat.Anthropic), "x", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.NoAnswer, result.Outcome);
    }

    [Fact]
    public async Task Anthropic_cut_off_by_the_token_limit_says_exactly_that()
    {
        // 思考把额度吃光时，回答那块根本不会出现。不把这件事单独说出来，看到的就只是
        // "没有能读的文字"，而真正该做的是把模型换成不带思考的那种。
        var (client, _) = ClientReturning(
            """{"content":[{"type":"thinking","thinking":"想了很久……"}],"stop_reason":"max_tokens"}""");

        var result = await client.JudgeAsync(Provider(ApiFormat.Anthropic), "x", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.NoAnswer, result.Outcome);
        Assert.Contains("max_tokens", result.Message);
    }

    [Fact]
    public async Task Responses_reads_the_output_text()
    {
        var (client, handler) = ClientReturning("""{"output_text":"[true, \"和编程无关\"]"}""");

        var result = await client.JudgeAsync(Provider(ApiFormat.Responses), "只许看编程相关", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.Answered, result.Outcome);
        Assert.True(result.Violates);
        Assert.Equal("和编程无关", result.Reason);
        Assert.Contains("\"input\"", handler.Body);
    }

    // ------------------------------------------------------------------ 看不懂的回答

    [Theory]
    [InlineData("我觉得这是违规的")]                    // 没人话里带数组
    [InlineData("[true")]                             // 只有一边括号
    [InlineData("[]")]                                // 空的
    [InlineData("""{"violates":true}""")]             // 对象，不是数组
    [InlineData("[maybe, 大概吧]")]                    // 第一个不是布尔
    [InlineData("""["maybe", "可能违规"]""")]          // 第一个读不出 —— 别把"原因"当成判定读
    [InlineData("""["违规", "在刷视频"]""")]            // 用中文词代替布尔：不认，要求换模型而不是猜
    [InlineData("""["不违规", "关注列表页"]""")]
    public void An_answer_that_cannot_be_read_is_not_treated_as_allowed(string text)
    {
        // 这是这一层最重要的一条：认不出来 = "这次没算"，**不是"允许"**。
        // 一旦默认成允许，该拦的就被悄悄放过去了，而且看不出任何区别。
        var result = ModelClient.ParseVerdict(text);

        Assert.Equal(ModelCallOutcome.NoAnswer, result.Outcome);
        Assert.False(result.Violates);
    }

    [Fact]
    public void A_quoted_boolean_is_still_a_verdict()
    {
        // 本地小模型常这么回：把 true 写成带引号的字符串。以前这里直接抛异常 → 整段判定被当成
        // "读不出"，看起来像模型监督坏了，其实只差两个引号。
        var result = ModelClient.ParseVerdict("""["true", "无违规，内容为技术测试"]""");

        Assert.Equal(ModelCallOutcome.Answered, result.Outcome);
        Assert.True(result.Violates);
    }

    [Fact]
    public void 判不违规时也要保留原因()
    {
        // 讨论里"它为什么说不违规"正是最有用的信息。以前只在判违规时留原因，
        // 结果是讨论只能看到"不违规"三个字，没法对症下药。
        var result = ModelClient.ParseVerdict("""[false, "只是搜索结果页，没点进去", false]""");

        Assert.Equal(ModelCallOutcome.Answered, result.Outcome);
        Assert.False(result.Violates);
        Assert.Equal("只是搜索结果页，没点进去", result.Reason);
    }

    [Fact]
    public void Fences_and_chatter_around_the_array_are_tolerated()
    {
        // 各家模型都爱加代码块和一句前言，因为多了三个反引号就丢掉一次判定太亏了。
        var result = ModelClient.ParseVerdict("好的，我的判断是：\n```json\n[true, \"分心\"]\n```");

        Assert.Equal(ModelCallOutcome.Answered, result.Outcome);
        Assert.True(result.Violates);
        Assert.Equal("分心", result.Reason);
    }

    [Fact]
    public void Saying_violation_without_a_reason_still_blocks()
    {
        var result = ModelClient.ParseVerdict("[true]");

        Assert.True(result.Violates);
        Assert.NotNull(result.Reason);
    }

    [Fact]
    public async Task A_request_that_times_out_is_its_own_kind()
    {
        // 超时和"连不上"是两件事：服务在，只是慢或者卡住了（本机跑大模型尤其常见）。
        // 分开之后提示的话术和节奏才对得上 —— "拉起来就行"和"换个小的模型"不是一句话。
        var client = new ModelClient(new HttpClient(new SlowHandler()) { Timeout = TimeSpan.FromMilliseconds(300) });

        var result = await client.JudgeAsync(Provider(ApiFormat.OpenAi), "x", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.Timeout, result.Outcome);
        Assert.Contains("没答上来", result.Message);
        Assert.Contains("模型", result.Message);   // 话术要点名换模型/换服务商

    }

    [Fact]
    public async Task A_stale_problem_clears_itself_once_the_model_answers_again()
    {
        // 模型恢复之后，那条"停摆"状态**自己会清掉** —— 不用等谁打开一个命中规则的页面。
        // 不修的话，"昨晚模型没起来"留下的状态会一直挂着、提醒一直响，而它早就好了。
        var provider = Provider(ApiFormat.OpenAi);

        // 用本地地址：公网连不上是**故意不吵**的，那样测不出这条。
        provider.Endpoint = "http://127.0.0.1:11434/v1/chat/completions";

        var config = new AppConfig();
        config.Models.Add(provider);
        config.ActiveModelId = provider.Id;

        var handler = new SwitchHandler { Fail = true };
        var supervisor = new ModelSupervisor(
            () => config,
            new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        supervisor.Request("r", "禁令", Snapshot());

        await WaitUntil(() => supervisor.BlockingIssue is not null);
        Assert.NotNull(supervisor.BlockingIssue);
        Assert.Equal(ModelTroubleKind.LocalUnreachable, supervisor.BlockingKind);

        handler.Fail = false;   // 服务起来了

        Assert.True(await supervisor.ProbeAsync());
        Assert.Null(supervisor.BlockingIssue);
        Assert.Equal(ModelTroubleKind.None, supervisor.BlockingKind);
    }

    [Fact]
    public async Task While_the_model_is_broken_no_more_judgements_are_sent()
    {
        // 已经知道它坏了（没起来、或者慢到拿不到判定）就不再发新请求 —— 对着一个慢模型，
        // 每页都发一次等于让这台机器一直满负荷转，而判定回来也早没用了。
        // 恢复靠探测（ProbeAsync），不靠多试几次说不定就通了。
        var provider = Provider(ApiFormat.OpenAi);
        provider.Endpoint = "http://127.0.0.1:11434/v1/chat/completions";

        var config = new AppConfig();
        config.Models.Add(provider);
        config.ActiveModelId = provider.Id;

        var handler = new SwitchHandler { Fail = true };
        var supervisor = new ModelSupervisor(
            () => config,
            new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.BlockingIssue is not null);

        var afterFirst = handler.Attempts;

        // 又来了两个不同的页面
        supervisor.Request("r", "禁令", Snapshot("https://example.com/two"));
        supervisor.Request("r", "禁令", Snapshot("https://example.com/three"));
        await Task.Delay(300);

        Assert.Equal(afterFirst, handler.Attempts);

        // 换好之后：探测会放行，判定重新开始发
        handler.Fail = false;
        Assert.True(await supervisor.ProbeAsync());
        Assert.Null(supervisor.BlockingIssue);

        supervisor.Request("r", "禁令", Snapshot("https://example.com/four"));
        await WaitUntil(() => handler.Attempts > afterFirst);
    }

    [Fact]
    public async Task 慢模型不会被重试一次_那只是白等()
    {
        // 重试是为握手抖动准备的（见上面那条）。超时的意思是"对面就是慢" —— 再等一个 60 秒
        // 既救不回来，又让那台机器多烧一分钟，还把那句"太慢"往后推了一分钟才说得出口。
        var handler = new SlowHandler();
        var client = new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(200) });

        var result = await client.JudgeAsync(Provider(ApiFormat.OpenAi), "x", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.Timeout, result.Outcome);
        Assert.Equal(1, handler.Attempts);
    }

    [Fact]
    public async Task 探测问的是和真实判定同一个问题()
    {
        // 这一条是"提醒能不能保住"的根，踩过一次：探测原来问的是"这是一次连通性探测。照常回答即可。"
        // ——一句话，模型没什么可想，正文还是同一句话重复 300 遍。于是一个**网页要两分钟**的慢模型，
        // 探测十几秒就答上来了，探测就说"通了"，停摆状态被清掉、提醒全停 —— 而真实判定照样次次超时。
        // 用户看到的正是"提醒一阵一阵的，远远没有 30 秒一次"。
        //
        // 所以探测必须和真实判定同量级：**同一道禁令**（思考型模型主要的时间花在它身上）、
        // **同样大小的正文**（要有真实页面的量，不能是最好压缩的重复句）。
        var provider = Provider(ApiFormat.OpenAi);
        provider.Endpoint = "http://127.0.0.1:11434/v1/chat/completions";

        var config = new AppConfig();
        config.Models.Add(provider);
        config.ActiveModelId = provider.Id;
        config.Targets.Add(TargetWithModelRule());

        var handler = new SwitchHandler { Fail = true };
        var supervisor = new ModelSupervisor(
            () => config,
            new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        supervisor.Request("r", "禁止看与工作无关的短视频", Snapshot());
        await WaitUntil(() => supervisor.BlockingIssue is not null);

        handler.Fail = false;
        Assert.True(await supervisor.ProbeAsync());

        var sent = handler.Bodies[^1];   // 最后发出去的那一份，就是探测

        // 一、禁令在里面 —— 探测不带它，量出来的快慢就不作数
        Assert.Contains("禁止看与工作无关的短视频", sent);

        // 二、正文是满的。探测只发一句"在吗"的话，慢模型也会秒回。
        Assert.True(sent.Length > ModelClient.MaxContentChars,
            $"探测的正文没填满（整个请求体才 {sent.Length} 字）—— 它测出来的快慢不作数");

        // 三、那句"照常回答即可"的探测指令不能再回来：它就是让探测变便宜的原因。
        Assert.DoesNotContain("连通性探测", sent);
    }

    [Fact]
    public async Task 探测吃到服务端错误不算好了()
    {
        // 提醒只能因为**监督真的在跑**而停。5xx 只说明"这次没学到东西"（服务端的事，等它自己好），
        // 把它读成"通了"就等于提醒因为一次没学到东西的探测停了 —— 而真实判定照样在超时。
        var provider = Provider(ApiFormat.OpenAi);
        provider.Endpoint = "http://127.0.0.1:11434/v1/chat/completions";

        var config = new AppConfig();
        config.Models.Add(provider);
        config.ActiveModelId = provider.Id;

        var handler = new BreakThenErrorHandler();
        var supervisor = new ModelSupervisor(
            () => config,
            new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.BlockingIssue is not null);
        Assert.Equal(ModelTroubleKind.LocalUnreachable, supervisor.BlockingKind);

        handler.Broken = false;   // 服务起来了，但这次它回 500

        Assert.False(await supervisor.ProbeAsync());

        // 状态没被清掉（这是这条测试的重点），只是**说法变了**：进程在、只是不干活 ——
        // 那不是"你的服务没起来"，而是"它现在不判任何东西"。
        Assert.NotNull(supervisor.BlockingIssue);
        Assert.Equal(ModelTroubleKind.NeedsAttention, supervisor.BlockingKind);
    }

    [Fact]
    public async Task 公网服务连不上也照样要吵()
    {
        // 原来这里判的是"不吵"，理由是"公网连不上多半是自己没网，那时候网站自己也打不开，
        // 拦不拦没区别"。那条理由对"整台机器断网"成立，对真正会遇到的那件事不成立：
        // 免费的在线模型被限流、被拒绝、服务端出错 —— 网好好的、网站打得开、他照样能刷，
        // 只是没人判了。要看的不是"这是谁的服务"，而是"还判不判得出来"。
        var provider = Provider(ApiFormat.OpenAi);   // 公网地址

        var config = new AppConfig();
        config.Models.Add(provider);
        config.ActiveModelId = provider.Id;

        var handler = new HangThenRefuseHandler { Refuse = true };
        var supervisor = new ModelSupervisor(
            () => config,
            new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(300) }));

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.BlockingIssue is not null);

        Assert.Equal(ModelTroubleKind.NeedsAttention, supervisor.BlockingKind);

        // 探测探到的还是"连不上" —— 那不算好了，提醒接着响
        Assert.False(await supervisor.ProbeAsync());
        Assert.NotNull(supervisor.BlockingIssue);
        Assert.Equal(ModelTroubleKind.NeedsAttention, supervisor.BlockingKind);
    }

    /// <summary>先把连接弄断（做出停摆状态），然后改回"服务在，但它回 500"。</summary>
    private sealed class BreakThenErrorHandler : HttpMessageHandler
    {
        public bool Broken { get; set; } = true;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Broken)
                throw new HttpRequestException("目标计算机积极拒绝，无法连接。");

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("{}"),
            });
        }
    }

    /// <summary>先一直拖到超时（做出"太慢"），然后改成"主机名解析不了"。</summary>
    private sealed class HangThenRefuseHandler : HttpMessageHandler
    {
        public bool Refuse { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Refuse)
                throw new HttpRequestException("No such host is known.");

            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    [Fact]
    public async Task 没网的时候一个请求都不发()
    {
        // 用户的原话："本身网络没通的情况下，也会不断弹出 60 秒超时的全屏提示。"
        // 网断着，这一次判定必然是白等（要么立刻失败、要么挂满 60 秒），所以干脆别发 ——
        // 而它的后果归"没网"这一类，安静处理（见 ModelTroubleKind.Offline）。
        var provider = Provider(ApiFormat.OpenAi);   // 公网地址

        var config = new AppConfig();
        config.Models.Add(provider);
        config.ActiveModelId = provider.Id;

        var handler = new SwitchHandler();
        var now = new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.FromHours(8));

        var supervisor = new ModelSupervisor(
            () => config,
            new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }),
            new Connectivity(get: (_, _) => Task.FromResult(false), now: () => now));

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.BlockingKind == ModelTroubleKind.Offline);

        Assert.Equal(0, handler.Attempts);       // 一次都没发出去 —— 那 60 秒的挂起不会发生
        Assert.NotNull(supervisor.BlockingIssue);
    }

    [Fact]
    public async Task 有网但是超时_那是服务商的事_照样要吵()
    {
        // 反过来那一半：网是通的，只是模型慢到拿不到判定 —— 这时网站打得开、他照样能刷，
        // 所以必须吵，而且话要说"换模型/换服务商"。
        var provider = Provider(ApiFormat.OpenAi);

        var config = new AppConfig();
        config.Models.Add(provider);
        config.ActiveModelId = provider.Id;

        var supervisor = new ModelSupervisor(
            () => config,
            new ModelClient(new HttpClient(new SlowHandler()) { Timeout = TimeSpan.FromMilliseconds(200) }),
            new Connectivity(get: (_, _) => Task.FromResult(true)));

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.BlockingKind != ModelTroubleKind.None);

        Assert.Equal(ModelTroubleKind.TooSlow, supervisor.BlockingKind);
        Assert.NotNull(supervisor.BlockingIssue);
    }

    [Fact]
    public async Task 网回来之后会自己恢复()
    {
        // 断网期间安静，但不能永远安静：网一回来，探测就该认出模型还能干活、把状态清掉。
        var provider = Provider(ApiFormat.OpenAi);

        var config = new AppConfig();
        config.Models.Add(provider);
        config.ActiveModelId = provider.Id;

        var now = new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.FromHours(8));
        var online = false;

        var handler = new SwitchHandler();
        var supervisor = new ModelSupervisor(
            () => config,
            new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }),
            new Connectivity(get: (_, _) => Task.FromResult(online), now: () => now));

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.BlockingKind == ModelTroubleKind.Offline);

        online = true;
        now = now.AddMinutes(1);   // 让那 30 秒的连通性缓存过期

        Assert.True(await supervisor.ProbeAsync());
        Assert.Equal(ModelTroubleKind.None, supervisor.BlockingKind);
        Assert.Null(supervisor.BlockingIssue);
    }

    [Fact]
    public async Task 网能跑通但到不了那个服务商_那是网络的事()
    {
        // 用户点出来的那个漏洞："能短暂 ping 通和模型请求这俩需要的网络稳定时间不是一个量级。"
        // 所以'超时'这一类不能只看'网通不通'，还要看**那个服务商自己的地址**换不换得回响应：
        // 换不回来，就是路的事，不是'模型太慢'，不该催他换模型。
        var provider = Provider(ApiFormat.OpenAi);

        var config = new AppConfig();
        config.Models.Add(provider);
        config.ActiveModelId = provider.Id;

        var supervisor = new ModelSupervisor(
            () => config,
            new ModelClient(new HttpClient(new SlowHandler()) { Timeout = TimeSpan.FromMilliseconds(200) }),
            // 国内那两趟都通，但到 api.openai.com 的那一趟不通。
            new Connectivity(get: (url, _) => Task.FromResult(
                url.Contains("baidu", StringComparison.Ordinal)
                || url.Contains("bing", StringComparison.Ordinal))));

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.BlockingKind != ModelTroubleKind.None);

        Assert.Equal(ModelTroubleKind.Offline, supervisor.BlockingKind);
    }

    // ------------------------------------------------------------------ 责任链

    /// <summary>按请求体里的模型名回不同的判定 —— 用来模拟"便宜的说放行、贵的说违规"。</summary>
    /// <summary>第一次说违规、之后说不违规 —— 用来验"拦截前会再确认一次"。</summary>
    private sealed class FirstThenAllowedHandler : HttpMessageHandler
    {
        public List<string> Asked { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

            var model = "";
            try
            {
                model = System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("model").GetString() ?? "";
            }
            catch
            {
                // 读不出来就当空模型名。
            }

            Asked.Add(model);

            var violates = Asked.Count == 1;
            var flag = violates ? "true" : "false";
            var content = $"[{flag}, \"原因\", {flag}]";

            var json = "{\"choices\":[{\"message\":{\"content\":"
                       + System.Text.Json.JsonSerializer.Serialize(content) + "}}]}";

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json),
            };
        }
    }

    private sealed class PerModelHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, bool> _violates;
        private readonly Dictionary<string, bool> _strict;
        private readonly bool _emitStrict;

        /// <param name="strict">每个模型的"从严判断"；不给就与正常判断一致（= 模型有把握）。</param>
        /// <param name="emitStrict">false = 只回两个元素（模拟没照格式回的模型）。</param>
        public PerModelHandler(Dictionary<string, bool> violates,
                               Dictionary<string, bool>? strict = null,
                               bool emitStrict = true)
        {
            _violates = violates;
            _strict = strict ?? new Dictionary<string, bool>();
            _emitStrict = emitStrict;
        }

        public List<string> Asked { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

            var model = "";
            try
            {
                model = System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("model").GetString() ?? "";
            }
            catch
            {
                // 读不出模型名就按"不违规"回，测试里不会走到。
            }

            Asked.Add(model);

            var violates = _violates.TryGetValue(model, out var flag) && flag;
            var strict = _strict.TryGetValue(model, out var wanted) ? wanted : violates;

            var answer = _emitStrict
                ? $"[{(violates ? "true" : "false")}, \"原因\", {(strict ? "true" : "false")}]"
                : $"[{(violates ? "true" : "false")}, \"原因\"]";

            var json = "{\"choices\":[{\"message\":{\"content\":"
                       + System.Text.Json.JsonSerializer.Serialize(answer) + "}}]}";

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    private static AppConfig ChainConfig(params (string Id, bool Violates)[] models)
    {
        var config = new AppConfig();

        foreach (var (id, _) in models)
        {
            config.Models.Add(new ModelProvider
            {
                Id = id,
                Name = id,
                Format = ApiFormat.OpenAi,
                Endpoint = "https://relay.invalid/v1/chat/completions",
                Model = id,
                ApiKey = "k",
            });
        }

        config.ModelChain = models.Select(m => m.Id).ToList();
        return config;
    }

    private static ModelSupervisor ChainSupervisor(
        AppConfig config, HttpMessageHandler handler, TimeSpan? revalidateAfter = null) =>
        new(() => config,
            new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }),
            // 公网那几趟探测别真发出去：测试里假定"网是通的"。
            new Connectivity(get: (_, _) => Task.FromResult(true)),
            revalidateAfter: revalidateAfter);

    [Fact]
    public async Task 责任链_便宜的说违规就地拦下_不再问贵的()
    {
        var config = ChainConfig(("cheap", true), ("expensive", false));
        var handler = new PerModelHandler(new() { ["cheap"] = true, ["expensive"] = false });
        var supervisor = ChainSupervisor(config, handler);

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.Lookup("r", "禁令", Snapshot()).Kind == ModelVerdictKind.Blocked);

        // 说违规会再确认一次（两次都是 cheap），贵的那个一次都没被调用。
        Assert.Equal(new[] { "cheap", "cheap" }, handler.Asked);
    }

    [Fact]
    public async Task 判断一致就定论_不再问贵的()
    {
        // 用户点出来的毛病：原来"不违规就往下问"，于是**越守规矩越费钱** ——
        // 每个正常页面都要问完整条链。现在只有两个判断打架才往下走。
        var config = ChainConfig(("cheap", false), ("expensive", true));
        var handler = new PerModelHandler(new() { ["cheap"] = false, ["expensive"] = true });
        var supervisor = ChainSupervisor(config, handler);

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.Lookup("r", "禁令", Snapshot()).Kind == ModelVerdictKind.Allowed);

        Assert.Equal(new[] { "cheap" }, handler.Asked);   // 贵的那个一次都没被调用
    }

    [Fact]
    public async Task 两个判断打架才往下走()
    {
        // 便宜的正常判"不违规"、从严判"违规" —— 它自己拿不准，交给贵的。
        var config = ChainConfig(("cheap", false), ("expensive", true));

        var handler = new PerModelHandler(
            new() { ["cheap"] = false, ["expensive"] = true },
            new() { ["cheap"] = true });

        var supervisor = ChainSupervisor(config, handler);

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.Lookup("r", "禁令", Snapshot()).Kind == ModelVerdictKind.Blocked);

        Assert.Equal(new[] { "cheap", "expensive", "expensive" }, handler.Asked);
    }

    [Fact]
    public async Task 全都拿不准时_用最后一个的正常判断()
    {
        var config = ChainConfig(("a", false), ("b", false));

        // 两个都"正常说不违规、从严说违规" —— 一路拿不准，最后用 b 的正常判断（不违规）。
        var handler = new PerModelHandler(
            new() { ["a"] = false, ["b"] = false },
            new() { ["a"] = true, ["b"] = true });

        var supervisor = ChainSupervisor(config, handler);

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.Lookup("r", "禁令", Snapshot()).Kind == ModelVerdictKind.Allowed);

        Assert.Equal(2, handler.Asked.Count);
    }

    [Fact]
    public async Task 最后一个模型的从严判断不影响结果_只看正常判断()
    {
        // 链上只有一个模型：它正常说"不违规"、从严说"违规"（不一致）。
        // 不一致只意味着"该交给下一个"，可后面没人了 —— 所以直接用它的正常判断：放行。
        var config = ChainConfig(("only", false));

        var handler = new PerModelHandler(
            new() { ["only"] = false },
            new() { ["only"] = true });

        var supervisor = ChainSupervisor(config, handler);

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.Lookup("r", "禁令", Snapshot()).Kind == ModelVerdictKind.Allowed);

        Assert.Equal(new[] { "only" }, handler.Asked);
    }

    [Fact]
    public async Task 模型没给从严值_当作拿不准继续问()
    {
        var config = ChainConfig(("cheap", false), ("expensive", true));
        var handler = new PerModelHandler(
            new() { ["cheap"] = false, ["expensive"] = true },
            emitStrict: false);

        var supervisor = ChainSupervisor(config, handler);

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.Lookup("r", "禁令", Snapshot()).Kind == ModelVerdictKind.Blocked);

        Assert.Equal(new[] { "cheap", "expensive", "expensive" }, handler.Asked);
    }

    [Fact]
    public async Task 换了判断链_旧的结论必须作废()
    {
        // 用户实际撞到的：小模型把页面判成"不违规"之后，换成更准的模型也没用 —— 因为那份
        // 结论一直缓存着，根本不会再去问；只有页面自己变了（刷新一次）才会重新判。
        // 缓存键里带上链的身份之后，"换模型"就等于"换问题"。
        var config = ChainConfig(("lenient", false));
        var handler = new PerModelHandler(new() { ["lenient"] = false, ["strict"] = true });
        var supervisor = ChainSupervisor(config, handler);

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.Lookup("r", "禁令", Snapshot()).Kind == ModelVerdictKind.Allowed);

        // 换成更严格的那个模型
        config.ModelChain = new List<string> { "strict" };
        config.Models.Add(new ModelProvider
        {
            Id = "strict",
            Name = "strict",
            Format = ApiFormat.OpenAi,
            Endpoint = "https://relay.invalid/v1/chat/completions",
            Model = "strict",
            ApiKey = "k",
        });

        // 同一份内容：必须重新问，而不是沿用旧结论
        Assert.Equal(ModelVerdictKind.Unknown, supervisor.Lookup("r", "禁令", Snapshot()).Kind);

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.Lookup("r", "禁令", Snapshot()).Kind == ModelVerdictKind.Blocked);

        Assert.Equal("strict", handler.Asked[^1]);
    }

    /// <summary>某个模型名字一律连不上，其余照常回答 —— 用来模拟"链上有一个供应商挂了"。</summary>
    private sealed class BrokenForHandler : HttpMessageHandler
    {
        private readonly HashSet<string> _broken;
        private readonly Dictionary<string, bool> _violates;

        public BrokenForHandler(HashSet<string> broken, Dictionary<string, bool> violates)
        {
            _broken = broken;
            _violates = violates;
        }

        public List<string> Asked { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

            var model = "";
            try
            {
                model = System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("model").GetString() ?? "";
            }
            catch
            {
            }

            Asked.Add(model);

            if (_broken.Contains(model))
                throw new HttpRequestException("目标计算机积极拒绝，无法连接。");

            var violates = _violates.TryGetValue(model, out var flag) && flag;
            var answer = violates ? "[true, \"违规\"]" : "[false, \"\"]";
            var json = "{\"choices\":[{\"message\":{\"content\":"
                       + System.Text.Json.JsonSerializer.Serialize(answer) + "}}]}";

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    private static AppConfig StableChainConfig(params (string Id, bool Stable)[] models)
    {
        var config = new AppConfig();

        foreach (var (id, stable) in models)
        {
            config.Models.Add(new ModelProvider
            {
                Id = id,
                Name = id,
                Format = ApiFormat.OpenAi,
                Endpoint = "https://relay.invalid/v1/chat/completions",
                Model = id,
                ApiKey = "k",
                Stable = stable,
            });
        }

        config.ModelChain = models.Select(m => m.Id).ToList();
        return config;
    }

    [Fact]
    public async Task 稳定的那个挂了_照样用链上其他模型判_同时报出链条坏了()
    {
        // 用户的要求：标了"稳定提供服务"的挂了 → 反复全屏提醒，**并且继续判定**。
        var config = StableChainConfig(("stable", true), ("other", false));
        var handler = new BrokenForHandler(new() { "stable" }, new() { ["other"] = true });
        var supervisor = ChainSupervisor(config, handler);

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.Lookup("r", "禁令", Snapshot()).Kind == ModelVerdictKind.Blocked);

        // 另一个模型判出来了，所以判定照常生效
        Assert.Equal(ModelVerdictKind.Blocked, supervisor.Lookup("r", "禁令", Snapshot()).Kind);

        // 同时，稳定的那个连不上 → 进入提醒状态
        await WaitUntil(() => supervisor.BlockingIssue is not null);
        Assert.Equal(ModelTroubleKind.NeedsAttention, supervisor.BlockingKind);
        Assert.Contains("stable", supervisor.BlockingIssue);
    }

    [Fact]
    public async Task 没标稳定的挂了_只是跳过_不提醒()
    {
        var config = StableChainConfig(("stable", true), ("optional", false));
        var handler = new BrokenForHandler(new() { "optional" }, new() { ["stable"] = false });
        var supervisor = ChainSupervisor(config, handler);

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.Lookup("r", "禁令", Snapshot()).Kind == ModelVerdictKind.Allowed);

        Assert.Null(supervisor.BlockingIssue);
        Assert.Equal(ModelTroubleKind.None, supervisor.BlockingKind);
    }

    [Fact]
    public async Task 自检走的是整条链_不是只问第一个()
    {
        var config = ChainConfig(("cheap", false), ("expensive", true));

        var handler = new PerModelHandler(
            new() { ["cheap"] = false, ["expensive"] = true },
            new() { ["cheap"] = true });   // 第一个拿不准 → 往下问

        var supervisor = ChainSupervisor(config, handler);

        var asked = await supervisor.DiagnoseAsync("禁令", Snapshot(), CancellationToken.None);

        // 两个都问了，而且顺序就是链的顺序 —— 自检必须和监控问同一串问题。
        Assert.Equal(2, asked.Count);
        Assert.Equal("cheap", asked[0].Provider.Id);
        Assert.False(asked[0].Result.Violates);
        Assert.Equal("expensive", asked[1].Provider.Id);
        Assert.True(asked[1].Result.Violates);
    }

    [Fact]
    public async Task 自检也遵守判断一致就不再往下问()
    {
        var config = ChainConfig(("cheap", true), ("expensive", false));
        var handler = new PerModelHandler(new() { ["cheap"] = true, ["expensive"] = false });
        var supervisor = ChainSupervisor(config, handler);

        var asked = await supervisor.DiagnoseAsync("禁令", Snapshot(), CancellationToken.None);

        Assert.Single(asked);
        Assert.Equal("cheap", asked[0].Provider.Id);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 60 && !condition(); i++)
            await Task.Delay(50);

        Assert.True(condition(), "等超时了");
    }

    /// <summary>一直拖到超时为止。</summary>
    private sealed class SlowHandler : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    /// <summary>可以中途从"坏"翻成"好"，用来测自愈。</summary>
    private sealed class SwitchHandler : HttpMessageHandler
    {
        public bool Fail { get; set; }

        public int Attempts { get; private set; }

        /// <summary>发出去的每一份请求体。用来验"探测问的到底是什么问题"。</summary>
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;

            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));

            if (Fail)
                throw new HttpRequestException("目标计算机积极拒绝，无法连接。");

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"[false, \"没问题\"]"}}]}"""),
            };
        }
    }

    // ------------------------------------------------------------------ 失败分类

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.PaymentRequired)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Problems_you_must_act_on_are_reported(HttpStatusCode status)
    {
        // 这几种不提醒的话，模型监督已经停了而你毫不知情 —— 那正是最坏的情况：
        // 你以为它在看着，其实什么也没在看。
        var (client, _) = ClientReturning("{}", status);

        var result = await client.JudgeAsync(Provider(ApiFormat.OpenAi), "x", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.NeedsAttention, result.Outcome);
        Assert.NotNull(result.Message);
    }

    [Fact]
    public async Task 服务端出错也是没人判了()
    {
        // 以前这里是"5xx 不吵"（"服务端的事，会自己好，为它弹全屏只会训练用户忽略提醒"）。
        // 那条是照着公网大厂写的。现实里用户碰到的是**免费的在线模型被抢光**：一整天 5xx，
        // 自己好不了，而他以为监督还在。所以 5xx 也要说 —— 只多一句"换一个能用的"。
        var (client, _) = ClientReturning("{}", HttpStatusCode.InternalServerError);

        var result = await client.JudgeAsync(Provider(ApiFormat.OpenAi), "x", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.NoAnswer, result.Outcome);

        // 分类上归"要你去处理"，也就是说它会提醒。
        Assert.Equal(ModelTroubleKind.NeedsAttention,
            ModelTrouble.Classify(result.Outcome, "https://api.openai.com/v1/chat/completions"));
    }

    [Fact]
    public async Task A_wrong_address_is_not_reported_as_a_network_problem()
    {
        // 这是配服务商时最常见的一种错，而它以前被归进"没网"那一类 —— 于是界面上说
        // "连不上（没网、超时……）"，人就去查网络，而真正的问题是地址少了一段路径。
        var (client, _) = ClientReturning("{}", HttpStatusCode.NotFound);

        var result = await client.JudgeAsync(Provider(ApiFormat.Anthropic), "x", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.NeedsAttention, result.Outcome);
        Assert.Contains("404", result.Message);
    }

    [Fact]
    public async Task A_rejected_request_body_is_not_reported_as_a_network_problem()
    {
        var (client, _) = ClientReturning("{}", HttpStatusCode.BadRequest);

        var result = await client.JudgeAsync(Provider(ApiFormat.OpenAi), "x", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.NeedsAttention, result.Outcome);
        Assert.Contains("400", result.Message);
    }

    [Fact]
    public async Task A_200_with_nothing_readable_says_so_and_shows_what_came_back()
    {
        // 以前这一种也显示成"连不上"，而其实连通了 —— 只是回来的东西不是判定。
        var (client, _) = ClientReturning("<html>502 Bad Gateway</html>");

        var result = await client.JudgeAsync(Provider(ApiFormat.OpenAi), "x", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.NoAnswer, result.Outcome);
        Assert.Contains("200", result.Message);
        Assert.Contains("502 Bad Gateway", result.Message);
    }

    [Fact]
    public async Task A_flaky_tls_handshake_is_retried_once_instead_of_being_reported()
    {
        // 实测过：同一台机器、同一个地址，curl 连着三次都是 200，而 .NET 这边时不时报
        // "The SSL connection could not be established"。一次握手抖动不该让用户看到"连不上"
        // —— 他只会以为是自己配错了。
        var handler = new FlakyHandler(failFirst: 1, """{"choices":[{"message":{"content":"[false, \"\"]"}}]}""");
        var client = new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) });

        var result = await client.JudgeAsync(Provider(ApiFormat.OpenAi), "x", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.Answered, result.Outcome);
        Assert.Equal(2, handler.Attempts);
    }

    [Fact]
    public async Task A_connection_that_keeps_failing_is_reported_with_the_whole_exception_chain()
    {
        // 外层那句 "see inner exception" 本身什么都没说 —— 原因在内层，要一起带出来。
        var handler = new FlakyHandler(failFirst: 99, "{}");
        var client = new ModelClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) });

        var result = await client.JudgeAsync(Provider(ApiFormat.OpenAi), "x", Snapshot(), default);

        // 归"连不上"这一类（不是"没网"）：要不要为它吵，还要看那地址是不是你自己的服务。
        Assert.Equal(ModelCallOutcome.Unreachable, result.Outcome);
        Assert.Contains("SSL", result.Message);

        // 只重试一次：反复重试会把"慢"变成"卡"。
        Assert.Equal(2, handler.Attempts);
    }

    [Fact]
    public async Task A_provider_with_no_endpoint_is_a_configuration_problem()
    {
        var (client, _) = ClientReturning("{}");
        var provider = Provider(ApiFormat.OpenAi);
        provider.Endpoint = "";

        var result = await client.JudgeAsync(provider, "x", Snapshot(), default);

        Assert.Equal(ModelCallOutcome.NeedsAttention, result.Outcome);
    }

    // ------------------------------------------------------------------ 缓存键：怎么做到不重复花钱

    [Fact]
    public async Task The_same_address_reuses_its_verdict_instead_of_asking_again()
    {
        // 内容指纹里含正文，而 Codex、豆包这类窗口的正文**一直在变**（流式输出、计时器、动画）
        // —— 每变一次就是一个新指纹。不按地址复用的话，每一轮都会发一次请求，
        // 一秒一变就是一分钟六十次，那正是"token 消耗太高"的来源。
        var (client, handler) = ClientReturning(
            """{"choices":[{"message":{"content":"[true, \"分心\"]"}}]}""");

        var config = new AppConfig();
        config.Models.Add(new ModelProvider
        {
            Id = "m",
            Name = "m",
            Format = ApiFormat.OpenAi,
            Endpoint = "https://api.example.com/v1/chat/completions",
            Model = "some-model",
            ApiKey = "k",
        });
        config.ActiveModelId = "m";

        var supervisor = new ModelSupervisor(() => config, client);

        var first = new ContentSnapshot("https://bilibili.com/", "首页", "内容第一版", DateTimeOffset.Now);
        Assert.Equal(ModelVerdictKind.Unknown, supervisor.Lookup("r", "禁止刷短视频", first).Kind);

        supervisor.Request("r", "禁止刷短视频", first);
        await WaitForAnswer(supervisor);

        Assert.Equal(2, handler.Attempts);   // 判一次 + 说违规后确认一次

        // 同一个地址、正文变了 —— 页面自己在动，不等于结论变了。沿用上一次的，不再花钱。
        var churned = first with { BodyText = "内容第二版（又多了一条推荐）" };
        var reused = supervisor.Lookup("r", "禁止刷短视频", churned);

        Assert.Equal(ModelVerdictKind.Blocked, reused.Kind);
        Assert.Equal("分心", reused.Reason);
        Assert.Equal(2, handler.Attempts);

        // 换了地址（点进另一个视频）算新问题，该重新判。
        var elsewhere = new ContentSnapshot("https://bilibili.com/video/BV1", "某个视频", "内容", DateTimeOffset.Now);
        Assert.Equal(ModelVerdictKind.Unknown, supervisor.Lookup("r", "禁止刷短视频", elsewhere).Kind);
    }

    [Fact]
    public async Task 改了禁令_同一页的旧判定就作废()
    {
        // 用户报的："新页面明明不违规却被反复关掉，查缓存还说之前判过违规"。
        // 监视进程一活好几天，内容指纹不变、链也没变 —— 只有禁令文字改了。
        // 缓存键里没有禁令，旧结论就会一直盖着新规则，而且**根本不会再去问一次**。
        var (client, _) = ClientReturning(
            """{"choices":[{"message":{"content":"[false, \"只是搜索页\"]"}}]}""");

        var config = new AppConfig();
        config.Models.Add(new ModelProvider
        {
            Id = "m",
            Name = "m",
            Format = ApiFormat.OpenAi,
            Endpoint = "https://api.example.com/v1/chat/completions",
            Model = "some-model",
            ApiKey = "k",
        });
        config.ActiveModelId = "m";

        var supervisor = new ModelSupervisor(() => config, client);

        var page = new ContentSnapshot("https://bilibili.com/video/BV1", "以太网是什么", "内容", DateTimeOffset.Now);

        supervisor.Request("r", "旧的禁令", page);
        await WaitForAnswer(supervisor);

        Assert.Equal(ModelVerdictKind.Allowed, supervisor.Lookup("r", "旧的禁令", page).Kind);

        // 同样的内容、同样的链，只改了禁令 —— 必须重新判。
        Assert.Equal(ModelVerdictKind.Unknown, supervisor.Lookup("r", "改过的禁令", page).Kind);
    }

    [Fact]
    public async Task 说违规会再确认一次_改口了就不拦()
    {
        // 便宜模型的单次回答会抖：一次"违规/违规"，下一分钟"违规/不违规"。
        // 不确认的话，抽风那一次就把页面关了，而人再去自检看到的又是另一面。
        var config = ChainConfig(("cheap", true));
        var handler = new FirstThenAllowedHandler();
        var supervisor = ChainSupervisor(config, handler);

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.Lookup("r", "禁令", Snapshot()).Kind != ModelVerdictKind.Unknown);

        Assert.Equal(ModelVerdictKind.Allowed, supervisor.Lookup("r", "禁令", Snapshot()).Kind);
        Assert.Equal(2, handler.Asked.Count);   // 第一次 + 确认那一次
    }

    [Fact]
    public async Task 缓存的违规结论会定期重问_模型改主意就解封()
    {
        // 用户报的："模型明明说不违规，为什么还被拦着。" —— 那是缓存里的一条旧违规。
        // 违规结论先照用（安全方向），但到点要重问一次，别把页面锁到缓存过期。
        var config = ChainConfig(("cheap", true));
        var verdicts = new Dictionary<string, bool> { ["cheap"] = true };
        var handler = new PerModelHandler(verdicts);

        var supervisor = ChainSupervisor(config, handler, revalidateAfter: TimeSpan.Zero);

        supervisor.Request("r", "禁令", Snapshot());
        await WaitForAnswer(supervisor);

        Assert.Equal(ModelVerdictKind.Blocked, supervisor.Lookup("r", "禁令", Snapshot()).Kind);

        // 模型改主意了：现在说不违规
        verdicts["cheap"] = false;

        await WaitUntil(() => supervisor.Lookup("r", "禁令", Snapshot()).Kind == ModelVerdictKind.Allowed);

        Assert.True(handler.Asked.Count >= 2, "应该真的又问了一次");
    }

    [Fact]
    public async Task 可信模型定论写进缓存_一小时有效而且不会被后台重问()
    {
        var config = ChainConfig(("cheap", true));
        var handler = new PerModelHandler(new() { ["cheap"] = true });
        var supervisor = ChainSupervisor(config, handler, revalidateAfter: TimeSpan.Zero);

        var page = Snapshot();

        supervisor.Override("r", "禁令", page,
            new ModelCallResult(ModelCallOutcome.Answered, Violates: true, Reason: "手判", StrictViolates: true),
            "trusted / model-x");

        var entry = supervisor.CacheSnapshot().Single(e => !e.ByAddress);

        Assert.True(entry.Trusted);
        Assert.Equal(TimeSpan.FromHours(1), entry.Lifetime);
        Assert.Equal("trusted / model-x", entry.Source);
        Assert.Equal("手判", entry.Reason);

        // 就算把重问间隔设成 0，可信条目也不会被后台重问冲掉。
        Assert.Equal(ModelVerdictKind.Blocked, supervisor.Lookup("r", "禁令", page).Kind);

        await Task.Delay(100);

        Assert.Empty(handler.Asked);

        // 正文变了（视频站、直播间的正文一直在动）—— 按地址的那份也要接住。
        // 以前这里写死 60 秒，所以"可信定论"只生效一两分钟就被普通链重判回违规。
        var churned = page with { BodyText = "内容变了" };

        Assert.Equal(ModelVerdictKind.Blocked, supervisor.Lookup("r", "禁令", churned).Kind);

        var address = supervisor.CacheSnapshot().Single(e => e.ByAddress);
        Assert.True(address.Trusted);
        Assert.Equal(TimeSpan.FromHours(1), address.Lifetime);

        await Task.Delay(100);

        Assert.Empty(handler.Asked);
    }

    [Fact]
    public async Task 可信定论按页面身份生效_搜索参数怎么变都算同一页()
    {
        // 必应/知乎的搜索结果页每刷新一次参数都不一样，正文也在动。
        // 只按"内容指纹"或"同一个网址"记，一两分钟就对不上了 —— 所以按域名+路径+标题认页。
        var config = ChainConfig(("cheap", true));
        var handler = new PerModelHandler(new() { ["cheap"] = true });
        var supervisor = ChainSupervisor(config, handler);

        var first = new ContentSnapshot(
            "https://cn.bing.com/search?q=%E5%8D%A4%E9%B8%A1%E8%83%97&FORM=ABC",
            "卤鸡胗 - 搜索", "结果一", DateTimeOffset.Now);

        supervisor.Override("r", "禁令", first,
            new ModelCallResult(ModelCallOutcome.Answered, Violates: false, Reason: "做菜", StrictViolates: false),
            "trusted / model-x");

        // 参数换了、正文也换了：仍然算同一页
        var again = new ContentSnapshot(
            "https://cn.bing.com/search?q=%E5%8D%A4%E9%B8%A1%E8%83%97&FORM=XYZ&PC=U316",
            "卤鸡胗 - 搜索", "结果二", DateTimeOffset.Now);

        Assert.Equal(ModelVerdictKind.Allowed, supervisor.Lookup("r", "禁令", again).Kind);

        await Task.Delay(100);

        Assert.Empty(handler.Asked);

        // 换了个搜索词（标题变了）—— 不是同一页，回到"还没判过"
        var other = new ContentSnapshot("https://cn.bing.com/search?q=game", "游戏 - 搜索", "结果", DateTimeOffset.Now);

        Assert.Equal(ModelVerdictKind.Unknown, supervisor.Lookup("r", "禁令", other).Kind);
    }

    [Fact]
    public void 可信放行建议解析范围和拒绝模糊输入()
    {
        Assert.True(TrustedAllowSuggestion.TryParse(
            "{\"scope\":\"exact_url\",\"pattern\":\"https://example.com/a#x\",\"reason\":\"稳定页面\"}",
            out var exact));
        Assert.Equal(TrustedAllowScope.ExactUrl, exact.Scope);
        Assert.Equal("https://example.com/a", exact.Pattern);

        Assert.True(TrustedAllowSuggestion.TryParse(
            "{\"scope\":\"domain\",\"pattern\":\"example.com\",\"include_subdomains\":true,\"reason\":\"稳定服务\"}",
            out var domain));
        Assert.Equal(TrustedAllowScope.Domain, domain.Scope);
        Assert.True(domain.IncludeSubdomains);
        Assert.Equal("example.com", domain.Pattern);

        Assert.True(TrustedAllowSuggestion.TryParse(
            "{\"scope\":\"none\",\"pattern\":\"\",\"reason\":\"不确定\"}",
            out var none));
        Assert.Equal(TrustedAllowSuggestionOutcome.NoSuggestion, none.Outcome);

        Assert.False(TrustedAllowSuggestion.TryParse(
            "{\"scope\":\"domain\",\"pattern\":\"not a domain\"}", out _));

        Assert.True(TrustedAllowSuggestion.TryParse(
            "{\"scope\":\"exact_url\",\"pattern\":\"http://10.127.48.252:32603/dashboard\",\"reason\":\"内部服务\"}",
            out var intranet));
        Assert.Equal("http://10.127.48.252:32603/dashboard", intranet.Pattern);

        Assert.False(TrustedAllowSuggestion.TryParse(
            "{\"scope\":\"domain\",\"pattern\":\"http://10.127.48.252:32603/dashboard\"}",
            out _, out var invalidDomainReason));
        Assert.Contains("域名", invalidDomainReason);

        Assert.False(TrustedAllowSuggestion.TryParse("模型没有按 JSON 返回", out _, out var formatReason));
        Assert.Contains("JSON", formatReason);
    }

    [Fact]
    public async Task 缓存快照带上来源和理由_清空之后就没有了()
    {
        var config = ChainConfig(("cheap", true));
        var handler = new PerModelHandler(new() { ["cheap"] = true });
        var supervisor = ChainSupervisor(config, handler);

        supervisor.Request("r", "禁令", Snapshot());
        await WaitUntil(() => supervisor.Lookup("r", "禁令", Snapshot()).Kind == ModelVerdictKind.Blocked);

        var entries = supervisor.CacheSnapshot();
        Assert.NotEmpty(entries);

        var entry = entries.First(e => !e.ByAddress);

        Assert.True(entry.Blocked);
        Assert.Equal("r", entry.RuleId);
        Assert.Contains("cheap", entry.Source);
        Assert.Equal("标题", entry.Title);
        Assert.Equal("原因", entry.Reason);
        Assert.False(entry.Expired);
        Assert.True(entry.Hits >= 1);         // Lookup 那一次就算复用

        supervisor.RemoveCacheEntry(entry.Key, byAddress: false);
        Assert.DoesNotContain(supervisor.CacheSnapshot(), e => !e.ByAddress);

        supervisor.ClearCache();
        Assert.Empty(supervisor.CacheSnapshot());
    }

    [Fact]
    public async Task 可以手动清掉某一页的判定()
    {
        var (client, _) = ClientReturning(
            """{"choices":[{"message":{"content":"[true, \"分心\"]"}}]}""");

        var config = new AppConfig();
        config.Models.Add(new ModelProvider
        {
            Id = "m",
            Name = "m",
            Format = ApiFormat.OpenAi,
            Endpoint = "https://api.example.com/v1/chat/completions",
            Model = "some-model",
            ApiKey = "k",
        });
        config.ActiveModelId = "m";

        var supervisor = new ModelSupervisor(() => config, client);
        var page = new ContentSnapshot("https://bilibili.com/video/BV1", "以太网是什么", "内容", DateTimeOffset.Now);

        supervisor.Request("r", "禁令", page);
        await WaitForAnswer(supervisor);
        Assert.Equal(ModelVerdictKind.Blocked, supervisor.Lookup("r", "禁令", page).Kind);

        supervisor.Invalidate("r", "禁令", page);

        Assert.Equal(ModelVerdictKind.Unknown, supervisor.Lookup("r", "禁令", page).Kind);
    }

    /// <summary>等后台那次判定落地 —— 判定是发出去就不管的，所以要轮一下。</summary>
    private static async Task WaitForAnswer(ModelSupervisor supervisor)
    {
        for (var i = 0; i < 60 && supervisor.LastAnswered is null; i++)
            await Task.Delay(50);
    }

    [Fact]
    public void The_same_page_fingerprints_the_same_and_a_changed_one_does_not()
    {
        Assert.Equal(ContentFingerprint.Of(Snapshot()), ContentFingerprint.Of(Snapshot()));

        Assert.NotEqual(
            ContentFingerprint.Of(Snapshot()),
            ContentFingerprint.Of(Snapshot(body: "换了一段正文")));
    }

    // ------------------------------------------------------------------ 放宽判定

    private static AppConfig WithSupervision(string? activeId)
    {
        var config = new AppConfig();
        config.Models.Add(new ModelProvider
        {
            Id = "m1", Name = "m1", Endpoint = "https://x/v1/chat/completions", Model = "x",
        });

        config.ActiveModelId = activeId;
        return config;
    }

    [Fact]
    public void Turning_model_supervision_off_is_a_relaxation()
    {
        // 这是模型监督唯一能被绕开的地方：清空 ActiveModelId 等于关掉所有模型规则，
        // 而界面上一切照旧 —— 比改规则隐蔽得多，因为改规则至少在列表里看得见。
        Assert.Equal(ChangeDirection.Relaxing,
            ConfigRelaxation.Classify(WithSupervision("m1"), WithSupervision(null)));
    }

    [Fact]
    public void Turning_it_on_is_a_tightening()
    {
        Assert.Equal(ChangeDirection.Tightening,
            ConfigRelaxation.Classify(WithSupervision(null), WithSupervision("m1")));
    }

    [Fact]
    public void Switching_between_providers_is_not_a_relaxation()
    {
        // 换地址、换 key、换模型名都只是"用哪条管道"。把它也算成放宽，会让换一次 key
        // 都要去拿令牌 —— 而那件事既不削弱也不加强任何监督。
        var before = WithSupervision("m1");
        var after = WithSupervision("m1");
        after.Models[0].ApiKey = "另一个 key";
        after.Models[0].Endpoint = "https://y/v1/chat/completions";
        after.Models[0].Model = "另一个模型";

        Assert.Equal(ChangeDirection.Neutral, ConfigRelaxation.Classify(before, after));
    }

    // ------------------------------------------------------------------ 规则引擎那一支

    private sealed class FakeSupervisor : IModelSupervisor
    {
        private ModelVerdict _verdict;

        public FakeSupervisor(ModelVerdict verdict) => _verdict = verdict;

        public int Requests { get; private set; }
        public string? Asked { get; private set; }

        public ModelVerdict Lookup(string ruleId, string instruction, ContentSnapshot snapshot) => _verdict;

        public void Request(string ruleId, string instruction, ContentSnapshot snapshot)
        {
            Requests++;
            Asked = instruction;
        }

        public int VerdictsVersion { get; private set; }

        /// <summary>模拟"异步判定回来了"：换个结论，并把版本推进一格。</summary>
        public void Land(ModelVerdict verdict)
        {
            _verdict = verdict;
            VerdictsVersion++;
        }
    }

    private static Target TargetWithModelRule() => new()
    {
        Id = "t",
        DisplayName = "t",
        ProcessNames = { "msedge" },
        Rules =
        {
            new Rule
            {
                Id = "r",
                Name = "模型规则",
                PolicyId = "p",
                Enabled = true,
                Match = new MatchSpec
                {
                    Type = MatchKind.Model,
                    Patterns = { "禁止看与工作无关的短视频" },
                },
            },
        },
    };

    [Fact]
    public void A_blocked_verdict_blocks_and_carries_the_reason()
    {
        var engine = new RuleEngine([], new FakeSupervisor(new ModelVerdict(ModelVerdictKind.Blocked, "在摸鱼")));

        var verdict = engine.Evaluate(TargetWithModelRule(), Snapshot(), DateTimeOffset.Now);

        Assert.True(verdict.IsBlocked);

        // 原因要能传到提醒里去 —— 用户写的是"禁止看短视频"，模型回的是"在摸鱼"，
        // 后者才是当下这一页到底怎么回事。
        Assert.Contains("在摸鱼", verdict.Reason);
    }

    [Fact]
    public void An_unjudged_page_is_allowed_for_now_and_asked_about()
    {
        var supervisor = new FakeSupervisor(ModelVerdict.Unknown);
        var engine = new RuleEngine([], supervisor);

        var verdict = engine.Evaluate(TargetWithModelRule(), Snapshot(), DateTimeOffset.Now);

        // 先放行：等一次几秒的调用会把整个监控循环卡住，而那期间最小化、关窗全都停摆。
        Assert.False(verdict.IsBlocked);

        // 但要真的去问 —— 否则这条规则永远不会生效。
        Assert.Equal(1, supervisor.Requests);
        Assert.Equal("禁止看与工作无关的短视频", supervisor.Asked);
    }

    [Fact]
    public void An_allowed_verdict_asks_nothing()
    {
        var supervisor = new FakeSupervisor(ModelVerdict.Allowed);
        var engine = new RuleEngine([], supervisor);

        Assert.False(engine.Evaluate(TargetWithModelRule(), Snapshot(), DateTimeOffset.Now).IsBlocked);
        Assert.Equal(0, supervisor.Requests);
    }

    [Fact]
    public void Without_a_supervisor_a_model_rule_does_nothing_at_all()
    {
        // 没接监督的时候这条规则当它不存在 —— 而不是当成"命中"。
        // 当成命中的话，一个还没配好服务商的规则会立刻开始拦。
        var engine = new RuleEngine([]);

        Assert.False(engine.Evaluate(TargetWithModelRule(), Snapshot(), DateTimeOffset.Now).IsBlocked);
    }

    [Fact]
    public void Rules_still_run_in_priority_order_around_a_model_rule()
    {
        // 模型规则排在中间：比它高的关键词规则要先判，比它低的要能兜底。
        var target = TargetWithModelRule();
        target.Rules.Insert(0, new Rule
        {
            Id = "high",
            Name = "高优先",
            PolicyId = "p",
            Enabled = true,
            Priority = 100,
            // Fields 留空只查网址和标题，不查正文 —— 这里要的是正文，就得写出来。
            Match = new MatchSpec { Type = MatchKind.Keyword, Fields = { MatchField.Body }, Patterns = { "锁机" } },
        });

        var engine = new RuleEngine([], new FakeSupervisor(ModelVerdict.Unknown));

        Assert.True(engine.Evaluate(target, Snapshot(body: "正文含锁机"), DateTimeOffset.Now).IsBlocked);
        Assert.False(engine.Evaluate(target, Snapshot(body: "普通正文"), DateTimeOffset.Now).IsBlocked);
    }
}
