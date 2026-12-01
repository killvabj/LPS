using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DemandSupplyHardLock = LPS.APS.Core.Entities.APS.DemandSupplyHardLock;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Interfaces;
using LPS.APS.Engine.Data;
using LPS.APS.Engine.Repositories.Pegging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Integration;

/// <summary>
/// **DEMAND_PROTECTION 锁生命周期隔离探针**（0号位 2026-11-29 §1：先隔离验实际 Allocation 与锁生命周期）。
///
/// 只写**隔离样本 PV**（默认 PV999680，本方复跑产生的弃用 PVR），结束时按 DemandKey 前缀清理；
/// 不碰任何正式 PV、不改供给池、不参与排程判定。
///
/// 验证：①批量写入 ACTIVE → ②按 PV 读回 → ③按 SupplyKey 读回 → ④释放为 RELEASED（带时间）
/// → ⑤同键重复写入**不报错**（证明幂等必须由代码管，DB 无唯一键）→ ⑥清理归零。
///
/// 开门：<c>APS_LOCK_PROBE=1</c>；PV 可用 <c>APS_LOCK_PROBE_PV</c> 覆盖。
/// </summary>
public class DemandProtectionLockLifecycleProbeTest
{
    private static string? Env(string n) => Environment.GetEnvironmentVariable(n);
    private static bool Enabled => string.Equals(Env("APS_LOCK_PROBE"), "1", StringComparison.Ordinal);
    private static int PvId => int.TryParse(Env("APS_LOCK_PROBE_PV"), out var v) && v > 0 ? v : 999680;
    private const string DemandPrefix = "ORDER_LOCKPROBE_";
    private const string SupplyPrefix = "LOCKPROBE_SUP_";

    private readonly ITestOutputHelper _output;
    public DemandProtectionLockLifecycleProbeTest(ITestOutputHelper output) => _output = output;

    [Fact(DisplayName = "2号位: DEMAND_PROTECTION 锁生命周期隔离探针（默认跳过）")]
    public async Task RunProbeAsync()
    {
        Skip.IfNot(Enabled, "锁生命周期探针默认关闭（写样本 PV）。设 APS_LOCK_PROBE=1 开启。");

        var configuration = new ConfigurationBuilder()
            .SetBasePath(System.IO.Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.Test.json", optional: false)
            .AddJsonFile("appsettings.Test.Local.json", optional: true)
            .Build();

        var cm = new DatabaseConnectionManager(
            Microsoft.Extensions.Options.Options.Create(new LPS.APS.Engine.Configuration.DatabaseOptions
            {
                APS = new LPS.APS.Engine.Configuration.DatabaseConnectionOptions
                { ConnectionString = configuration["Database:APS:ConnectionString"]! },
                ODS = new LPS.APS.Engine.Configuration.DatabaseConnectionOptions
                { ConnectionString = configuration["Database:ODS:ConnectionString"]! },
                Auth = new LPS.APS.Engine.Configuration.DatabaseConnectionOptions
                { ConnectionString = configuration["Database:Auth:ConnectionString"]! }
            }));
        var repo = new DemandSupplyHardLockRepository(cm, NullLogger<DemandSupplyHardLockRepository>.Instance);

        var now = DateTime.Now;
        var k1 = DemandPrefix + now.ToString("yyyyMMddHHmmssfff") + "_A";
        var k2 = DemandPrefix + now.ToString("yyyyMMddHHmmssfff") + "_B";
        var s1 = SupplyPrefix + "S1";
        var s2 = SupplyPrefix + "S2";

        async Task CleanupAsync() =>
            await cm.ExecuteAsync(
                "DELETE FROM DemandSupplyHardLock WHERE DemandKey LIKE @P",
                new { P = DemandPrefix + "%" }, db: DatabaseId.APS);

        await CleanupAsync();

        DemandSupplyHardLock L(string demandKey, string supplyKey, decimal qty) => new()
        {
            LockType = "DEMAND_PROTECTION",
            DemandType = "ORDER",
            DemandKey = demandKey,
            SupplyType = "INVENTORY",
            SupplyKey = supplyKey,
            LockedQty = qty,
            SourcePlanVersionId = PvId,
            Status = "ACTIVE",
            CreatedAt = now,
            CreatedBy = "2pos-probe"
        };

        // ① 写入
        var inserted = await repo.BulkInsertAsync(new[] { L(k1, s1, 5m), L(k2, s2, 7m) });
        _output.WriteLine($"[LOCK] 写入 {inserted} 行（PV={PvId}）");

        // ② 按 PV 读回
        var byPv = (await repo.GetLocksBySourcePlanVersionAsync(PvId))
            .Where(x => x.DemandKey.StartsWith(DemandPrefix, StringComparison.Ordinal)).ToList();
        _output.WriteLine($"[LOCK] 按PV读回 {byPv.Count} 行：" +
            string.Join("; ", byPv.Select(x => $"{x.DemandKey}/{x.SupplyKey}/{x.LockedQty}/{x.Status}")));

        // ③ 按 SupplyKey 读活跃
        var active1 = (await repo.GetActiveLocksOnSupplyAsync(s1)).ToList();

        // ④ 释放
        var released = await repo.ReleaseLocksAsync(byPv.Select(x => x.Id), "2pos-probe", "lifecycle-probe");
        var afterRelease = (await repo.GetLocksBySourcePlanVersionAsync(PvId))
            .Where(x => x.DemandKey.StartsWith(DemandPrefix, StringComparison.Ordinal)).ToList();
        _output.WriteLine($"[LOCK] 释放 {released} 行 → " +
            string.Join("; ", afterRelease.Select(x => $"{x.DemandKey}/{x.Status}/{x.ReleasedAt:HH:mm:ss}")));

        // ⑤ 同键重复写入（DB 无唯一键 ⇒ 不报错；证明幂等必须代码管）
        var reinserted = await repo.BulkInsertAsync(new[] { L(k1, s1, 5m) });
        var activeDup = (await repo.GetActiveLocksOnSupplyAsync(s1)).ToList();
        _output.WriteLine($"[LOCK] 同键重插 {reinserted} 行；该供给现有 ACTIVE={activeDup.Count} 行" +
            "（>0 说明 DB 允许并存 ⇒ 生产侧必须按 (DemandKey,SupplyKey) 先查后插）");

        // ⑥ 清理
        await CleanupAsync();
        var leftover = (await repo.GetLocksBySourcePlanVersionAsync(PvId))
            .Count(x => x.DemandKey.StartsWith(DemandPrefix, StringComparison.Ordinal));
        _output.WriteLine($"[LOCK] 清理后残留 {leftover} 行");

        Assert.Equal(2, byPv.Count);
        Assert.All(byPv, x => Assert.Equal("ACTIVE", x.Status));
        Assert.Single(active1);
        Assert.Equal(5m, active1[0].LockedQty);
        Assert.Equal(2, released);
        Assert.All(afterRelease, x => Assert.Equal("RELEASED", x.Status));
        Assert.All(afterRelease, x => Assert.NotNull(x.ReleasedAt));
        Assert.Equal(1, reinserted);
        Assert.Equal(1, activeDup.Count);
        Assert.Equal(0, leftover);
    }

    /// <summary>
    /// **生产落库内核的幂等探针**：同一 (SupplyKey, DemandKey) 在同一 PV 上重跑 ⇒
    /// 第二次必须 **UPDATE** 而非再 INSERT（0号位 2026-11-29 §1「不得重复扣同一份额」；
    /// T03「重复运行与失败回滚须可证明」）。被测对象＝生产同一份
    /// `PeggingOrchestrator.PersistDemandProtectionLocksCoreAsync`，不是模拟。
    /// </summary>
    [Fact(DisplayName = "2号位: DEMAND_PROTECTION 落库内核幂等（同PV重跑不叠加，默认跳过）")]
    public async Task PersistCore_RerunOnSamePv_UpdatesInsteadOfStackingAsync()
    {
        Skip.IfNot(Enabled, "锁幂等探针默认关闭（写样本 PV）。设 APS_LOCK_PROBE=1 开启。");

        var configuration = new ConfigurationBuilder()
            .SetBasePath(System.IO.Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.Test.json", optional: false)
            .AddJsonFile("appsettings.Test.Local.json", optional: true)
            .Build();

        var cm = new DatabaseConnectionManager(
            Microsoft.Extensions.Options.Options.Create(new LPS.APS.Engine.Configuration.DatabaseOptions
            {
                APS = new LPS.APS.Engine.Configuration.DatabaseConnectionOptions
                { ConnectionString = configuration["Database:APS:ConnectionString"]! },
                ODS = new LPS.APS.Engine.Configuration.DatabaseConnectionOptions
                { ConnectionString = configuration["Database:ODS:ConnectionString"]! },
                Auth = new LPS.APS.Engine.Configuration.DatabaseConnectionOptions
                { ConnectionString = configuration["Database:Auth:ConnectionString"]! }
            }));

        var now = DateTime.Now;
        var demandKey = DemandPrefix + now.ToString("yyyyMMddHHmmssfff") + "_IDEM";
        var supplyKey = SupplyPrefix + "IDEM";

        async Task CleanupAsync() =>
            await cm.ExecuteAsync(
                "DELETE FROM DemandSupplyHardLock WHERE DemandKey LIKE @P",
                new { P = DemandPrefix + "%" }, db: DatabaseId.APS);

        await CleanupAsync();

        DemandProtectionLockDraft D(decimal qty) => new(
            SupplyKey: supplyKey, DemandKey: demandKey, DemandType: "ORDER", OrderId: 1,
            LockedQty: qty, LockType: "DEMAND_PROTECTION", SupplyType: "INVENTORY",
            SourceAllocationSequence: 100);

        // 第 1 轮：INSERT
        var r1 = await cm.ExecuteInTransactionAsync(async (conn, tx) =>
            await PeggingOrchestrator.PersistDemandProtectionLocksCoreAsync(
                conn, tx, PvId, new[] { D(5m) }, now, NullLogger.Instance, CancellationToken.None),
            db: DatabaseId.APS);

        // 第 2 轮（同 PV）：必须 UPDATE，不新增
        var r2 = await cm.ExecuteInTransactionAsync(async (conn, tx) =>
            await PeggingOrchestrator.PersistDemandProtectionLocksCoreAsync(
                conn, tx, PvId, new[] { D(8m) }, now, NullLogger.Instance, CancellationToken.None),
            db: DatabaseId.APS);

        var rows = (await cm.QueryAsync<DemandSupplyHardLock>(
            @"SELECT * FROM DemandSupplyHardLock
               WHERE Status = N'ACTIVE' AND DemandKey = @K",
            new { K = demandKey }, db: DatabaseId.APS)).ToList();

        _output.WriteLine($"[LOCK-IDEM] 第1轮 Inserted={r1.Inserted}/Updated={r1.Updated}；" +
                          $"第2轮 Inserted={r2.Inserted}/Updated={r2.Updated}；ACTIVE 行数={rows.Count}，" +
                          $"LockedQty={string.Join("/", rows.Select(x => x.LockedQty))}，PV={string.Join("/", rows.Select(x => x.SourcePlanVersionId))}");

        try
        {
            Assert.Equal(1, r1.Inserted);
            Assert.Equal(0, r2.Inserted);
            Assert.Equal(1, r2.Updated);
            Assert.Single(rows);
            Assert.Equal(8m, rows[0].LockedQty);
            Assert.Equal(PvId, rows[0].SourcePlanVersionId);
            Assert.Equal("DEMAND_PROTECTION", rows[0].LockType);
            Assert.Equal("INVENTORY", rows[0].SupplyType);
        }
        finally
        {
            await CleanupAsync();
        }
    }
}
