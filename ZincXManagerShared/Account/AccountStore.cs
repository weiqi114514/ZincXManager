using System.Text;  // 文本编码与 StringBuilder
using System.Text.Json;  // JSON 序列化
using ZincXManagerShared.Logging;  // 共享库
using ZincXManagerShared.Network;  // 共享库

namespace ZincXManagerShared.Account;

/// <summary>一个账号。</summary>
public sealed class Account
{
    /// <summary>账号名(唯一,不区分大小写)。</summary>
    public string Name { get; init; } = "";

    /// <summary>密码密文(SHA-256,由客户端算好发来;文件里没有明文)。</summary>
    public string Password { get; set; } = "";

    /// <summary>权限等级:ZXMS 是 Player / LAdmin / HAdmin / System;ZXMOS 是 Player / Admin / System。</summary>
    public string Level { get; set; } = Protocol.RegisterLevel;

    /// <summary>数字 ID(展示用,自增)。</summary>
    public int Id { get; init; }

    /// <summary>注册时对方的 IP。ZXMOS 上的"ZXMS 端账号"要记这个(哪个子服务端在用); 玩家账号留空。</summary>
    public string Ip { get; set; } = "";

    /// <summary>最后一次登录的 IP(封禁用户时方便连它的 IP 一起封)。</summary>
    public string LastIp { get; set; } = "";

    /// <summary>最后一次登录的机器码(同上)。</summary>
    public string Machine { get; set; } = "";

    /// <summary>本实例的服务端码(ZXMS 用;32 位十六进制,一台机器可跑多个实例,靠它区分)。</summary>
    public string ServerCode { get; set; } = "";

    /// <summary>这个用户账号是经哪个 ZXMS 注册的(黑名单移交账号时要用;直连官方注册的为空)。</summary>
    public string Owner { get; set; } = "";
}

/// <summary>
/// 账号表:存成文本文件(ZXMS 用 users.ini,ZXMOS 用 osusers.ini),一行一个
/// <c>名称=密码密文,等级,ID,IP</c>。
///
/// <para>本类只跟密文打交道:<see cref="Add"/> / <see cref="TryRegister"/> 收的就是密文,
/// <see cref="TryLogin"/> 比对的也是密文 —— 明文永远不进服务端。</para>
///
/// <para>等级表可以自定义:ZXMS 传 <see cref="Protocol.Levels"/>,ZXMOS 传 <see cref="Protocol.OSLevels"/>,
/// 所以两边的账号权限体系互不影响。</para>
///
/// <para>用普通文本读写而不是 ZFile 的 map:map 没有"删键"的接口,而账号要能删。</para>
/// </summary>
public sealed class AccountStore
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Account> _map = new(StringComparer.OrdinalIgnoreCase);

    // ID → 账号 的映射表:按 ID 取名字不用每次遍历整张表
    private readonly Dictionary<int, Account> _byId = new();
    private readonly string[] _levels;
    // 自助注册时的默认等级。
    private readonly string _registerLevel;

    /// <summary>别的账号表里是否已经有这个名字(服务端账号 / 用户账号不能重名)。</summary>
    private readonly Func<string, bool>? _alsoTaken;

    // 下一个可用编号;0 表示还没算出来(读到存档时补齐)
    private int _nextId;

    /// <summary>下一个编号的存档文件名:跟账号放在同一个目录,故意不是 .json,免得被当成账号读进来。</summary>
    public const string NextIdFileName = "nextid.txt";

    /// <summary>账号目录(默认 User/Data,一个账号一个 {ID}.json)。</summary>
    public string Path { get; }

    /// <param name="path">账号文件。</param>
    /// <param name="levels">本端的等级表;不传就用 ZXMS 的。</param>
    /// <param name="registerLevel">自助注册能拿到的等级;不传就用等级表第一项(Player)。</param>
    /// <param name="alsoTaken">别的账号表里是否已有这个名字;用于"任何类型任何账号都不能重名"。</param>
    public AccountStore(string path = "users.ini", string[]? levels = null, string? registerLevel = null,
        Func<string, bool>? alsoTaken = null)
    {
        Path = path;
        _alsoTaken = alsoTaken;
        _levels = levels is { Length: > 0 } ? levels : Protocol.Levels;
        _registerLevel = registerLevel is { Length: > 0 } && IsLevel(registerLevel) ? registerLevel : _levels[0];
        Load();
    }

    /// <summary>本端的等级表。</summary>
    public string[] Levels => _levels;

    /// <summary>自助注册能拿到的等级。</summary>
    public string RegisterLevel => _registerLevel;

    /// <summary>等级文案(报错提示用)。</summary>
    public string LevelList => string.Join(" / ", _levels);

    /// <summary>这个等级合法吗。</summary>
    public bool IsLevel(string level) => Array.IndexOf(_levels, level) >= 0;

    /// <summary>
    /// 账号名能不能用:长度 2-24,不许出现协议分隔符(| tab 换行)和文件名非法字符。
    ///
    /// <para>名字会被拼进中继负载(6048/6049 用竖线分段、6018 用 tab 分列)和官方端的
    /// <c>Data/users/名称.dat</c>,放进来一个竖线就能把后面几段挤歪,所以从一开始就不许起这种名字。</para>
    /// </summary>
    public static bool IsNameTextOk(string name, out string error)
    {
        if (name.Length < 2)
        {
            error = "账号名至少 2 个字符";
            return false;
        }

        if (name.Length > 24)
        {
            error = "账号名最多 24 个字符";
            return false;
        }

        foreach (var one in name)
        {
            if (char.IsControl(one) || one is '|' or '\t' or '\n' or '\r' or '/'
                or '\\' or ':' or '*' or '?' or '"' or '<' or '>')
            {
                error = "账号名不能带控制字符,也不能带 | \\ / : * ? \" < > 这些符号";
                return false;
            }
        }

        error = "";
        return true;
    }

    /// <summary>全部账号(按 ID 排序)。</summary>
    public IReadOnlyCollection<Account> All
    {
        get
        {
            lock (_sync)
            {
                return _map.Values.OrderBy(a => a.Id).ToArray();
            }
        }
    }

    /// <summary>按名字找账号;没有就返回 null。</summary>
    public Account? Find(string name)
    {
        lock (_sync)
        {
            return _map.TryGetValue(name.Trim(), out var account) ? account : null;
        }
    }

    /// <summary>数某台机器上的账号数;空机器码恒为 0(空值不占任何机器的名额)。</summary>
    public int CountByMachine(string machine)
    {
        var key = machine.Trim();
        if (key.Length == 0)
        {
            return 0;
        }

        lock (_sync)
        {
            return CountByMachineLocked(key);
        }
    }

    /// <summary>在锁内数某台机器上的账号数(调用前必须已持有 _sync)。</summary>
    private int CountByMachineLocked(string machine)
    {
        var count = 0;
        foreach (var account in _map.Values)
        {
            if (account.Machine == machine)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>按 ID 找账号(走映射表,快)</summary>
    public Account? FindById(int id)
    {
        lock (_sync)
        {
            return _byId.TryGetValue(id, out var account) ? account : null;
        }
    }

    /// <summary>按 ID 取账号名(映射表查不到返回空)。</summary>
    public string NameOf(int id) => FindById(id)?.Name ?? "";

    public Account? FindByKey(string key)
    {
        key = key.Trim();

        if (int.TryParse(key, out var id))
        {
            lock (_sync)
            {
                foreach (var account in _map.Values)
                {
                    if (account.Id == id)
                    {
                        return account;
                    }
                }
            }
        }

        return Find(key);
    }

    /// <summary>
    /// 新建账号(等级任意,给控制台用)。<paramref name="passwordHash"/> 必须是密文。
    /// 已存在或参数不合法时返回 false 并给出原因。
    /// </summary>
    public bool Add(string name, string passwordHash, string level, out Account? account, out string error)
        => Add(name, passwordHash, level, "", out account, out error);

    /// <summary>新建账号,并记下注册方的 IP(ZXMOS 上的 ZXMS 端账号用)。</summary>
    public bool Add(string name, string passwordHash, string level, string ip, out Account? account,
        out string error, string machine = "", int maxPerMachine = 0)
    {
        account = null;
        machine = machine.Trim();
        name = name.Trim();

        if (!IsNameTextOk(name, out var nameError))
        {
            error = nameError;
            return false;
        }

        if (!PasswordHash.IsHash(passwordHash))
        {
            error = "密码密文不合法(应为 SHA-256 十六进制)";
            return false;
        }

        // 落盘前加上随机盐与迭代:存档文件泄露也不至于被离线爆破
        var stored = PasswordHash.Protect(passwordHash);

        if (!IsLevel(level))
        {
            error = $"权限等级只能是 {LevelList}";
            return false;
        }

        lock (_sync)
        {
            if (_map.ContainsKey(name))
            {
                error = "账号已存在";
                return false;
            }

            // 任何类型、任何账号都不能重名:别的账号表里有也不行
            if (_alsoTaken is not null && _alsoTaken(name))
            {
                error = "账号名已被占用(不能和其它类型的账号重名)";
                return false;
            }

            // 带机器码的建号先看名额:判满与建号在同一把锁里,两条连接同时注册不会一起挤进来。
            // 空机器码不占名额(CountByMachineLocked 只数非空值)。
            if (machine.Length > 0 && maxPerMachine > 0
                && CountByMachineLocked(machine) >= maxPerMachine)
            {
                error = MachineQuota.RegisterDenied;
                return false;
            }

            var created = new Account
            {
                Name = name,
                Password = stored,
                Level = level,
                // 编号只能往上加,不能回收:好友档和聊天频道都是按编号指向人的,复用会让新账号继承旧账号的好友和私聊
                Id = AllocateId(),
                Ip = ip,
                Machine = machine,
            };

            _map[name] = created;
            _byId[created.Id] = created;
            Save();
            account = created;
            error = "";
            Logger.Log(LogLevel.Info, $"[账号] 新建 {created.Name}({created.Level}) ID={created.Id}{(created.Ip.Length > 0 ? " IP=" + created.Ip : "")}");
            return true;
        }
    }

    /// <summary>自助注册:等级固定为本端的注册等级;密码参数是密文。</summary>
    public bool TryRegister(string name, string passwordHash, out Account? account, out string error)
        => Add(name, passwordHash, _registerLevel, "", out account, out error);

    /// <summary>自助注册(带 IP)。</summary>
    public bool TryRegister(string name, string passwordHash, string ip, out Account? account, out string error)
        => Add(name, passwordHash, _registerLevel, ip, out account, out error);

    /// <summary>用指定等级注册(ZXMOS 上 ZXMS 端账号走这条)。</summary>
    public bool TryRegisterAs(string name, string passwordHash, string level, string ip, out Account? account, out string error)
        => Add(name, passwordHash, level, ip, out account, out error);

    /// <summary>自助注册(带 IP 与机器码):判满与建号在同一把锁里。</summary>
    public bool TryRegisterOnMachine(string name, string passwordHash, string ip, string machine,
        int maxPerMachine, out Account? account, out string error)
        => Add(name, passwordHash, _registerLevel, ip, out account, out error, machine, maxPerMachine);

    /// <summary>用指定等级注册(带 IP 与机器码,ZXMOS 的 ZXMS 端账号用):判满与建号在同一把锁里。</summary>
    public bool TryRegisterAsOnMachine(string name, string passwordHash, string level, string ip,
        string machine, int maxPerMachine, out Account? account, out string error)
        => Add(name, passwordHash, level, ip, out account, out error, machine, maxPerMachine);

    /// <summary>挑战-响应登录:proof = SHA256(存储的密文 : nonce)。 账号不存在 / 证明不匹配 / nonce 过期或重放 → 失败。</summary>
    /// <param name="name">账号名。</param>
    /// <param name="passwordHash">客户端这次算出来的裸哈希(新格式存档只能靠它校验)。</param>
    /// <param name="nonce">本次挑战。</param>
    /// <param name="proof">客户端算出来的证明。</param>
    /// <param name="level">客户端选的权限等级。</param>
    /// <param name="account">成功时带出账号。</param>
    /// <param name="error">失败原因。</param>
    public bool TryLoginProof(string name, string passwordHash, string nonce, string proof, string level,
        out Account? account, out string error)
    {
        var found = Find(name);
        if (found is null)
        {
            account = null;
            error = "账号不存在";
            return false;
        }

        if (!LoginProof.IsFresh(nonce) || !LoginProof.TryUse(nonce))
        {
            account = null;
            error = "登录凭据已过期,请重新登录";
            return false;
        }

        // 老存档里存的就是那个裸哈希,证明能直接验;新存档存的是加点加轮之后的值,
        // 客户端算不出证明,只能靠它发来的裸哈希重建一遍再比(整包本身在加密会话里)
        if (!PasswordHash.IsProtected(found.Password) && !LoginProof.Verify(found.Password, nonce, proof))
        {
            account = null;
            error = "密码错误";
            return false;
        }

        // 证明 / 密文对上了,走原来的等级 / 封禁 / 记录流程
        return TryLogin(name, passwordHash, level, out account, out error);
    }

    /// <summary>登录校验:账号存在 + 密文一致 + 所选等级与该账号一致。</summary>
    /// <param name="name">账号名。</param>
    /// <param name="passwordHash">客户端算出来的裸哈希。</param>
    /// <param name="level">客户端选的权限等级。</param>
    /// <param name="account">成功时带出账号。</param>
    /// <param name="error">失败原因。</param>
    public bool TryLogin(string name, string passwordHash, string level, out Account? account, out string error)
    {
        account = Find(name);

        if (account is null)
        {
            error = "账号不存在";
            return false;
        }

        if (!PasswordHash.Verify(account.Password, passwordHash))
        {
            error = "密码错误";
            return false;
        }

        if (account.Level != level)
        {
            error = $"该账号的权限等级是 {account.Level}";
            return false;
        }

        // 老存档(裸哈希)趁这次登录成功升级成加盐迭代的格式,免得一直裸着
        UpgradeIfLegacy(account, passwordHash);

        error = "";
        return true;
    }

    /// <summary>把老格式的密文升级成加盐迭代的格式;已经是新格式就什么也不做。</summary>
    /// <param name="account">刚登录成功的账号。</param>
    /// <param name="passwordHash">客户端这次发来的裸哈希(老格式存档就是它本身)。</param>
    private void UpgradeIfLegacy(Account account, string passwordHash)
    {
        if (PasswordHash.IsProtected(account.Password))
        {
            return;
        }

        lock (_sync)
        {
            account.Password = PasswordHash.Protect(passwordHash);
            Save();
        }

        Logger.Log(LogLevel.Info, $"[账号] {account.Name} 的密码密文已升级成加盐迭代格式");
    }

    /// <summary>改密码(控制台 user rep);<paramref name="newHash"/> 是密文。</summary>
    public bool SetPassword(string key, string newHash, out string error)
    {
        var account = FindByKey(key);
        if (account is null)
        {
            error = "账号不存在";
            return false;
        }

        if (!PasswordHash.IsHash(newHash))
        {
            error = "密码密文不合法(应为 SHA-256 十六进制)";
            return false;
        }

        lock (_sync)
        {
            account.Password = PasswordHash.Protect(newHash);
            Save();
        }

        Logger.Log(LogLevel.Info, $"[账号] {account.Name} 已改密码");
        error = "";
        return true;
    }

    /// <summary>
    /// 改账号名(顺带改密码;ZXMS 的 osuser 命令与 ZXMOS 的改名协议都走这里)。
    /// 账号名是 init-only,所以按新名字新建一条再替换:等级 / ID / IP / 两码 / 归属全部照搬。
    /// 新名字与本表或"别的账号表"重名时拒绝。
    /// </summary>
    public bool Rename(string key, string newName, string newHash, out Account? account, out string error)
    {
        account = null;
        newName = newName.Trim();

        var old = FindByKey(key);
        if (old is null)
        {
            error = "账号不存在";
            return false;
        }

        if (!IsNameTextOk(newName, out var nameError))
        {
            error = nameError;
            return false;
        }

        if (!PasswordHash.IsHash(newHash))
        {
            error = "密码密文不合法(应为 SHA-256 十六进制)";
            return false;
        }

        lock (_sync)
        {
            // 只改大小写也算同一条记录,不用查重
            if (!string.Equals(old.Name, newName, StringComparison.OrdinalIgnoreCase))
            {
                if (_map.ContainsKey(newName))
                {
                    error = "账号已存在";
                    return false;
                }

                if (_alsoTaken is not null && _alsoTaken(newName))
                {
                    error = "账号名已被占用(不能和其它类型的账号重名)";
                    return false;
                }
            }

            var renamed = new Account
            {
                Name = newName,
                Password = PasswordHash.Protect(newHash),
                Level = old.Level,
                Id = old.Id,
                Ip = old.Ip,
                LastIp = old.LastIp,
                Machine = old.Machine,
                ServerCode = old.ServerCode,
                Owner = old.Owner,
            };

            _map.Remove(old.Name);
            _map[renamed.Name] = renamed;
            Save();
            account = renamed;
        }

        Logger.Log(LogLevel.Info, $"[账号] {old.Name} 已改名为 {account.Name}");
        error = "";
        return true;
    }

    /// <summary>改权限等级(控制台 user rel)。</summary>
    public bool SetLevel(string key, string newLevel, out string error)
    {
        var account = FindByKey(key);
        if (account is null)
        {
            error = "账号不存在";
            return false;
        }

        if (!IsLevel(newLevel))
        {
            error = $"权限等级只能是 {LevelList}";
            return false;
        }

        lock (_sync)
        {
            account.Level = newLevel;
            Save();
        }

        Logger.Log(LogLevel.Info, $"[账号] {account.Name} 权限等级改为 {newLevel}");
        error = "";
        return true;
    }

    /// <summary>登录成功后记一下 IP / 机器码(封禁用户时能连坐它的 IP 与机器码)。</summary>
    public void Touch(string key, string ip, string machine)
    {
        var account = FindByKey(key);
        if (account is null)
        {
            return;
        }

        lock (_sync)
        {
            account.LastIp = ip;

            // 机器码为空 = 客户端取不到主板序列号(服主的 machine.require=0 放它进来了):不写。
            // 写下去会把账号里之前记着的真实机器码擦成空串,以后连坐封禁就再也定位不到这台机器;
            // 保持原值也符合"缺码登录不记录机器码"的约定。
            if (machine.Length > 0)
            {
                account.Machine = machine;
            }

            Save();
        }
    }

    /// <summary>
    /// 登录成功后记 IP / 机器码。空机器码的账号补值前先判满。
    /// 判满与补值在同一把锁里,两个空码账号并发登录不会一起挤进来。
    /// <para>已有机器码的账号仍按原有逻辑写入本次非空机器码。</para>
    /// </summary>
    /// <param name="key">账号名或 ID。</param>
    /// <param name="ip">本次登录 IP。</param>
    /// <param name="machine">本次登录机器码;空串 = 客户端取不到,机器码保持原值。</param>
    /// <param name="maxPerMachine">每机上限;0 或负数 = 不限。</param>
    /// <returns>true = 已记录(false 只在「这台机器已满、空机器码账号要补值」时返回,那种情况账号一行不改)。</returns>
    public bool TryTouchLogin(string key, string ip, string machine, int maxPerMachine)
    {
        machine = machine.Trim();
        var account = FindByKey(key);
        if (account is null)
        {
            return true;   //账号已经没了:没有可写的东西,与旧 Touch 一样不当失败
        }

        lock (_sync)
        {
            // 只在空机器码账号补值前判满,已有机器码的账号保持原有写入逻辑。
            if (machine.Length > 0 && account.Machine.Length == 0 && maxPerMachine > 0
                && CountByMachineLocked(machine) >= maxPerMachine)
            {
                return false;
            }

            account.LastIp = ip;
            if (machine.Length > 0)
            {
                account.Machine = machine;
            }

            Save();
            return true;
        }
    }

    /// <summary>把账号标成"属于某个 ZXMS"(ZXMOS 用;账号移交给 ZXMS 时按这个筛)。</summary>
    public void SetOwner(string name, string owner)
    {
        var account = Find(name);
        if (account is null)
        {
            return;
        }

        lock (_sync)
        {
            account.Owner = owner;
            Save();
        }
    }

    /// <summary>记下这个账号所属实例的服务端码(ZXMOS 用;认实例、封禁连坐)。</summary>
    public void SetServerCode(string name, string code)
    {
        var account = Find(name);
        if (account is null || code.Length == 0)
        {
            return;
        }

        lock (_sync)
        {
            account.ServerCode = code;
            Save();
        }
    }

    /// <summary>删除账号(名称或 ID)。</summary>
    public bool Remove(string key)
    {
        var account = FindByKey(key);
        if (account is null)
        {
            return false;
        }

        lock (_sync)
        {
            if (!_map.Remove(account.Name))
            {
                return false;
            }

            _byId.Remove(account.Id);
            Save();
        }

        Logger.Log(LogLevel.Info, "[账号] 已删除 " + account.Name);
        return true;
    }

    /// <summary>读账号目录:一个账号一个文件 <c>{用户ID}.json</c>,只认这个目录(旧单文件不再迁移)。</summary>
    private void Load()
    {
        try
        {
            if (!Directory.Exists(Path))
            {
                return;
            }

            foreach (var file in Directory.GetFiles(Path, "*.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
                    var item = doc.RootElement;

                    var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    var secret = item.TryGetProperty("password", out var p) ? p.GetString() ?? "" : "";

                    // 老存档可能是明文(更老的版本),读到就升级成密文;老格式的裸哈希先留着,
                    // 等下次登录成功再换成加盐迭代的版本(那时候才有裸哈希可用)
                    if (secret.Length > 0 && !PasswordHash.IsHash(secret))
                    {
                        secret = PasswordHash.Protect(PasswordHash.Hash(name, secret));
                    }

                    var level = item.TryGetProperty("level", out var l) ? l.GetString() ?? "" : "";
                    var account = new Account
                    {
                        Name = name,
                        Password = secret,
                        Level = IsLevel(level) ? level : _registerLevel,
                        Id = item.TryGetProperty("id", out var i) && i.TryGetInt32(out var id) ? id : 0,
                        Ip = item.TryGetProperty("ip", out var ip) ? ip.GetString() ?? "" : "",
                        LastIp = item.TryGetProperty("lastIp", out var lip) ? lip.GetString() ?? "" : "",
                        Machine = item.TryGetProperty("machine", out var m) ? m.GetString() ?? "" : "",
                        ServerCode = item.TryGetProperty("serverCode", out var sc) ? sc.GetString() ?? "" : "",
                        Owner = item.TryGetProperty("owner", out var o) ? o.GetString() ?? "" : "",
                    };

                    _map[account.Name] = account;
                }
                catch (Exception ex)
                {
                    Logger.Log(LogLevel.Warning, $"[账号] 读 {System.IO.Path.GetFileName(file)} 失败: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, "[账号] 读账号目录失败: " + ex.Message);
        }

        // 读完重建 ID 映射表
        _byId.Clear();
        foreach (var account in _map.Values)
        {
            if (account.Id > 0)
            {
                _byId[account.Id] = account;
            }
        }

        // 编号水位取「存档里记的」和「现存最大编号」里大的那个:
        // 老版本没写过 nextid.txt,现存最大编号就是唯一依据
        var watermark = 1;
        foreach (var account in _map.Values)
        {
            if (account.Id >= watermark)
            {
                watermark = account.Id + 1;
            }
        }

        var saved = ReadNextIdFile();
        _nextId = Math.Max(watermark, saved);
    }

    /// <summary>取下一个编号并立刻把水位落盘;编号一旦发出去就不再回收。</summary>
    private int AllocateId()
    {
        if (_nextId <= 0)
        {
            _nextId = 1;
        }

        var id = _nextId;
        _nextId = id + 1;
        WriteNextIdFile(_nextId);
        return id;
    }

    /// <summary>读取编号水位的存档;没有或读坏了就返回 0(当没记过)。</summary>
    private int ReadNextIdFile()
    {
        try
        {
            var file = System.IO.Path.Combine(Path, NextIdFileName);
            if (!File.Exists(file))
            {
                return 0;
            }

            return int.TryParse(File.ReadAllText(file, Encoding.UTF8).Trim(), out var value) && value > 0 ? value : 0;
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Warning, $"[账号] 读编号存档失败,按现存最大编号续号: {ex.Message}");
            return 0;
        }
    }

    /// <summary>把编号水位写进存档。写失败不挡建号,但要留痕 —— 下次重启可能重发同一个编号。</summary>
    private void WriteNextIdFile(int next)
    {
        try
        {
            Directory.CreateDirectory(Path);
            File.WriteAllText(System.IO.Path.Combine(Path, NextIdFileName), next.ToString(), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Warning, $"[账号] 编号存档写不进去(重启后可能重发编号 {next}): {ex.Message}");
        }
    }

    /// <summary>JSON 字符串转义。</summary>
    private static string Escape(string text)
        => text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "");

    /// <summary>写账号目录:每个账号单独一个 <c>{用户ID}.json</c>;表里没有的旧文件顺手删掉。</summary>
    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path);

            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in _map.Values.OrderBy(x => x.Id))
            {
                if (a.Id <= 0)
                {
                    continue;
                }

                var file = System.IO.Path.Combine(Path, a.Id + ".json");
                File.WriteAllText(file, One(a), Encoding.UTF8);
                used.Add(file);
            }

            // 删账号后留下的文件在这里清掉,不然重启又读回来
            foreach (var file in Directory.GetFiles(Path, "*.json"))
            {
                if (!used.Contains(file))
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, "[账号] 写账号文件失败: " + ex.Message);
        }
    }

    /// <summary>把一个账号拼成 JSON(手写,不依赖反射,AOT 安全)。</summary>
    private static string One(Account a)
    {
        var json = new StringBuilder();
        json.Append("{\"name\":\"").Append(Escape(a.Name))
            .Append("\",\"password\":\"").Append(Escape(a.Password))
            .Append("\",\"level\":\"").Append(Escape(a.Level))
            .Append("\",\"id\":").Append(a.Id)
            .Append(",\"ip\":\"").Append(Escape(a.Ip))
            .Append("\",\"lastIp\":\"").Append(Escape(a.LastIp))
            .Append("\",\"machine\":\"").Append(Escape(a.Machine))
            .Append("\",\"serverCode\":\"").Append(Escape(a.ServerCode))
            .Append("\",\"owner\":\"").Append(Escape(a.Owner))
            .Append("\"}");
        return json.ToString();
    }
}
