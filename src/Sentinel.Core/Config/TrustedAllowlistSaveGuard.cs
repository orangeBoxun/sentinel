using Contract = Sentinel.Core.Ipc.Ipc;
using Sentinel.Core.Models;

namespace Sentinel.Core.Config;

/// <summary>Validates the narrow config change allowed by the trusted-model save path.</summary>
public static class TrustedAllowlistSaveGuard
{
    public static bool TryValidate(AppConfig previous, AppConfig incoming, out string? error)
    {
        error = null;

        var alreadyBroken = ConfigValidator.Validate(previous)
            .Where(i => i.Severity == IssueSeverity.Error)
            .Select(i => i.ToString())
            .ToHashSet(StringComparer.Ordinal);
        var introduced = ConfigValidator.Validate(incoming)
            .Where(i => i.Severity == IssueSeverity.Error)
            .Where(i => !alreadyBroken.Contains(i.ToString()))
            .ToList();

        if (introduced.Count > 0)
        {
            error = string.Join("\n", introduced.Select(i => i.ToString()));
            return false;
        }

        var beforeWithoutAllowlist = ConfigStore.Clone(previous);
        beforeWithoutAllowlist.TrustedAllowlist.Clear();
        var afterWithoutAllowlist = ConfigStore.Clone(incoming);
        afterWithoutAllowlist.TrustedAllowlist.Clear();

        if (!string.Equals(Contract.Serialize(beforeWithoutAllowlist), Contract.Serialize(afterWithoutAllowlist),
                StringComparison.Ordinal))
        {
            error = "可信放行专用保存只允许新增放行项，不能夹带其他配置修改。";
            return false;
        }

        if (incoming.TrustedAllowlist.Count != previous.TrustedAllowlist.Count + 1)
        {
            error = "可信放行专用保存只允许新增一条放行项。";
            return false;
        }

        for (var i = 0; i < previous.TrustedAllowlist.Count; i++)
        {
            if (!string.Equals(Contract.Serialize(previous.TrustedAllowlist[i]),
                    Contract.Serialize(incoming.TrustedAllowlist[i]), StringComparison.Ordinal))
            {
                error = "可信放行专用保存不允许修改已有放行项。";
                return false;
            }
        }

        var added = incoming.TrustedAllowlist[^1];
        if (previous.TrustedAllowlist.Any(e => e.Id == added.Id))
        {
            error = "可信放行专用保存要求新增项使用新的 Id。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(added.TrustedSource))
        {
            error = "可信放行专用保存缺少可信模型来源。";
            return false;
        }

        return true;
    }
}
