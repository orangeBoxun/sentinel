using System.Windows;
using System.Windows.Threading;
using Sentinel.Agent;

namespace Sentinel.Preview;

/// <summary>
/// 把全屏提醒真的弹一次，量一下它到底盖没盖住屏幕。
///
/// <para>
/// 起因：用户说选了「全屏提醒」但没看到全屏。查下来有两件事，得分开验：
/// 一是那个选择有没有存进配置（另一个检查负责），二是这个窗口弹出来时是不是真的全屏。
/// 后者只能真的弹一次才知道 —— AlertWindow 的注释里写着"无边框 + NoResize 会让
/// WindowState=Maximized 被静默忽略，那就什么都没盖住"，而这种失败是**看不见的**：
/// 窗口出现了，只是很小。
/// </para>
/// </summary>
internal static class AlertCheck
{
    public static int Run()
    {
        var ok = true;

        // 1) 宽限期那一条：拦截动作还没执行之前，「知道了」必须是灰的。
        var locked = new AlertWindow();
        locked.Show("Sentinel · 全屏提醒自检", "这是宽限期里那一条：拦截动作没执行之前，这个按钮应该是灰的。", enforced: false);
        Pump();

        var button = (System.Windows.Controls.Button)locked.FindName("DismissButton")!;

        Console.WriteLine($"窗口可见    : {locked.IsVisible}");
        Console.WriteLine($"窗口状态    : {locked.WindowState}");
        Console.WriteLine($"实际尺寸    : {locked.ActualWidth:0} x {locked.ActualHeight:0}");

        var work = SystemParameters.WorkArea;
        Console.WriteLine($"屏幕工作区  : {work.Width:0} x {work.Height:0}");
        Console.WriteLine($"置顶        : {locked.Topmost}");

        var covers = locked.ActualWidth >= work.Width - 1 && locked.ActualHeight >= work.Height - 1;
        Console.WriteLine($"盖住工作区  : {covers}");
        Console.WriteLine($"未执行时按钮可点: {button.IsEnabled}（应当是 False）");

        ok &= covers;
        ok &= !button.IsEnabled;

        locked.Close();
        Pump();

        // 2) "已执行"那一条：按钮解锁、几秒后自己关。
        var enforcedWindow = new AlertWindow();
        enforcedWindow.Show("Sentinel · 已拦截", "这是执行完之后那一条：按钮应当可以点。", enforced: true);
        Pump();

        var enforcedButton = (System.Windows.Controls.Button)enforcedWindow.FindName("DismissButton")!;

        Console.WriteLine($"执行后按钮可点  : {enforcedButton.IsEnabled}（应当是 True）");
        ok &= enforcedButton.IsEnabled;

        enforcedWindow.Close();
        Pump();

        return ok ? 0 : 1;
    }

    private static void Pump()
    {
        for (var i = 0; i < 4; i++)
            Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
    }
}
