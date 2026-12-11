using System;
using System.Collections.Generic;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// **P5 硬校验内部累计计时**（2026-12-10）。
///
/// <para>用法：在待测循环体首行 <c>using var _t = Phase5ValidateProfiler.Enter("MaterialTiming");</c>。
/// 每次迭代累加耗时，供诊断输出（`LastBreakdown`）。</para>
///
/// <para>纯观测：无 I/O、无行为影响；计时本身为两次 <c>GetTimestamp</c>（纳秒级）。</para>
/// </summary>
internal static class Phase5ValidateProfiler
{
    internal static readonly Dictionary<string, double> LastBreakdown = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    /// <summary>
    /// 清空累计。
    /// <para>2026-12-11：**必须持锁**。并行单测里 A 测试 `Reset` 的同时 B 测试的 `Scope.Dispose`
    /// 仍在写 ⇒ 裸 `Clear()` 会与写入竞争，实测抛
    /// `Operations that change non-concurrent collections must have exclusive access`。</para>
    /// </summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            LastBreakdown.Clear();
        }
    }

    /// <summary>持锁拷贝一份，供诊断打印（直接枚举 `LastBreakdown` 会与并行写入竞争）。</summary>
    internal static Dictionary<string, double> Snapshot()
    {
        lock (Gate)
        {
            return new Dictionary<string, double>(LastBreakdown, StringComparer.Ordinal);
        }
    }

    internal static Scope Enter(string key) => new(key);

    internal readonly struct Scope : IDisposable
    {
        private readonly string _key;
        private readonly long _start;

        internal Scope(string key)
        {
            _key = key;
            _start = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            var ms = (System.Diagnostics.Stopwatch.GetTimestamp() - _start)
                     * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            lock (Gate)
            {
                LastBreakdown.TryGetValue(_key, out var cur);
                LastBreakdown[_key] = cur + ms;
            }
        }
    }
}
