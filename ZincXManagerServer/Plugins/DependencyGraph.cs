using System; // 提供 StringComparer、StringComparison、StringSplitOptions
using System.Collections.Generic; // 提供 List、Dictionary、HashSet
using System.Globalization; // 提供 CultureInfo
using System.Text; // 提供 StringBuilder

namespace ZincXManagerServer.Plugins;

// 本文件只回答「谁排前面、谁不能加载」，判定结果只存内存，不得落盘。
// 依赖缺失的临时禁用靠每次启动重算恢复：缺就还是禁，补齐就是开的，所以这里一条记录都不许写文件。

/// <summary>图阶段的一条拒收记录：被拒的插件、错误码、给服主看的原因。</summary>
internal sealed class GraphReject
{
    /// <summary>记一条拒收。</summary>
    internal GraphReject(string id, string errorCode, string reason)
    {
        Id = id;
        ErrorCode = errorCode;
        Reason = reason;
    }

    /// <summary>
    /// 记一条「临时禁用」：前置缺失或版本不符都属这一类，它们不改包、不落盘，补齐前置后下次启动自动恢复。
    /// </summary>
    /// <param name="id">被禁用的插件 id。</param>
    /// <param name="errorCode">E111 或 E112。</param>
    /// <param name="reason">给服主看的原因，不带「临时禁用：」前缀。</param>
    /// <param name="upstreamId">前置 id。</param>
    /// <param name="upstreamVersion">前置的实际版本号，只有版本不符时给。</param>
    /// <param name="requiredVersion">requires 里写的范围，只有版本不符时给。</param>
    internal GraphReject(string id, string errorCode, string reason, string upstreamId, string? upstreamVersion, string? requiredVersion)
        : this(id, errorCode, reason)
    {
        UpstreamId = upstreamId;
        UpstreamVersion = upstreamVersion;
        RequiredVersion = requiredVersion;
        TemporarilyDisabled = true;
    }

    /// <summary>被拒的插件 id。</summary>
    internal string Id { get; }

    /// <summary>§11 的错误码。</summary>
    internal string ErrorCode { get; }

    /// <summary>给服主看的原因（环与缺失含逐字文案）。</summary>
    internal string Reason { get; }

    /// <summary>前置 id；只有「临时禁用」类有值。</summary>
    internal string? UpstreamId { get; }

    /// <summary>前置的实际版本号；只有版本不符有值。</summary>
    internal string? UpstreamVersion { get; }

    /// <summary>requires 里写的版本范围；只有版本不符有值。</summary>
    internal string? RequiredVersion { get; }

    /// <summary>true 表示临时禁用（缺前置 / 版本不符），false 表示整组拒（环、自依赖、重复声明等）。</summary>
    internal bool TemporarilyDisabled { get; }

    /// <summary>一行摘要，便于日志与测试断言。</summary>
    public override string ToString() => $"{Id} {ErrorCode} {Reason}";
}

/// <summary>图阶段的结果：可以按序加载的 id 列表 + 被拒的插件。</summary>
internal sealed class DependencyGraphResult
{
    /// <summary>装结果。</summary>
    internal DependencyGraphResult(IReadOnlyList<string> order, IReadOnlyList<GraphReject> rejects)
    {
        Order = order;
        Rejects = rejects;
    }

    /// <summary>拓扑序；被拒的插件不在里面。</summary>
    internal IReadOnlyList<string> Order { get; }

    /// <summary>被拒的插件，按检出顺序排列。</summary>
    internal IReadOnlyList<GraphReject> Rejects { get; }

    /// <summary>这个 id 是否被图阶段拒了。</summary>
    internal bool IsRejected(string id) => RejectOf(id) is not null;

    /// <summary>取某个 id 的拒收记录；没被拒返回 null。</summary>
    internal GraphReject? RejectOf(string id)
    {
        foreach (GraphReject reject in Rejects)
        {
            if (string.Equals(reject.Id, id, StringComparison.Ordinal)) return reject;
        }

        return null;
    }

    /// <summary>Order 一行可读形式，测试与日志用。</summary>
    internal string OrderText() => string.Join(" → ", Order);
}

/// <summary>
/// 图阶段：把过门的清单排成拓扑序，挑出依赖有问题的插件。
/// 检测顺序固定：自依赖 → 重复声明 → 缺失 → 范围不相交 → 环。
/// </summary>
internal static class DependencyGraph
{
    /// <summary>按 §9 排图：输入 N 个过门清单，输出拓扑序与被拒插件。</summary>
    internal static DependencyGraphResult Build(IReadOnlyList<PluginManifest> manifests)
    {
        Dictionary<string, PluginManifest> byId = new(StringComparer.Ordinal); // id → 清单
        List<GraphReject> rejects = new(); // 被拒插件，按检出顺序
        HashSet<string> rejected = new(StringComparer.Ordinal); // 已被拒的 id，快速判定

        foreach (PluginManifest manifest in manifests)
        {
            if (!byId.TryAdd(manifest.Id, manifest))
            {
                Reject(rejects, rejected, manifest.Id, PluginErrors.IdInvalid, $"同一个 id 出现两次：{manifest.Id}");
            }
        }

        foreach (PluginManifest manifest in manifests)
        {
            if (rejected.Contains(manifest.Id)) continue;
            if (RejectSelfOrDuplicate(manifest, rejects)) rejected.Add(manifest.Id);
        }

        foreach (PluginManifest manifest in manifests)
        {
            if (rejected.Contains(manifest.Id)) continue;
            if (RejectBrokenRequirement(manifest, byId, rejects)) rejected.Add(manifest.Id);
        }

        List<string> order = new(); // 拓扑序
        List<string> pending = new(); // 还没排上的 id
        foreach (PluginManifest manifest in manifests)
        {
            if (!rejected.Contains(manifest.Id)) pending.Add(manifest.Id);
        }

        Topological(order, pending, byId);
        if (pending.Count > 0) RejectRemaining(pending, byId, rejects, rejected);
        return new DependencyGraphResult(order, rejects);
    }

    /// <summary>第 1 步：自依赖（E113）与 requires 内重复声明（E114），与门 2 同一判定同一文案。</summary>
    private static bool RejectSelfOrDuplicate(PluginManifest manifest, List<GraphReject> rejects)
    {
        HashSet<string> seen = new(StringComparer.Ordinal); // 本包已点过的前置 id
        foreach (PluginRequirement requirement in manifest.Requires)
        {
            if (string.Equals(requirement.Id, manifest.Id, StringComparison.Ordinal))
            {
                rejects.Add(new GraphReject(manifest.Id, PluginErrors.DependencySelf, string.Format(CultureInfo.InvariantCulture, PluginErrors.SelfDependencyText, requirement.Id)));
                return true;
            }

            if (!seen.Add(requirement.Id))
            {
                rejects.Add(new GraphReject(manifest.Id, PluginErrors.DependencyDuplicate, string.Format(CultureInfo.InvariantCulture, PluginErrors.DuplicateRequiresText, requirement.Id)));
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 第 3、4 步：前置缺失（E111）或版本范围不含（E112），只报第一个坏掉的前置。
    /// 比较的是前置清单里的 version 字段 —— 插件自身版本是唯一版本概念，没有 api 世代号。
    /// </summary>
    private static bool RejectBrokenRequirement(PluginManifest manifest, Dictionary<string, PluginManifest> byId, List<GraphReject> rejects)
    {
        foreach (PluginRequirement requirement in manifest.Requires)
        {
            if (!byId.TryGetValue(requirement.Id, out PluginManifest? provider))
            {
                // 文案只留判定载荷，状态层拼上「临时禁用：」前缀即可
                rejects.Add(new GraphReject(manifest.Id, PluginErrors.DependencyMissing,
                    $"缺前置 {requirement.Id}", requirement.Id, null, null));
                return true;
            }

            if (!VersionRange.InRange(provider.Version, requirement.Version))
            {
                rejects.Add(new GraphReject(manifest.Id, PluginErrors.DependencyRange,
                    $"前置 {provider.Id} 版本 {provider.Version}，要求 {requirement.Version}",
                    provider.Id, provider.Version, requirement.Version));
                return true;
            }
        }

        return false;
    }

    /// <summary>Kahn 分层：同层按 id 字典序（Ordinal）追加，层与层串行推进。</summary>
    private static void Topological(List<string> order, List<string> pending, Dictionary<string, PluginManifest> byId)
    {
        HashSet<string> resolved = new(StringComparer.Ordinal); // 已排上的 id
        while (pending.Count > 0)
        {
            List<string> layer = new(); // 本层可排的 id
            foreach (string id in pending)
            {
                bool ready = true; // 前置是否全部排上了
                foreach (PluginRequirement requirement in byId[id].Requires)
                {
                    if (resolved.Contains(requirement.Id)) continue;
                    ready = false;
                    break;
                }

                if (ready) layer.Add(id);
            }

            if (layer.Count == 0) return; // 剩下的都卡住：交给环 / 级联判定
            layer.Sort(StringComparer.Ordinal);
            foreach (string id in layer)
            {
                order.Add(id);
                resolved.Add(id);
            }

            pending.RemoveAll(resolved.Contains);
        }
    }

    /// <summary>
    /// 排不上的三种情形：处在环里（E110）、上游已被拒（沿用上游错误码）、上游处于环里（沿用 E110）。
    /// 环文案按 §9 逐字两行。
    /// </summary>
    private static void RejectRemaining(List<string> pending, Dictionary<string, PluginManifest> byId, List<GraphReject> rejects, HashSet<string> rejected)
    {
        HashSet<string> inCycle = FindCycleNodes(pending, byId); // 真正处在环里的 id
        HashSet<string> handled = new(StringComparer.Ordinal); // 已落拒收记录的 id
        while (inCycle.Count > 0)
        {
            string start = Smallest(inCycle); // 环里最小 id 起头，保证路径稳定
            string path = BuildCyclePath(start, byId, inCycle); // 逐字用的 a → b → c → a
            int count = path.Split(" → ", StringSplitOptions.None).Length - 1; // 环上的插件个数
            string reason = $"拒绝加载：检测到循环依赖 {path}\n涉及的 {count} 个插件都不会被加载。请断开其中一条 requires。";
            foreach (string member in path.Split(" → ", StringSplitOptions.None))
            {
                if (!handled.Add(member)) continue;
                inCycle.Remove(member);
                rejects.Add(new GraphReject(member, PluginErrors.DependencyCycle, reason));
                rejected.Add(member);
            }
        }

        while (true)
        {
            bool progressed = false; // 这一轮有没有新增拒收
            foreach (string id in pending)
            {
                if (handled.Contains(id)) continue;
                GraphReject? upstream = FirstRejectedUpstream(byId[id], rejects); // 第一个不可用的前置
                if (upstream is null) continue;
                rejects.Add(new GraphReject(id, upstream.ErrorCode, $"上游不可用：{upstream.Id}（{upstream.ErrorCode}）"));
                rejected.Add(id);
                handled.Add(id);
                progressed = true;
            }

            if (!progressed) return;
        }
    }

    /// <summary>取这个插件第一个已被拒的前置。</summary>
    private static GraphReject? FirstRejectedUpstream(PluginManifest manifest, List<GraphReject> rejects)
    {
        foreach (PluginRequirement requirement in manifest.Requires)
        {
            foreach (GraphReject reject in rejects)
            {
                if (string.Equals(reject.Id, requirement.Id, StringComparison.Ordinal)) return reject;
            }
        }

        return null;
    }

    /// <summary>三色 DFS 找出所有处在本批依赖环里的节点（自环由门 2 先拦，这里只看长度 ≥2 的环）。</summary>
    private static HashSet<string> FindCycleNodes(List<string> pending, Dictionary<string, PluginManifest> byId)
    {
        HashSet<string> scope = new(pending, StringComparer.Ordinal); // 参与判定的 id
        Dictionary<string, int> color = new(StringComparer.Ordinal); // 0 未访 / 1 在栈上 / 2 已收
        HashSet<string> inCycle = new(StringComparer.Ordinal);
        foreach (string id in pending) color[id] = 0;
        foreach (string root in pending)
        {
            if (color[root] != 0) continue;
            List<string> stack = new() { root }; // 当前搜索路径
            List<int> cursor = new() { 0 }; // 每层已展开到第几个前置
            color[root] = 1;
            while (stack.Count > 0)
            {
                string current = stack[^1];
                IReadOnlyList<PluginRequirement> requires = byId[current].Requires;
                if (cursor[^1] >= requires.Count)
                {
                    color[current] = 2;
                    stack.RemoveAt(stack.Count - 1);
                    cursor.RemoveAt(cursor.Count - 1);
                    continue;
                }

                string next = requires[cursor[^1]].Id; // 下一个要展开的前置
                cursor[^1]++;
                if (!scope.Contains(next)) continue;
                if (color[next] == 1)
                {
                    for (int i = stack.Count - 1; i >= 0; i--)
                    {
                        inCycle.Add(stack[i]);
                        if (string.Equals(stack[i], next, StringComparison.Ordinal)) break;
                    }

                    continue;
                }

                if (color[next] == 2) continue;
                color[next] = 1;
                stack.Add(next);
                cursor.Add(0);
            }
        }

        return inCycle;
    }

    /// <summary>从 start 沿 requires 走回 start，拼出 a → b → c → a 形式的路径。</summary>
    private static string BuildCyclePath(string start, Dictionary<string, PluginManifest> byId, HashSet<string> inCycle)
    {
        StringBuilder path = new(start); // 逐字路径
        HashSet<string> visited = new(StringComparer.Ordinal) { start };
        string current = start;
        while (true)
        {
            string next = string.Empty; // 下一个环节点
            foreach (PluginRequirement requirement in byId[current].Requires)
            {
                if (!inCycle.Contains(requirement.Id)) continue;
                if (string.Equals(requirement.Id, start, StringComparison.Ordinal))
                {
                    next = start;
                    break;
                }

                if (visited.Contains(requirement.Id)) continue;
                if (next.Length == 0 || string.CompareOrdinal(requirement.Id, next) < 0) next = requirement.Id;
            }

            if (next.Length == 0) return path.ToString();
            path.Append(" → ").Append(next);
            if (string.Equals(next, start, StringComparison.Ordinal)) return path.ToString();
            visited.Add(next);
            current = next;
        }
    }

    /// <summary>取字典序最小的 id（Ordinal）。</summary>
    private static string Smallest(HashSet<string> ids)
    {
        string smallest = string.Empty; // 当前最小
        foreach (string id in ids)
        {
            if (smallest.Length == 0 || string.CompareOrdinal(id, smallest) < 0) smallest = id;
        }

        return smallest;
    }

    /// <summary>记一条拒收并登记已拒集合。</summary>
    private static void Reject(List<GraphReject> rejects, HashSet<string> rejected, string id, string errorCode, string reason)
    {
        rejects.Add(new GraphReject(id, errorCode, reason));
        rejected.Add(id);
    }
}
