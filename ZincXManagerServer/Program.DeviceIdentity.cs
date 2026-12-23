using System;
using System.Linq;
using System.Threading;
using ZincXManagerShared.Account;
using ZincXManagerShared.Logging;
using ZincXManagerShared.Network;

namespace ZincXManagerServer;

internal static partial class Program
{
    /// <summary>
    /// 解析本次登录/注册采用的设备身份。新信封存在时绝不回退到旧 machine 字段;
    /// 只按 machine.trust 选来源,未受信任的来源不会被写入账号或拿去匹配封禁。
    /// machine.trust 只是来源选择,不是身份认证:所有来源均由客户端上报,可被伪造。
    /// 返回 false 时 error 可直接作为 err| 的正文发给客户端。
    /// </summary>
    private static bool TryResolveDeviceMachine(string[] parts, string legacyMachine, string action, string user,
        ServerboundPacket packet, out string machine, out string error)
    {
        machine = "";
        error = "";
        var last = parts.Length > 0 ? parts[^1] : "";
        DeviceIdentityCandidates? candidates = null;
        if (DeviceIdentity.IsEnvelopeField(last)
            && !DeviceIdentity.TryParseEnvelope(last, out candidates, out var parseError))
        {
            error = "设备身份信息无效:" + parseError;
            Logger.Log(LogLevel.Warning,
                $"[设备身份] 拒绝{action} {user}:{error} ← {Where(packet.Connection)}");
            return false;
        }

        // machine.trust 只是来源选择,不是身份认证:所有来源均由客户端上报,可被伪造。
        var trustMask = Volatile.Read(ref _machineTrustMask);
        var selected = DeviceIdentity.SelectMachineToken(candidates, legacyMachine, trustMask, out var source);
        if (selected is not null)
        {
            machine = selected;
            Logger.Log(LogLevel.Info,
                $"[设备身份] {action} {user}:采用来源{source}({DeviceIdentity.SourceDisplayName(source)}) ← {Where(packet.Connection)}");
            return true;
        }

        // 宽松模式:没有可用的可信身份时沿用旧语义,不绑定机器身份;绝不使用未受信任的来源。
        if (!_machineRequire) return true;

        if (candidates is null && legacyMachine.Length == 0)
        {
            // 旧客户端没有信封且取不到主板序列号:保留原提示与原日志前缀。
            error = "取不到主板序列号,本服要求绑定机器码;请确认主板序列号可读后重试,或联系服主关闭机器码必填";
            Logger.Log(LogLevel.Warning,
                $"[机器码] 拒绝{action} {user}:客户端取不到主板序列号({KeyMachineRequire}=1) ← {Where(packet.Connection)}");
            return false;
        }

        error = "本服没有可用的可信设备身份来源;请确认本机设备身份信息完整,或联系服主调整 machine.trust";
        var offered = candidates is null
            ? (legacyMachine.Length == 0 ? "无"
                : DeviceIdentity.IsLegacyMachineCode(legacyMachine) ? "旧版机器码(来源1)" : "旧版机器码(格式无效)")
            : (candidates.Sources.Count > 0 ? string.Join(",", candidates.Sources) : "无");
        Logger.Log(LogLevel.Warning,
            $"[设备身份] 拒绝{action} {user}:可信名单内没有可用来源(可信={DeviceIdentity.FormatTrustedSources(trustMask)},客户端提供={offered}) ← {Where(packet.Connection)}");
        return false;
    }
}
