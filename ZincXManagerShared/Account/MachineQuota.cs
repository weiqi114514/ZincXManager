namespace ZincXManagerShared.Account;

/// <summary>
/// 每台机器的账号名额判定:空机器码不占名额,0 = 不限。
/// <para>ZXMS 与 ZXMOS 共用这一份判定与这两句文案,玩家在两端看到的是同一句话。</para>
/// </summary>
public static class MachineQuota
{
    /// <summary>登录时名额已满(空机器码的账号要补成本机机器码,但这台机器已经没有名额)。</summary>
    public const string LoginDenied = "这台机器账号已满,换一台机器登录,或让服主调大 account.maxper";

    /// <summary>注册时名额已满。</summary>
    public const string RegisterDenied = "这台机器账号已满,换一台机器注册,或让服主调大 account.maxper";

    /// <summary>还有名额返回 null;已满返回给玩家看的原因。</summary>
    /// <param name="store">要数哪张账号表。</param>
    /// <param name="machine">本次登录 / 注册带来的机器码。</param>
    /// <param name="maxPerMachine">每机上限,0 或负数 = 不限。</param>
    public static string? Check(AccountStore store, string machine, int maxPerMachine)
    {
        if (machine.Trim().Length == 0 || maxPerMachine <= 0)
        {
            return null;
        }

        return store.CountByMachine(machine) >= maxPerMachine ? RegisterDenied : null;
    }
}
