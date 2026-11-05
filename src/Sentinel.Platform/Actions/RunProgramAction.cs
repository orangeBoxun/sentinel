using System.Diagnostics;
using System.IO;
using Sentinel.Core.Abstractions;
using Sentinel.Core.Models;

namespace Sentinel.Platform.Actions;

/// <summary>
/// 跑一条命令 —— 用来"叫另一个工具来帮忙"（比如另一套锁机软件的启动脚本）。
///
/// <para>
/// 有意为之的三件事：
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>直接 CreateProcess，不过命令行解释器。</b>参数原样传过去，不会被 <c>&amp;&amp;</c>、管道、
/// 变量展开这些规则二次解释 —— 配置里写什么就跑什么。
/// </description></item>
/// <item><description>
/// <b>找不到程序就抛异常。</b>动作"跑了但什么也没发生"最难查；让监控把失败写进审计。
/// </description></item>
/// <item><description>
/// <b>不等待、不接管输出。</b>被拉起的程序自己活自己的；这里只负责把它叫起来。
/// </description></item>
/// </list>
/// </summary>
public sealed class RunProgramAction : IAction
{
    public string Name => "run";

    public bool CanRun(ActionContext context) =>
        !string.IsNullOrWhiteSpace(context.Policy.RunProgram);

    public void Execute(ActionContext context)
    {
        // 从快捷方式/属性框里复制出来的路径常常带着一对引号 —— 这里要去掉，
        // 否则 File.Exists 会对着带引号的字符串说"找不到"。
        var program = Environment.ExpandEnvironmentVariables(context.Policy.RunProgram.Trim().Trim('"'));

        if (!File.Exists(program))
            throw new FileNotFoundException($"找不到程序：{program}");

        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            Arguments = context.Policy.RunArguments?.Trim() ?? "",
            WorkingDirectory = Path.GetDirectoryName(program) ?? "",
        };

        Process.Start(start);
    }
}
