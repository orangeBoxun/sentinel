using System.Security.Cryptography;
using System.Text;
using Sentinel.Core.Models;

namespace Sentinel.Core.Model;

public enum ModelVerdictKind
{
    /// <summary>还没判过。</summary>
    Unknown,

    Allowed,
    Blocked,
}

public sealed record ModelVerdict(ModelVerdictKind Kind, string? Reason, string? Source = null)
{
    public static readonly ModelVerdict Unknown = new(ModelVerdictKind.Unknown, null);
    public static readonly ModelVerdict Allowed = new(ModelVerdictKind.Allowed, null);

    public bool IsBlocked => Kind == ModelVerdictKind.Blocked;
}

/// <summary>
/// 这条判定是从哪儿来的。<paramref name="How"/> 是一句给人看的话，<paramref name="Age"/> 是
/// "多久以前判的"（能算出来才有）。
/// </summary>
public sealed record VerdictProvenance(ModelVerdict Verdict, string How, TimeSpan? Age);

/// <summary>
/// 缓存里的一条，给「缓存」页看：这条判定是什么、谁判的、什么时候判的、被复用了多少次。
/// <paramref name="ByAddress"/> = 这是"同一个网址 60 秒内沿用"的那一份（和按内容指纹的是两份记录）。
/// </summary>
public sealed record ModelCacheEntry(
    string Key,
    bool ByAddress,
    string RuleId,
    string? Url,
    string? Title,
    string Source,
    bool Blocked,
    string? Reason,
    DateTimeOffset StoredAt,
    DateTimeOffset LastUsedAt,
    int Hits,
    bool Expired,
    bool Trusted = false,
    TimeSpan Lifetime = default);

/// <summary>规则引擎看模型判定的那一面。同步查，异步判。</summary>
public interface IModelSupervisor
{
    /// <summary>这条路规则 + 这份内容，判过没有。</summary>
    ModelVerdict Lookup(string ruleId, string instruction, ContentSnapshot snapshot);

    /// <summary>让它在后台判一次。同一份内容只会发起一次，失败后也有退避。</summary>
    void Request(string ruleId, string instruction, ContentSnapshot snapshot);

    /// <summary>
    /// 判定结果变过几次。
    ///
    /// <para>
    /// 监控循环靠它认出"异步判定回来了"。没有这个的话会有一个很隐蔽的错：
    /// 第一轮问引擎时判定还没回来，于是记下"放行"；从第二轮起内容没变，循环就直接用那条
    /// 缓存 —— **模型说违规的那句话永远没人去读**，只要页面内容不再变。
    /// </para>
    /// </summary>
    int VerdictsVersion { get; }
}

/// <summary>
/// 模型判定的调度：缓存、去重、退避、以及"要不要把用户叫起来"。
///
/// <para>
/// <b>为什么必须是异步的。</b>监控循环每个 tick 是同步的，而一次模型调用要几秒 —— 直接在循环里
/// 等，会把最小化、关窗这些动作一起卡住。所以这里发起之后立刻返回，判定结果下次 tick 才用得上。
/// 代价是第一次命中会晚几秒，换来的是循环永远不堵。
/// </para>
/// <para>
/// <b>为什么要有退避。</b>没网的时候每份内容都判不出来，而循环每秒跑好几次 —— 不退避就是
/// 每秒几次往一个连不上的地址发请求。失败之后等一会儿再试（同一份内容 30 秒内不重发）。
/// </para>
/// </summary>
public sealed class ModelSupervisor : IModelSupervisor
{
    /// <summary>判过的东西留多少份。按内容指纹存，页面一换就是一个新条目。</summary>
    private const int MaxEntries = 500;

    /// <summary>
    /// 同一个**地址**上的判定，这么久之内接着用，不再重新判。
    ///
    /// <para>
    /// 这一条是花钱的地方。内容指纹里含正文，而 Codex、豆包这类窗口的正文**一直在变**
    /// （流式输出、计时器、动画）—— 每变一次就是一个新指纹，于是每一轮都发一次请求，
    /// 一秒一变就是一分钟六十次。人盯着的那一个窗口尤其明显。
    /// </para>
    /// <para>
    /// 页面自己在动，不等于结论变了。所以：同一个地址上，上一次的判定在 60 秒内继续生效。
    /// 换了地址（翻页、点进新视频、新开的标签）算新问题，立刻判。
    /// </para>
    /// <para>
    /// 代价说清楚：在一个地址不变、内容乱跳的页面里（推荐流、聊天窗），最坏情况下有 60 秒
    /// 是按上一次的结论走的。按"帮自己别分心"这个用途，这个代价换掉的是"每分钟几十次请求"，
    /// 划算。想更跟手就把这个数调小，想更省就调大 —— 改这一个常量就行。
    /// </para>
    /// </summary>
    private static readonly TimeSpan VerdictLifetime = TimeSpan.FromSeconds(60);

    /// <summary>判不出来之后多久再试。它可能是临时的，也可能不是。</summary>
    private static readonly TimeSpan RetryAfterNoAnswer = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly Dictionary<string, CacheSlot> _verdicts = new();
    private readonly Dictionary<string, DateTimeOffset> _lastAttempt = new();
    private readonly Queue<string> _order = new();
    private readonly HashSet<string> _inFlight = new();

    /// <summary>
    /// 缓存里的一条。除了判定本身，还记着"谁判的、什么时候判的、被复用了多少次" ——
    /// 「缓存」那一页要能回答"这条是怎么来的"。
    /// </summary>
    private sealed record CacheSlot(
        ModelVerdict Verdict,
        string RuleId,
        string? Url,
        string? Title,
        string Source,
        DateTimeOffset StoredAt,
        DateTimeOffset LastUsedAt,
        int Hits,
        TimeSpan Lifetime,
        bool Trusted);

    /// <summary>
    /// 一条判定最多用这么久。模型对同一页的回答本来就会变，而内容指纹不变时缓存会一直命中 ——
    /// 一次偶然的"违规"能把这一页关到进程重启。过期了就重新问一次。
    /// </summary>
    private static readonly TimeSpan ContentVerdictLifetime = TimeSpan.FromMinutes(30);

    /// <summary>
    /// 「让可信模型定论」写进去的那条留多久。纠偏是人工动作、次数很少，留长一点才划算：
    /// 一小时后才会被普通判定重新盖掉。
    /// </summary>
    public static readonly TimeSpan TrustedVerdictLifetime = TimeSpan.FromHours(1);

    /// <summary>
    /// 缓存里"违规"的结论多久在后台重问一次。
    ///
    /// <para>
    /// 模型对同一页的回答会变。一次误判（或者改禁令之前留下的那条）如果一直沿用，
    /// 页面会被关到缓存过期为止 —— 用户看到的就是"模型明明说不违规，却还是被拦"。
    /// 违规结论照用（安全方向），但每隔这么久在后台重问一次；新结论回来就覆盖它。
    /// </para>
    /// </summary>
    private static readonly TimeSpan DefaultRevalidateAfter = TimeSpan.FromSeconds(60);

    /// <summary>这个实例的重问间隔（测试里会设成 0，好验证"会重问"这件事本身）。</summary>
    private readonly TimeSpan _revalidateAfter;

    /// <summary>每个键上一次"后台重问"是什么时候（别每次 tick 都问）。</summary>
    private readonly Dictionary<string, DateTimeOffset> _revalidateAt = new();

    /// <summary>按（规则 + 地址）记着最后一次判定，用来在上面的复用窗口里接着用。</summary>
    /// <summary>
    /// 可信模型定论的"页面身份"记录：域名 + 路径 + 标题（去掉查询参数）。
    ///
    /// <para>
    /// 为什么不能只靠网址：必应每次搜索结果页带的参数都不一样（FORM/PC/qs…），知乎搜索页
    /// 也会换；而正文又在动 —— 指纹和"同一个网址"这两条会同时失效，于是一两分钟后
    /// 可信定论就不作数了。域名+路径+标题能把"同一页"认出来，查询参数怎么变都不影响。
    /// </para>
    /// </summary>
    private readonly Dictionary<string, TrustedHold> _holds = new(StringComparer.Ordinal);

    private sealed record TrustedHold(
        ModelVerdict Verdict,
        string Source,
        DateTimeOffset At,
        TimeSpan Lifetime);

    private readonly Dictionary<string, CacheSlot> _byAddress = new();
    private readonly Queue<string> _addressOrder = new();

    private readonly ModelClient _client;

    /// <summary>每次判定现取一次配置 —— 用户在界面上换了服务商或者改了 key，下一次就该用新的。</summary>
    private readonly Func<AppConfig> _config;

    /// <summary>判断"这台机器现在有没有网" —— 用来把"你这边断了"和"服务商不给你用"分开。</summary>
    private readonly Connectivity _connectivity;

    /// <summary>用量统计。null = 不记（测试和某些宿主）。</summary>
    private readonly UsageStore? _usage;

    public ModelSupervisor(
        Func<AppConfig> config,
        ModelClient? client = null,
        Connectivity? connectivity = null,
        UsageStore? usage = null,
        TimeSpan? revalidateAfter = null)
    {
        _config = config;
        _client = client ?? new ModelClient();
        _connectivity = connectivity ?? new Connectivity();
        _usage = usage;
        _revalidateAfter = revalidateAfter ?? DefaultRevalidateAfter;
    }

    /// <summary>
    /// 需要用户去处理的问题（钥匙不对 / 欠费 / 超额）。null 表示当前没有。
    ///
    /// 拿不到判定的原因 —— 非 null 表示"模型监督现在等于不存在"。界面按它弹那条每 30 秒一次的
    /// 全屏提醒（见 <see cref="ModelAlertPacing"/>）；**拿到判定一次就清掉**。
    ///
    /// <para>
    /// 任何"拿不到判定"的失败都会设上它（限流、欠费、5xx、连不上、太慢、本地没起来）——
    /// 那些看起来是不同的事，后果是一样的：那几条模型规则现在一个人也没在管。
    /// </para>
    /// </summary>
    public string? BlockingIssue { get; private set; }

    /// <summary>
    /// 停摆是哪一类 —— 界面靠它决定"多勤地提醒"。见 <see cref="ModelTroubleKind"/>。
    /// </summary>
    public ModelTroubleKind BlockingKind { get; private set; }

    /// <summary>最近一次成功判定的时间。用来判断"通了没有"。</summary>
    public DateTimeOffset? LastAnswered { get; private set; }

    /// <summary>判定结果变过几次。监控循环靠它认出"异步判定回来了"，见接口上的说明。</summary>
    public int VerdictsVersion
    {
        get
        {
            lock (_gate)
                return _version;
        }
    }

    private int _version;

    /// <summary>链上还有没有能给出判定的模型。没有 = 停发新请求，等探测问活。</summary>
    private volatile bool _usable = true;

    public ModelVerdict Lookup(string ruleId, string instruction, ContentSnapshot snapshot)
    {
        var now = DateTimeOffset.Now;
        var signature = Signature(instruction);

        // 指纹在外面算：它要把整页文本过一遍哈希，放在锁里会挡住界面那侧读缓存。
        var key = Key(signature, ruleId, ContentFingerprint.Of(snapshot));

        lock (_gate)
        {
            // 可信模型定论过这一"页"（域名+路径+标题）—— 查询参数、正文怎么变都归它管。
            if (LiveHold(ruleId, instruction, snapshot, now) is { } hold)
                return hold.Verdict;

            // 一模一样的这份内容判过 —— 直接用，这种情况最常见（页面没变）。

            if (_verdicts.TryGetValue(key, out var known) && now - known.StoredAt <= known.Lifetime)
            {
                // 记下"被复用了一次"：缓存页上按最近使用排序，也是判断有没有在起作用。
                _verdicts[key] = known with { LastUsedAt = now, Hits = known.Hits + 1 };

                // 违规结论先照用（安全），但每隔 _revalidateAfter 在后台重问一次：
                // 一次误判不该把这一页锁到缓存过期。
                // 可信模型定论过的那条不重问 —— 它就是要盖掉普通模型的误杀。
                if (known.Verdict.IsBlocked && !known.Trusted && now - known.StoredAt >= _revalidateAfter)
                    ScheduleRevalidate(signature, key, ruleId, instruction, snapshot, now);

                return known.Verdict;
            }

            // 这份内容没判过，但**同一个地址**刚判过：正文在动而已，接着用上一次的结论。
            if (RecentForAddress(signature, ruleId, snapshot.Url, now) is { } recent)
            {
                if (recent.IsBlocked)
                {
                    var addressKey = AddressKey(signature, ruleId, snapshot.Url!);

                    var slot = _byAddress.TryGetValue(addressKey, out var found) ? found : null;
                    var storedAt = slot?.StoredAt ?? now;

                    if (slot is not { Trusted: true } && now - storedAt >= _revalidateAfter)
                        ScheduleRevalidate(signature, key, ruleId, instruction, snapshot, now);
                }

                return recent;
            }

            return ModelVerdict.Unknown;
        }
    }

    /// <summary>
    /// 这条判定是从哪儿来的 —— 给「诊断」页用的。
    ///
    /// <para>
    /// 监控是<b>异步</b>判的，而且会缓存：同一份内容不重问，<b>同一个地址 60 秒内也沿用上一次的
    /// 结论</b>（正文在动而已）。于是诊断里会出现"模型这次说不违规、监控手上却是违规" ——
    /// 那不是链断了，是两件事凑在一起：模型对同一个问题的两次回答可以不一样，而监控手上那条是
    /// 另一个时刻留下的。说不清这一点，人只会觉得这套东西在乱判。
    /// </para>
    /// </summary>
    /// <summary>
    /// 把这一页的旧判定扔掉，下一轮监控重新问一次。
    ///
    /// <para>
    /// 模型对同一道题的回答会变，而只要内容指纹没变，缓存就会一直沿用第一次那个答案 ——
    /// 一个偶然的"违规"能把这一页关到进程重启。人工说"这页明明不违规"时，需要一条
    /// 立刻生效的出路，而不是等它自己变。
    /// </para>
    /// </summary>
    public void Invalidate(string ruleId, string instruction, ContentSnapshot snapshot)
    {
        var signature = Signature(instruction);
        var key = Key(signature, ruleId, ContentFingerprint.Of(snapshot));

        lock (_gate)
        {
            _verdicts.Remove(key);
            _lastAttempt.Remove(key);
            _inFlight.Remove(key);

            if (!string.IsNullOrEmpty(snapshot.Url))
                _byAddress.Remove(AddressKey(signature, ruleId, snapshot.Url));

            _version++;
        }
    }

    /// <summary>
    /// 可信模型定论：把它的结论直接写进缓存，并按"可信"的寿命留着（一小时）。
    ///
    /// <para>
    /// 这是人工纠偏的出口 —— 便宜模型误杀时，拿一个更聪明的模型重新判一次，结果盖掉原来的；
    /// 而且不会在 60 秒后被后台"重问"冲掉（<see cref="Lookup"/> 里跳过可信条目）。
    /// </para>
    /// </summary>
    public ModelVerdict Override(
        string ruleId, string instruction, ContentSnapshot snapshot, ModelCallResult result, string source)
    {
        var verdict = result.Violates
            ? new ModelVerdict(ModelVerdictKind.Blocked, result.Reason, source)
            : new ModelVerdict(ModelVerdictKind.Allowed, null, source);

        var signature = Signature(instruction);
        var key = Key(signature, ruleId, ContentFingerprint.Of(snapshot));
        var now = DateTimeOffset.Now;

        lock (_gate)
        {
            if (!_verdicts.ContainsKey(key))
                _order.Enqueue(key);

            _verdicts[key] = new CacheSlot(verdict, ruleId, snapshot.Url, snapshot.Title, source,
                now, now, 0, TrustedVerdictLifetime, true);

            var hold = HoldKey(ruleId, instruction, snapshot);

            if (hold is not null)
                _holds[hold] = new TrustedHold(verdict, source, now, TrustedVerdictLifetime);

            _revalidateAt.Remove(key);
            _version++;

            if (string.IsNullOrEmpty(snapshot.Url))
                return verdict;

            var addressKey = AddressKey(signature, ruleId, snapshot.Url);

            if (!_byAddress.ContainsKey(addressKey))
                _addressOrder.Enqueue(addressKey);

            // 按地址的那份也活一小时 —— 正文一直在变的页面（视频站、直播间）靠它接住；
            // 只给 60 秒的话，指纹一变、地址也过期，一分钟后就又落回普通判定手里了。
            _byAddress[addressKey] = new CacheSlot(verdict, ruleId, snapshot.Url, snapshot.Title, source,
                now, now, 0, TrustedVerdictLifetime, true);
        }

        return verdict;
    }

    /// <summary>缓存里现在有什么 —— 按最近使用排序（最近用过的排最上面）。</summary>
    public IReadOnlyList<ModelCacheEntry> CacheSnapshot()
    {
        var now = DateTimeOffset.Now;

        lock (_gate)
        {
            var list = new List<ModelCacheEntry>(_verdicts.Count + _byAddress.Count);

            foreach (var (key, slot) in _verdicts)
            {
                list.Add(new ModelCacheEntry(key, false, slot.RuleId, slot.Url, slot.Title, slot.Source,
                    slot.Verdict.IsBlocked, slot.Verdict.Reason,
                    slot.StoredAt, slot.LastUsedAt, slot.Hits,
                    now - slot.StoredAt > slot.Lifetime,
                    slot.Trusted, slot.Lifetime));
            }

            foreach (var (key, slot) in _byAddress)
            {
                list.Add(new ModelCacheEntry(key, true, slot.RuleId, slot.Url, slot.Title, slot.Source,
                    slot.Verdict.IsBlocked, slot.Verdict.Reason,
                    slot.StoredAt, slot.LastUsedAt, slot.Hits,
                    now - slot.StoredAt > slot.Lifetime,
                    slot.Trusted, slot.Lifetime));
            }

            return list.OrderByDescending(e => e.LastUsedAt).ToList();
        }
    }

    /// <summary>清掉一条（按内容的那份，或按地址的那份）。</summary>
    public void RemoveCacheEntry(string key, bool byAddress)
    {
        lock (_gate)
        {
            // 删掉的如果是一条"可信定论"，按身份记的那份也要一起清 ——
            // 否则"清掉这一条"之后，它还替这一页兜着。
            var wasTrusted = byAddress
                ? _byAddress.TryGetValue(key, out var slot) && slot.Trusted
                : _verdicts.TryGetValue(key, out slot) && slot.Trusted;

            if (byAddress)
                _byAddress.Remove(key);
            else
                _verdicts.Remove(key);

            if (wasTrusted)
                _holds.Clear();

            _version++;
        }
    }

    /// <summary>清空全部缓存 —— 下一轮监控会拿现在的禁令把所有页面重新问一遍。</summary>
    public void ClearCache()
    {
        lock (_gate)
        {
            _verdicts.Clear();
            _byAddress.Clear();
            _holds.Clear();
            _lastAttempt.Clear();
            _revalidateAt.Clear();
            _order.Clear();
            _addressOrder.Clear();

            _version++;
        }
    }

    public VerdictProvenance Explain(string ruleId, string instruction, ContentSnapshot snapshot)
    {
        var now = DateTimeOffset.Now;
        var signature = Signature(instruction);

        var key = Key(signature, ruleId, ContentFingerprint.Of(snapshot));

        lock (_gate)
        {
            if (LiveHold(ruleId, instruction, snapshot, now) is { } hold)
            {
                return new VerdictProvenance(
                    hold.Verdict, "可信模型按「页面身份」（域名+路径+标题）定论过，查询参数和正文变了也归它管",
                    now - hold.At);
            }

            if (_verdicts.TryGetValue(key, out var known))
            {
                var age = now - known.StoredAt;

                return age <= known.Lifetime
                    ? new VerdictProvenance(known.Verdict, "这份内容判过，直接沿用（没有再问一次）", age)
                    : new VerdictProvenance(ModelVerdict.Unknown,
                        $"上一份判定是 {age.TotalMinutes:0} 分钟前的，已经过期 —— 下一轮会重新问", age);
            }

            var url = snapshot.Url;

            if (!string.IsNullOrEmpty(url)
                && _byAddress.TryGetValue(AddressKey(signature, ruleId, url), out var recent)
                && now - recent.StoredAt <= recent.Lifetime)
            {
                return new VerdictProvenance(
                    recent.Verdict,
                    "同一个地址上一次的结论还没过期，沿用了它 —— **内容可能已经变了**",
                    now - recent.StoredAt);
            }

            return new VerdictProvenance(ModelVerdict.Unknown, "还没判过（下一轮会问）", null);
        }
    }

    /// <summary>
    /// 在后台拿**现在这一份内容**重问一次链。调用方已经持有 <c>_gate</c>。
    /// 同一个键一分钟最多问一次；已经有一发在路上的也不再问。
    /// </summary>
    private void ScheduleRevalidate(
        string signature, string key, string ruleId, string instruction,
        ContentSnapshot snapshot, DateTimeOffset now)
    {
        // 模型已经停了（限流/欠费/连不上）就别再发 —— 那只会把失败又走一遍。
        if (!_usable || _inFlight.Contains(key))
            return;

        if (_revalidateAt.TryGetValue(key, out var last) && now - last < _revalidateAfter)
            return;

        _revalidateAt[key] = now;
        _inFlight.Add(key);

        _ = Task.Run(() => JudgeAsync(signature, key, ruleId, instruction, snapshot));
    }

    /// <summary>同一个地址上、还没过期的那个判定。</summary>
    private ModelVerdict? RecentForAddress(string signature, string ruleId, string? url, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(url))
            return null;

        var addressKey = AddressKey(signature, ruleId, url);

        if (!_byAddress.TryGetValue(addressKey, out var recent))
            return null;

        // 用这条自己的寿命：普通判定 60 秒，可信模型定论的 1 小时。
        // 以前写死 60 秒 —— 可信定论只活了一分钟，正文一变就被普通链重判回违规。
        if (now - recent.StoredAt > recent.Lifetime)
            return null;

        _byAddress[addressKey] = recent with { LastUsedAt = now, Hits = recent.Hits + 1 };

        return recent.Verdict;
    }

    /// <summary>
    /// 现在到底通不通 —— **真去问一次**，问通了就把停摆状态清掉。
    ///
    /// <para>
    /// 为什么要这个：停摆状态原来**只在拿到一次判定时才清**，而判定只在有人打开命中规则的页面
    /// 时才发起。于是"昨天模型没起来"留下的那条状态会一直挂着 —— 提醒器一直响，而它早就好了。
    /// 状态必须跟随事实，不能等下一次有人踩到页面才更新。
    /// </para>
    /// <para>
    /// 只在**已经处于停摆**时才发请求（见开头那句 return）：正常运行时它一次都不发，不花钱。
    /// </para>
    /// <para>
    /// <b>它不便宜。</b>它发的是一次和真实判定同样大小的请求（真实禁令 + 满额正文），慢模型上
    /// 要跑一分钟才超时 —— 所以"多久探一次"是件要拿捏的事，在
    /// <see cref="ModelAlertPacing.SlowProbeEvery"/> 那边定的。
    /// </para>
    /// <para>
    /// <b>只有真拿到判定才算"好了"</b>（见下面那个 if）。这一条踩过：原来凡是<b>分类不出毛病</b>
    /// 的结果都算好了，于是服务端 5xx、或者模型回的格式看不懂（<c>NoAnswer</c>）也被读成"通了"，
    /// 状态一清、提醒全停 —— 而那两次探测什么也没证明。提醒只能因为<b>监督真的在跑</b>而停，
    /// 不能因为一次没学到东西的探测而停。
    /// </para>
    /// </summary>
    public async Task<bool> ProbeAsync()
    {
        if (BlockingIssue is null && BlockingKind == ModelTroubleKind.None)
            return true;   // 本来就没停摆，不用探

        if (Chain().Count == 0)
            return false;

        // 网断着就不去问了 —— 现在去问只会挂满一分钟，而它必然失败。
        if (BlockingKind == ModelTroubleKind.Offline
            && !await _connectivity.IsStableAsync().ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            // 探的是**那些标了"稳定"的**：它们是"每页必判"的保证，只要有一个还答不上来，
            // 提醒就不该停。没标"稳定"的不探 —— 它们本来就只是尽力而为，且探一次就是真花钱。
            var chain = Chain();
            var stable = chain.Where(p => p.Stable).ToList();
            var toProbe = stable.Count > 0 ? stable : chain;

            ModelProvider? failedAt = null;
            ModelCallResult? failure = null;

            foreach (var provider in toProbe)
            {
                if (string.IsNullOrWhiteSpace(provider.Endpoint) || string.IsNullOrWhiteSpace(provider.Model))
                {
                    failedAt ??= provider;
                    failure ??= new ModelCallResult(ModelCallOutcome.NeedsAttention,
                        Message: "这个服务商还没填地址和模型。");
                    continue;
                }

                try
                {
                    var result = await _client
                        .JudgeAsync(provider, ProbeInstruction(), ProbeSnapshot(), CancellationToken.None)
                        .ConfigureAwait(false);

                    _usage?.Record(provider.Id, provider.Model, result.PromptTokens, result.CompletionTokens,
                        result.Outcome == ModelCallOutcome.Answered);

                    if (result.Outcome == ModelCallOutcome.Answered)
                        continue;

                    failedAt ??= provider;
                    failure ??= result;
                }
                catch
                {
                    // 抛异常 = 这次没问到，按"还不通"算。
                    failedAt ??= provider;
                }
            }

            // 没拿到判定：不能算好了。**只有真拿到判定才算好了** —— 服务端 5xx、回来的东西
            // 看不懂、连不上，都只说明"这次没学到东西"，把它们读成"通了"就等于提醒因为一次
            // 没有信息的探测停了，而真实判定照样在失败。
            if (failure is not null)
            {
                var online = await OnlineIfItMattersAsync(failure.Outcome, failedAt?.Endpoint)
                    .ConfigureAwait(false);

                var trouble = ModelTrouble.Classify(failure.Outcome, failedAt?.Endpoint, online);

                lock (_gate)
                {
                    BlockingKind = trouble;
                    BlockingIssue = trouble == ModelTroubleKind.Offline
                        ? OfflineIssue
                        : failedAt is null
                            ? failure.Message ?? "模型监督现在拿不到判定。"
                            : $"「{failedAt.Name}」{failure.Message}";
                }

                return false;   // 接着（该吵的时候）提醒
            }

            lock (_gate)
            {
                BlockingKind = ModelTroubleKind.None;
                BlockingIssue = null;
                LastAnswered = DateTimeOffset.Now;
            }

            _usable = true;
            return true;
        }
        catch
        {
            return false;   // 探测本身炸了：当作"还不通"，不动状态
        }
    }

    /// <summary>
    /// 探测要问的<b>就是真实判定会问的那句话</b> —— 当前启用的那条模型规则写给自己看的禁令。
    ///
    /// <para>
    /// 这一条是"探测算不算数"的关键，而且踩过一次：原来探测问的是"这是一次连通性探测。照常回答即可。"
    /// —— 一句话，模型没什么可想。于是一个**网页要两分钟**的慢模型，探测却答得上来，探测就说
    /// "通了"，停摆状态被清掉、提醒全停 —— 而真实判定照样次次超时。用户看到的是"提醒一阵一阵的，
    /// 远远没有 30 秒一次"，根因在这里：<b>探测量的是另一个问题，比真实判定便宜得多</b>。
    /// </para>
    /// <para>
    /// 禁令之所以是主要的成本项：它是人写给自己的规矩，可能很长、很绕，思考型模型在它上面花的
    /// 推理时间远多于在一句"照常回答即可"上。所以探测必须带上它，否则测出来的快慢不作数。
    /// </para>
    /// </summary>
    private string ProbeInstruction()
    {
        foreach (var rule in _config().Targets.SelectMany(t => t.Rules))
        {
            // 和 RuleEngine 里发出去的那句是同一个来源：规则的 Patterns 就是"要禁止自己看什么"。
            if (rule.Enabled && rule.Match.Type == MatchKind.Model && rule.Match.Patterns.Count > 0)
                return string.Join("\n", rule.Match.Patterns);
        }

        // 一条模型规则都没有（比如界面上单独点"测试连接"）时，用一句普通的禁令顶上。
        return "禁止浏览与工作无关的娱乐内容。";
    }

    /// <summary>
    /// 探测用的一份内容 —— **和真实页面一样大，而且不是一句话重复 300 遍**。
    ///
    /// <para>
    /// 大小要对上：探测如果只发一句"在吗"，慢模型也会秒回，于是刚记下的"太慢"立刻被自己抹掉，
    /// 提醒一阵一阵的，人根本不知道该干什么。所以正文填到客户端真正会发出去的那个上限
    /// （<see cref="ModelClient.MaxContentChars"/>），这样"探测答得上来"就意味着"真实判定也答得上来"。
    /// </para>
    /// <para>
    /// 内容要换着写：一页重复的同一句话是最好压缩的输入，测出来的耗时比真实页面乐观。这里是一段
    /// 平平常常、说不上违规的页面文字（探测只看耗时不看结论），量出来的就是一个<b>普通</b>页面的代价
    /// —— 比最重的那一页乐观一点，这个代价认了：探测本身也会变成每两分钟一次的负担。
    /// </para>
    /// </summary>
    private static ContentSnapshot ProbeSnapshot()
    {
        var body = new StringBuilder();

        for (var i = 0; body.Length < ModelClient.MaxContentChars; i++)
            body.Append(ProbeLines[i % ProbeLines.Length]).Append(' ');

        return new ContentSnapshot("(探测)", "(探测)", body.ToString(), DateTimeOffset.Now);
    }

    /// <summary>探测正文用的句子。多写几句、错着用，别让整段变成"同一句话重复 N 遍"。</summary>
    private static readonly string[] ProbeLines =
    {
        "周五的例会挪到了下午三点，会议室换到二层东侧那间。",
        "服务器昨晚重启过一次，日志里留下七条告警，都是磁盘写入变慢。",
        "新的版本号是 3.14，升级文档里提到两个不兼容的改动。",
        "这张表统计了上个月的访问量，排在第一的仍然是文档首页。",
        "请把这段配置复制到另一台机器上，注意路径里的反斜杠要转义。",
        "有人反馈说搜索框在输入法打开的时候会丢字，暂时没能复现。",
        "索引重建之后，这条查询从两秒降到了三十毫秒，效果比预想的好。",
        "会议记录里还有三条待办没有分配负责人，明天再问一次。",
        "这段代码把同一个列表复制了三遍，改成一次遍历就够，但先别动它。",
        "天气预报说晚上有雨，记得把阳台上的东西收进来。",
        "缓存命中率这周掉到了七成，原因是有一批请求每次都带着随机参数。",
        "把这个文件另存一份，改完之后再和原来的对比一次。",
    };

    public void Request(string ruleId, string instruction, ContentSnapshot snapshot)
    {
        // **已经知道它坏了（没起来、被限流、或者慢到拿不到判定）就不再发新的判定请求。**
        //
        // 对着一个慢模型，每页都发一次等于让这台机器一直满负荷转，而判定要一分钟以上才回来、
        // 回来也早没用了。对着一个限流的服务商，每页都发一次只会让限流更久。
        // 这时候该做的是反复提醒人去换模型，不是接着烧机器。
        // 恢复靠探测（见 ProbeAsync）：它每 30 秒到 2 分钟真问一次"现在通不通、够不够快"。
        // 一个都判不了才停发（别再烧机器）；只要链上还有一个能答，就接着判 ——
        // 某个稳定供应商挂了会另行走提醒，不该让整个监督一起停摆。
        if (!_usable)
            return;

        var fingerprint = ContentFingerprint.Of(snapshot);
        var signature = Signature(instruction);
        var key = Key(signature, ruleId, fingerprint);
        var now = DateTimeOffset.Now;

        lock (_gate)
        {
            // 有可信定论在管这一页（域名+路径+标题）—— 不用再问链。
            if (LiveHold(ruleId, instruction, snapshot, now) is not null)
                return;

            if (_verdicts.ContainsKey(key) || _inFlight.Contains(key))
                return;

            // 同一个地址上刚判过 —— 正文在动而已。引擎那边通常不会走到这里（查得到就不会问），
            // 这一道是给"查和问之间刚好判完"那种时序留的。
            if (RecentForAddress(signature, ruleId, snapshot.Url, now) is not null)
                return;

            if (_lastAttempt.TryGetValue(key, out var last) && now - last < RetryAfterNoAnswer)
            {
                // 同一份内容刚刚判过又没拿到结果：等一会儿再试。走到这里说明当前没在停摆
                // （上面那道 return 拦掉了停摆的情况），所以这只是防止同一页被反复重发。
                return;
            }

            _lastAttempt[key] = now;
            _inFlight.Add(key);
        }

        _ = Task.Run(() => JudgeAsync(signature, key, ruleId, instruction, snapshot));
    }

    private async Task JudgeAsync(string signature, string key, string ruleId, string instruction, ContentSnapshot snapshot)
    {
        try
        {
            // 现取：用户在界面上改完服务商，下一次判定就该用改完的那条链。
            var chain = Chain();

            if (chain.Count == 0)
            {
                // 没启用任何服务商 —— 模型监督等于关着。规则引擎会因为查不到判定而放行，
                // 这正是"关掉监督"该有的样子。
                return;
            }

            // 没网就别发这一次了：它要么立刻失败、要么挂满 60 秒，两种都白等，后果一样。
            // 这条判断自己有 30 秒缓存，所以不是每个页面都探一次。
            // （链上有本机/内网的服务就不看公网通不通 —— 那一个不需要公网。）
            var needsInternet = chain.Any(p => !ModelTrouble.IsLocal(p.Endpoint));

            if (needsInternet && !await _connectivity.IsStableAsync().ConfigureAwait(false))
            {
                BlockingKind = ModelTroubleKind.Offline;
                BlockingIssue = OfflineIssue;
                return;
            }

            var run = await RunChainAsync(instruction, snapshot).ConfigureAwait(false);

            if (run.Answer is { Outcome: ModelCallOutcome.Answered } answer)
            {
                // 有人判出来了：判定照存，请求也接着发（链上还有活的模型）。
                _usable = true;

                var source = run.AnsweredBy is { } answeredBy
                    ? $"{answeredBy.Name} / {answeredBy.Model}"
                    : "";

                Store(signature, key, ruleId, snapshot.Url, snapshot.Title, source, answer.Violates
                    ? new ModelVerdict(ModelVerdictKind.Blocked, answer.Reason, source)
                    : new ModelVerdict(ModelVerdictKind.Allowed, null, source));

                // 存完再报"判过了"：外面（自检、测试）拿这个时刻当"判定已经可用"的凭据，
                // 先报再存会有一个瞬间查不到。
                LastAnswered = DateTimeOffset.Now;
            }
            else
            {
                // 整条链都没给出判定：停发新请求（别再烧机器），等探测把它们问活。
                _usable = false;
            }

            // **告警只认"稳定"的那几个**：没标的挂了就跳过（免费额度被抢光是常事，
            // 为它一直弹全屏只会把人吵到关掉提醒）；**整条链都没答上来**也算停摆。
            var (failedAt, failure) = run.StableFailure is not null
                ? (run.StableFailedAt, run.StableFailure)
                : run.Answer is null
                    ? (run.FailedAt, run.Failure)
                    : (null, null);

            if (failure is null)
            {
                if (run.Answer is not null)
                {
                    BlockingIssue = null;
                    BlockingKind = ModelTroubleKind.None;
                }

                return;
            }

            // 分类只决定提醒里那句话怎么说（见 ModelTrouble），节奏是同一个
            // （见 ModelAlertPacing）。**整台机器没网**的时候不该吵（网站自己也打不开），
            // 所以要先问一句"现在有网吗"（见 Connectivity）。
            var online = await OnlineIfItMattersAsync(failure.Outcome, failedAt?.Endpoint)
                .ConfigureAwait(false);

            BlockingKind = ModelTrouble.Classify(failure.Outcome, failedAt?.Endpoint, online);
            BlockingIssue = BlockingKind == ModelTroubleKind.Offline
                ? OfflineIssue
                : failedAt is null
                    ? failure.Message ?? "模型监督现在拿不到判定。"
                    : $"「{failedAt.Name}」{failure.Message}";
        }
        catch
        {
            // 判定线程里的异常绝不能冒出去 —— 它会把进程带走，而这只是一种"这次没算"。
        }
        finally
        {
            lock (_gate)
                _inFlight.Remove(key);
        }
    }

    /// <summary>
    /// 网断着的时候那句说明。它<b>不会</b>被弹成全屏（见 <see cref="ModelAlertPacing"/>）——
    /// 只出现在「大语言模型」页的状态行里，让人知道监督为什么不动。
    /// </summary>
    private const string OfflineIssue = "网络看起来是断的 —— 模型判定发不出去。等网回来之后会自动恢复。";

    /// <summary>
    /// 这次失败，该算"你这边网络的事"还是"服务商的事"。
    ///
    /// <para>
    /// <b>时间尺度要对上。</b>最初这里只问"能不能建一条 TCP 连接"，结果网一抖，模型请求照样挂满
    /// 60 秒，而那个检查说"有网"，于是被判成"模型太慢"、继续弹全屏 —— 用户看到的就是又开始了。
    /// 现在的标准是：连续三趟 HTTPS 请求都完成，**并且**那个服务商自己的地址也能换回响应。
    /// 后者是关键：路通、但换不回服务商的响应，才说明慢的是它的推理。
    /// </para>
    /// </summary>
    private async Task<bool> OnlineIfItMattersAsync(ModelCallOutcome outcome, string? endpoint)
    {
        if (outcome == ModelCallOutcome.Timeout)
        {
            return await _connectivity.IsStableAsync().ConfigureAwait(false)
                && await _connectivity.IsReachableAsync(endpoint ?? "").ConfigureAwait(false);
        }

        if (outcome == ModelCallOutcome.Unreachable && !ModelTrouble.IsLocal(endpoint))
            return await _connectivity.IsStableAsync().ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// 按顺序排好的判断链。空 = 模型监督关着（不是"回退到第一个"）。
    /// </summary>
    private IReadOnlyList<ModelProvider> Chain()
    {
        var config = _config();
        var providers = new List<ModelProvider>();

        if (config.ModelChain is { Count: > 0 })
        {
            // 链里指向不存在的服务商会被跳过 —— 删掉一个服务商不该让整条链失效。
            foreach (var id in config.ModelChain)
            {
                if (config.Models.FirstOrDefault(m => m.Id == id) is { } provider)
                    providers.Add(provider);
            }

            return providers;
        }

        // 老配置（没有链）：就是一个模型。
        if (!string.IsNullOrWhiteSpace(config.ActiveModelId)
            && config.Models.FirstOrDefault(m => m.Id == config.ActiveModelId) is { } single)
        {
            providers.Add(single);
        }

        return providers;
    }

    /// <summary>
    /// 链的"身份"：换了模型、地址、顺序都会变，它参与缓存键。
    ///
    /// <para>
    /// 没有这一层会出现一个很难查的现象：一个页面被小模型判过"不违规"之后，那份结论会一直
    /// 缓存着 —— 你换成更准的模型也没用，因为根本不会再去问，除非页面内容自己变了
    /// （刷新一次）。而"换模型"本来就该让旧结论作废。
    /// </para>
    /// </summary>
    private string ChainSignature() =>
        string.Join(">", Chain().Select(p => $"{p.Id}:{p.Model}:{p.Endpoint}"));

    /// <summary>
    /// 缓存的身份 = 判断链 + **这条禁令的文字**。
    ///
    /// <para>
    /// 少了后半截会出现一个很坑的现象：你改了禁令（比如把某类页面明确划进来），模型按新禁令
    /// 会判"违规"，可监控还在用改之前缓存的那份"不违规"（或者反过来，一直关着一个新页面），
    /// 而且**不会再去问一次** —— 因为内容没变、链没变，缓存键就一模一样。
    /// 改了禁令，旧判定必须作废。
    /// </para>
    /// </summary>
    private string Signature(string instruction) =>
        ChainSignature() + "#" + RuleSignature(instruction);

    private static string RuleSignature(string instruction) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(instruction)), 0, 6);

    /// <summary>
    /// 这一页的"身份"：域名 + 路径 + 标题。查询参数一律丢掉 —— 必应/知乎的搜索页每刷新一次
    /// 参数都不一样，把它算进身份等于每次都是新页面。
    /// 什么都没读到时返回 null（不能把"空页面"都当成同一页）。
    /// </summary>
    private static string? HoldKey(string ruleId, string instruction, ContentSnapshot snapshot)
    {
        var host = "";
        var path = "";

        if (Uri.TryCreate(snapshot.Url, UriKind.Absolute, out var uri))
        {
            host = uri.Host.ToLowerInvariant();
            path = uri.AbsolutePath;
        }

        var title = string.Join(' ', (snapshot.Title ?? "").Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();

        if (host.Length == 0 && path.Length == 0 && title.Length == 0)
            return null;

        return ruleId + "" + RuleSignature(instruction) + "" + host + path + "" + title;
    }

    private TrustedHold? LiveHold(string ruleId, string instruction, ContentSnapshot snapshot, DateTimeOffset now)
    {
        var key = HoldKey(ruleId, instruction, snapshot);

        if (key is null || !_holds.TryGetValue(key, out var hold))
            return null;

        return now - hold.At <= hold.Lifetime ? hold : null;
    }

    /// <summary>
    /// 诊断用：**按判断链逐个真问一次**，和监控走同一条路（含"任一说违规就停"）。
    ///
    /// <para>
    /// 自检必须问监控会问的那条链 —— 只问第一个模型的话，链上第二个（往往才是判得准的那个）
    /// 永远看不到，人就会以为"我明明配了两个，怎么只问了一个"。
    /// </para>
    /// </summary>
    public Task<IReadOnlyList<(ModelProvider Provider, ModelCallResult Result)>> DiagnoseAsync(
        string instruction, ContentSnapshot snapshot, CancellationToken token) =>
        DiagnoseAsync(instruction, snapshot, onlyProviderId: null, token);

    /// <param name="onlyProviderId">
    /// 只问这一个服务商（自检里选"单独测某个供应商"）。null = 按整条判断链问。
    /// 它**不必在链里** —— 想看看某个还没入链的模型会怎么判，正是这个参数的用途。
    /// </param>
    public async Task<IReadOnlyList<(ModelProvider Provider, ModelCallResult Result)>> DiagnoseAsync(
        string instruction, ContentSnapshot snapshot, string? onlyProviderId, CancellationToken token)
    {
        var asked = new List<(ModelProvider, ModelCallResult)>();

        var providers = onlyProviderId is null
            ? Chain()
            : _config().Models.Where(m => m.Id == onlyProviderId).ToList();

        foreach (var provider in providers)
        {
            ModelCallResult result;

            try
            {
                result = await _client.JudgeAsync(provider, instruction, snapshot, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result = new ModelCallResult(ModelCallOutcome.NoAnswer, Message: $"抛异常：{ex.Message}");
            }

            _usage?.Record(provider.Id, provider.Model, result.PromptTokens, result.CompletionTokens,
                result.Outcome == ModelCallOutcome.Answered);

            asked.Add((provider, result));

            // 和监控一样：正常判断与从严判断一致就算定论，后面的不再花钱。
            if (result.Outcome == ModelCallOutcome.Answered
                && result.StrictViolates is { } strict
                && strict == result.Violates)
            {
                break;
            }
        }

        return asked;
    }

    /// <summary>
    /// 跑一遍链的结果。失败分两种：**稳定供应商**失败（要吵）和其他失败（跳过就好）。
    /// </summary>
    private sealed record ChainRun(
        ModelCallResult? Answer,
        ModelProvider? AnsweredBy,
        ModelProvider? FailedAt,
        ModelCallResult? Failure,
        ModelProvider? StableFailedAt,
        ModelCallResult? StableFailure);

    /// <summary>
    /// 按链一路问下去，**任一模型说违规就停在那里**；说不违规就交给下一个；
    /// 全都说不违规才算放行。全都答不上来才算失败（带第一个失败的原因）。
    /// </summary>
    private async Task<ChainRun> RunChainAsync(string instruction, ContentSnapshot snapshot)
    {
        var answered = 0;
        ModelCallResult? answer = null;
        ModelProvider? answeredBy = null;
        ModelProvider? failedAt = null;
        ModelCallResult? failure = null;
        ModelProvider? stableFailedAt = null;
        ModelCallResult? stableFailure = null;

        foreach (var provider in Chain())
        {
            if (string.IsNullOrWhiteSpace(provider.Endpoint) || string.IsNullOrWhiteSpace(provider.Model))
            {
                failedAt ??= provider;
                failure ??= new ModelCallResult(ModelCallOutcome.NeedsAttention,
                    Message: "这个服务商还没填地址和模型。");
                continue;
            }

            ModelCallResult result;

            try
            {
                result = await _client
                    .JudgeAsync(provider, instruction, snapshot, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                _usage?.Record(provider.Id, provider.Model, null, null, answered: false);
                continue;   // 抛异常 = 它这次没意见
            }

            _usage?.Record(provider.Id, provider.Model, result.PromptTokens, result.CompletionTokens,
                result.Outcome == ModelCallOutcome.Answered);

            if (result.Outcome == ModelCallOutcome.Answered)
            {
                answered++;
                answer = result;
                answeredBy = provider;

                // **说"违规"时再问它一次。**
                //
                // 便宜模型单次回答会抖：同一页前一次"违规/违规"（有把握）、下一次"违规/不违规"
                // （拿不准）。不确认的话，抽风的那一次就把页面关了，而人再去自检看到的又是另一面。
                // 两次都违规才算数；第二次改口或没答上来，就当它拿不准 —— 交给下一个模型。
                if (result.Violates)
                {
                    ModelCallResult again;

                    try
                    {
                        again = await _client
                            .JudgeAsync(provider, instruction, snapshot, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        again = new ModelCallResult(ModelCallOutcome.NoAnswer, Message: "确认那一次抛了异常");
                    }

                    _usage?.Record(provider.Id, provider.Model, again.PromptTokens, again.CompletionTokens,
                        again.Outcome == ModelCallOutcome.Answered, again.CachedTokens);

                    if (again.Outcome == ModelCallOutcome.Answered)
                    {
                        result = again;
                        answer = again;

                        if (!again.Violates)
                            continue;   // 它自己都改口了 —— 往下问
                    }
                }

                // **正常判断和"从严"判断一致 = 这个模型有把握，链停在这里**，后面的不再花钱。
                // 两者打架说明它拿不准，才往下走；模型没给从严值（没照格式回）同样当"拿不准"——
                // 宁可多问一次，也别把"它其实没把握"读成"它很确定"。
                if (result.StrictViolates is { } strict && strict == result.Violates)
                    break;
            }
            else
            {
                // 失败只算"它没意见"，继续问下一个：链上有别的模型能判，监督就还活着。
                failedAt ??= provider;
                failure ??= result;

                // 但标了"稳定提供服务"的那个不一样 —— 它挂了就是"每页必判"的保证破了，
                // 要反复提醒（哪怕这条链上还有别人在判）。
                if (provider.Stable)
                {
                    stableFailedAt ??= provider;
                    stableFailure ??= result;
                }
            }
        }

        // 全都拿不准：用**最后一个**的正常判断（那是当下最好的一次回答），
        // 从严值只负责"要不要继续问"，不负责"最后拦不拦"。
        //
        // 失败信息**始终带上**：链上有人答上来，不代表某个"稳定"供应商没挂 ——
        // 上一版在这里把 stableFailure 丢了，于是"稳定供应商挂了"不再触发提醒。
        return new ChainRun(answer, answeredBy, failedAt, failure, stableFailedAt, stableFailure);
    }

    private void Store(string signature, string key, string ruleId, string? url, string? title,
        string source, ModelVerdict verdict, TimeSpan? lifetime = null, bool trusted = false)
    {
        var now = DateTimeOffset.Now;

        lock (_gate)
        {
            // 可信模型定论过、而且还没过期的那条，普通判定不许盖掉 ——
            // 在它还有效的这一小时里，"谁说了算"是可信模型，不是链上第一个便宜模型。
            if (_verdicts.TryGetValue(key, out var existing)
                && existing.Trusted && now - existing.StoredAt <= existing.Lifetime)
            {
                return;
            }

            if (!string.IsNullOrEmpty(url)
                && _byAddress.TryGetValue(AddressKey(signature, ruleId, url), out var trustedAddress)
                && trustedAddress.Trusted && now - trustedAddress.StoredAt <= trustedAddress.Lifetime)
            {
                return;
            }

            if (!_verdicts.ContainsKey(key))
                _order.Enqueue(key);

            // 命中过多少次要带过去：重新判一次不代表"这条缓存没被用过"。
            var hits = _verdicts.TryGetValue(key, out var previous) ? previous.Hits : 0;

            _verdicts[key] = new CacheSlot(verdict, ruleId, url, title, source, now, now, hits,
                lifetime ?? ContentVerdictLifetime, trusted);

            // 判定结果动了 —— 循环那边用这个数字知道"该再看一眼了"。
            _version++;

            while (_order.Count > MaxEntries)
            {
                var oldest = _order.Dequeue();
                _verdicts.Remove(oldest);
                _lastAttempt.Remove(oldest);
                _revalidateAt.Remove(oldest);
            }

            // 按地址再记一份，供上面那条复用规则查。地址为空的（读不到网址的窗口）不记 ——
            // 那种情况下"同一个地址"根本没有意义，只能按内容指纹走。
            if (string.IsNullOrEmpty(url))
                return;

            var addressKey = AddressKey(signature, ruleId, url);

            if (!_byAddress.ContainsKey(addressKey))
                _addressOrder.Enqueue(addressKey);

            var addressHits = _byAddress.TryGetValue(addressKey, out var oldAddress) ? oldAddress.Hits : 0;

            _byAddress[addressKey] = new CacheSlot(verdict, ruleId, url, title, source, now, now, addressHits,
                VerdictLifetime, trusted);

            while (_addressOrder.Count > MaxEntries)
                _byAddress.Remove(_addressOrder.Dequeue());
        }
    }

    private static string Key(string signature, string ruleId, string fingerprint) =>
        signature + " " + ruleId + " " + fingerprint;

    private static string AddressKey(string signature, string ruleId, string url) =>
        signature + " " + ruleId + " url " + url;
}

/// <summary>
/// 一份内容认不认得出来是同一份。模型判定按它缓存 —— 页面没变就不该重复花钱。
/// </summary>
public static class ContentFingerprint
{
    public static string Of(ContentSnapshot snapshot)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        Append(hash, snapshot.Url);
        Append(hash, snapshot.Title);
        Append(hash, snapshot.BodyText);

        // 前 16 个十六进制字符（64 位）足够区分同一次运行里的页面，也不用把整串哈希塞进字典键。
        return Convert.ToHexString(hash.GetHashAndReset())[..16];
    }

    /// <summary>
    /// 往哈希里追加一段文本。正文可能很长，而这段代码每 500 毫秒就会跑一次（每个窗口每次判定）
    /// —— 取**两端各 4K 字 + 总长度**就足够区分"这是哪一页"，不必把整页重新编码一遍。
    /// </summary>
    private static void Append(IncrementalHash hash, string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            hash.AppendData(new byte[] { 0 });
            return;
        }

        const int edge = 4096;

        var sample = text.Length <= edge * 2
            ? text
            : string.Concat(text.AsSpan(0, edge), text.AsSpan(text.Length - edge));

        hash.AppendData(BitConverter.GetBytes(text.Length));
        hash.AppendData(Encoding.UTF8.GetBytes(sample));
    }
}
