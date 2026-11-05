using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Sentinel.Agent;

/// <summary>
/// A full-screen notice. It covers whatever the user was doing, which is the difference from a
/// balloon: a balloon informs, this interrupts.
///
/// <para>
/// 它现在有两件事和以前不同：
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>执行之前关不掉。</b>「知道了」在拦截动作真正执行之前是灰的 —— 否则这个全屏只是挡几秒，
/// 点一下就走，正好卡在"看一眼再关掉"那个时间窗口上。执行完（第二条"已拦截"提醒）才解锁。
/// </description></item>
/// <item><description>
/// <b>一直置顶。</b>截图工具（区域选择那种）会把自己放到最上层，把这里压下去 —— 那就等于
/// 允许用户借着"正在截屏"的几秒看内容。所以这里每半秒重新宣一次"我在最上面"。
/// </description></item>
/// </list>
/// <para>
/// 但没有任何东西能永远困住一个人：连续盖满 <see cref="LockEscapeSeconds"/> 秒还没执行，
/// 就解锁并允许手动关闭。卡死的应该是程序，不该是坐在屏幕前的人。
/// </para>
/// </summary>
public partial class AlertWindow : Window
{
    /// <summary>解锁之后多久自动关掉。</summary>
    private const int AutoCloseSeconds = 8;

    /// <summary>一直被盖着、又始终没执行 —— 到这个秒数就允许手动关。</summary>
    private const int LockEscapeSeconds = 60;

    private readonly DispatcherTimer _tick;
    private readonly DispatcherTimer _topmost;

    private int _secondsUp;
    private int _secondsLeft;
    private bool _locked;

    public AlertWindow()
    {
        InitializeComponent();

        _tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _tick.Tick += (_, _) => OnSecond();

        // 置顶要反复宣：最后一次 SetWindowPos(HWND_TOPMOST) 的赢。
        _topmost = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _topmost.Tick += (_, _) => ReassertTopmost();
    }

    /// <summary>
    /// True once this window has been closed. A closed WPF window can never be shown again — calling
    /// Show() throws — so a reused instance must be checked for this, or the alert works exactly once
    /// and then fails silently forever.
    /// </summary>
    public bool IsGone { get; private set; }

    /// <param name="enforced">true = 这是"已执行"的那条；false = 宽限期里那条（关不掉）。</param>
    public void Show(string headline, string body, bool enforced)
    {
        Headline.Text = headline;
        Body.Text = body;

        if (!IsVisible)
        {
            // 新的一次提醒：重新计时、重新上锁（除非一上来就是"已执行"）。
            _secondsUp = 0;
            _locked = !enforced;
            _secondsLeft = enforced ? AutoCloseSeconds : 0;
        }
        else if (enforced && _locked)
        {
            // 同一条提醒从"即将拦截"变成"已拦截" —— 解锁，留给它几秒收尾。
            _locked = false;
            _secondsLeft = AutoCloseSeconds;
        }

        DismissButton.IsEnabled = !_locked;
        UpdateCountdown();

        // Maximize by hand rather than with WindowState: a borderless window with ResizeMode=NoResize
        // silently ignores WindowState=Maximized, and then it covers nothing.
        Show();
        WindowState = WindowState.Maximized;

        Activate();
        Topmost = true;

        _tick.Start();
        _topmost.Start();

        ReassertTopmost();
    }

    private void OnSecond()
    {
        _secondsUp++;

        if (_locked && _secondsUp >= LockEscapeSeconds)
        {
            _locked = false;
            _secondsLeft = AutoCloseSeconds;
            DismissButton.IsEnabled = true;
        }

        if (!_locked)
        {
            _secondsLeft--;

            if (_secondsLeft <= 0)
            {
                Close();
                return;
            }
        }

        UpdateCountdown();
    }

    private void UpdateCountdown()
    {
        if (_locked)
        {
            CountdownText.Text = "正在拦截 —— 动作执行之后才能关掉这条提醒"
                                 + $"（已提醒 {_secondsUp} 秒；满 {LockEscapeSeconds} 秒仍没执行，可以手动关闭）";
            return;
        }

        CountdownText.Text = $"{Math.Max(0, _secondsLeft)} 秒后自动关闭";
    }

    /// <summary>
    /// 重新把窗口放到最上层。不用 <c>Topmost = true</c> 来回拨 —— 那会反复触发窗口状态变化；
    /// SetWindowPos 直接对句柄说"你在最上面"，而且不抢焦点。
    /// </summary>
    private void ReassertTopmost()
    {
        var handle = new WindowInteropHelper(this).Handle;

        if (handle == IntPtr.Zero)
            return;

        SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
    }

    private const int HwndTopmost = -1;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, int hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    private void Dismiss_Click(object sender, RoutedEventArgs e)
    {
        if (!_locked)
            Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        IsGone = true;
        _tick.Stop();
        _topmost.Stop();
        base.OnClosed(e);
    }
}
