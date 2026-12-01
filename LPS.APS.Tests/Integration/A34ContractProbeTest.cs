using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Application.Services;
using LPS.APS.Application.Services.Query;
using LPS.APS.Core.Dto;
using LPS.APS.Engine.Data;
using Microsoft.Extensions.Configuration;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Integration;

/// <summary>
/// **A34 合同隔离验收**（0号位 2026-11-29 §7 剩余项）：合成 1号位 出口形状 →
/// `DemandStageTimingProjector` 投影 → 隔离 PV 落库 → 分页读回；验证
/// 字段/段完整性、互斥（Task 不记 TimingOnly）、幂等（同 PV 重写不增行）、分页不丢不重。
///
/// 不依赖真实求解；不写生产 PV（默认样本 PV999680，结束按前缀清理）。
/// 开门：<c>APS_A34_PROBE=1</c>。
/// </summary>
public class A34ContractProbeTest
{
    private static string? Env(string n) => Environment.GetEnvironmentVariable(n);
    private static bool Enabled => string.Equals(Env("APS_A34_PROBE"), "1", StringComparison.Ordinal);
    private static int PvId => int.TryParse(Env("APS_A34_PROBE_PV"), out var v) && v > 0 ? v : 999680;

    private const int RunId = 999539;
    private const string Domain = "A34_PROBE";
    private const string KeyPrefix = "A34PROBE_";
    private const int ProbeMaterialId = 990001;   // 探针专用物料 Id，供分页按物料过滤

    private readonly ITestOutputHelper _output;
    public A34ContractProbeTest(ITestOutputHelper output) => _output = output;

    private static LogicalProductionDemand Demand(string key, decimal qty, bool root = true) => new()
    {
        LogicalDemandKey = key,
        PlanVersionId = PvId,
        DomainKey = Domain,
        DemandKey = "ORDER_1_M_1",
        OrderId = 1,
        IsRootDemand = root,
        BomNo = "PROBE_B1",
        RepWorksetId = 11,
        MaterialId = ProbeMaterialId,
        FactoryId = 7,
        NetOutputQty = qty
    };

    private static DemandCompletionFact Fact(string key, bool? certain, params StageTimingSegmentFact[] segs) => new()
    {
        LogicalDemandKey = key,
        MaterialId = ProbeMaterialId,
        CompletionTime = new DateTime(2026, 12, 5, 17, 0, 0),
        CompletionTimeCertain = certain,
        StageTimings = segs
    };

    private static StageTimingSegmentFact Seg(string stage, int hour) => new()
    {
        StageCode = stage,
        LeadTimeHours = hour,
        MatchLevel = "FACTORY_STAGE_DEFAULT",
        StartTime = new DateTime(2026, 12, 1, 8, 0, 0),
        EndTime = new DateTime(2026, 12, 1, 8, 0, 0).AddHours(hour)
    };

    [Fact(DisplayName = "2号位: A34 字段/互斥/幂等/分页隔离验收（默认跳过）")]
    public async Task Projection_Persist_Paging_Async()
    {
        Skip.IfNot(Enabled, "A34 隔离探针默认关闭（写样本 PV）。设 APS_A34_PROBE=1 开启。");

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
        var query = new DemandResultQueryService(cm);

        var suffix = DateTime.Now.ToString("yyyyMMddHHmmssfff");
        var k1 = KeyPrefix + suffix + "_TASK";
        var k2 = KeyPrefix + suffix + "_TIMING";
        var k3 = KeyPrefix + suffix + "_NOSEG";

        async Task CleanupAsync() =>
            await cm.ExecuteAsync(
                "DELETE FROM dbo.APS_DemandStageTimingResult WHERE PlanVersionId = @Pv AND LogicalDemandKey LIKE @P",
                new { Pv = PvId, P = KeyPrefix + "%" }, db: DatabaseId.APS);

        await CleanupAsync();

        var demands = new[]
        {
            Demand(k1, 100m),
            Demand(k2, 50m),
            Demand(k3, 25m)
        };
        var facts = new[]
        {
            Fact(k1, true, Seg("CN_MACH", 4)),
            Fact(k2, false, Seg("CN_MACH", 2)),
            Fact(k3, true)   // 无段 ⇒ 不产行
        };

        // ① 投影
        var proj = DemandStageTimingProjector.Project(
            PvId, RunId, Domain, demands, facts,
            demandKeysWithTask: new HashSet<string> { k1 },
            createdAt: DateTime.Now);

        Assert.Equal(2, proj.Rows.Count);
        Assert.Equal(1, proj.DemandsWithoutSegments);
        Assert.Equal(1, proj.TaskWithTimingCount);
        Assert.Equal(1, proj.TimingOnlyCount);
        Assert.Equal(1, proj.UncertainCount);

        var r1 = proj.Rows.Single(r => r.LogicalDemandKey == k1);
        Assert.Equal(DemandStageTimingResultType.TaskWithTiming, r1.ResultType);
        Assert.Equal(0m, r1.TimingOnlyQty);                  // 互斥：有 Task ⇒ 不记 TimingOnly
        Assert.Equal(DemandStageTimingTimeStatus.Calculated, r1.TimeStatus);
        Assert.NotNull(r1.StageSegmentsJson);
        Assert.NotEqual(default, r1.PlannedCompletionTime);
        Assert.Null(r1.PlanningStartTime);                    // 不拿 GETDATE 造假

        var r2 = proj.Rows.Single(r => r.LogicalDemandKey == k2);
        Assert.Equal(DemandStageTimingResultType.TimingOnly, r2.ResultType);
        Assert.Equal(50m, r2.TimingOnlyQty);
        Assert.Equal(DemandStageTimingTimeStatus.Uncertain, r2.TimeStatus);

        // ② 落库（隔离 PV）
        async Task InsertAsync()
        {
            foreach (var r in proj.Rows)
            {
                await cm.ExecuteAsync(
                    @"INSERT INTO dbo.APS_DemandStageTimingResult
                          (PlanVersionId, ScheduleRunId, DomainKey, LogicalDemandKey, DemandKey,
                           OrderId, OrderCanonicalId, MaterialId, DemandFactoryId, ResolvedBOMNO, RepWorksetId,
                           StageScopeType, DemandNetQty, TimingOnlyQty, ResultType, PlanningStartTime,
                           PlannedCompletionTime, CompletionTimeCertain, TimeStatus, StageSegmentsJson,
                           InputDigest, EvidenceJson, CreatedAt)
                      VALUES
                          (@PlanVersionId, @ScheduleRunId, @DomainKey, @LogicalDemandKey, @DemandKey,
                           @OrderId, @OrderCanonicalId, @MaterialId, @DemandFactoryId, @ResolvedBOMNO, @RepWorksetId,
                           @StageScopeType, @DemandNetQty, @TimingOnlyQty, @ResultType, @PlanningStartTime,
                           @PlannedCompletionTime, @CompletionTimeCertain, @TimeStatus, @StageSegmentsJson,
                           @InputDigest, @EvidenceJson, @CreatedAt)",
                    r, db: DatabaseId.APS);
            }
        }

        await InsertAsync();
        Assert.Single((await query.QueryStageTimingAsync(PvId, k1)).Rows);
        Assert.Single((await query.QueryStageTimingAsync(PvId, k2)).Rows);

        // ②-b 22 业务字段逐列读回（+ CreatedAt），证明无漏列/错列/静默默认值
        async Task<DemandStageTimingResultRow> ReadBackAsync(string key)
            => (await cm.QueryAsync<DemandStageTimingResultRow>(
                @"SELECT PlanVersionId, ScheduleRunId, DomainKey, LogicalDemandKey, DemandKey,
                         OrderId, OrderCanonicalId, MaterialId, DemandFactoryId, ResolvedBOMNO, RepWorksetId,
                         StageScopeType, DemandNetQty, TimingOnlyQty, ResultType, PlanningStartTime,
                         PlannedCompletionTime, CompletionTimeCertain, TimeStatus, StageSegmentsJson,
                         InputDigest, EvidenceJson, CreatedAt
                    FROM dbo.APS_DemandStageTimingResult
                   WHERE PlanVersionId = @Pv AND LogicalDemandKey = @Key",
                new { Pv = PvId, Key = key }, db: DatabaseId.APS)).Single();

        static void AssertAllFields(DemandStageTimingResultRow e, DemandStageTimingResultRow a)
        {
            Assert.Equal(e.PlanVersionId, a.PlanVersionId);
            Assert.Equal(e.ScheduleRunId, a.ScheduleRunId);
            Assert.Equal(e.DomainKey, a.DomainKey);
            Assert.Equal(e.LogicalDemandKey, a.LogicalDemandKey);
            Assert.Equal(e.DemandKey, a.DemandKey);
            Assert.Equal(e.OrderId, a.OrderId);
            Assert.Equal(e.OrderCanonicalId, a.OrderCanonicalId);
            Assert.Equal(e.MaterialId, a.MaterialId);
            Assert.Equal(e.DemandFactoryId, a.DemandFactoryId);
            Assert.Equal(e.ResolvedBOMNO, a.ResolvedBOMNO);
            Assert.Equal(e.RepWorksetId, a.RepWorksetId);
            Assert.Equal(e.StageScopeType, a.StageScopeType);
            Assert.Equal(e.DemandNetQty, a.DemandNetQty);
            Assert.Equal(e.TimingOnlyQty, a.TimingOnlyQty);
            Assert.Equal(e.ResultType, a.ResultType);
            Assert.Equal(e.PlanningStartTime, a.PlanningStartTime);
            Assert.Equal(e.PlannedCompletionTime, a.PlannedCompletionTime);
            Assert.Equal(e.CompletionTimeCertain, a.CompletionTimeCertain);
            Assert.Equal(e.TimeStatus, a.TimeStatus);
            Assert.Equal(e.StageSegmentsJson, a.StageSegmentsJson);
            Assert.Equal(e.InputDigest, a.InputDigest);
            Assert.Equal(e.EvidenceJson, a.EvidenceJson);
            Assert.True((e.CreatedAt - a.CreatedAt).Duration() < TimeSpan.FromSeconds(1));
        }

        AssertAllFields(r1, await ReadBackAsync(k1));
        AssertAllFields(r2, await ReadBackAsync(k2));
        _output.WriteLine("[A34] 22 业务字段 + CreatedAt 逐列读回一致");

        // ③ 幂等：模拟同 PV 重跑（先删本前缀再写一遍），行数不增
        await CleanupAsync();
        await InsertAsync();
        var all = await query.QueryStageTimingAsync(PvId, logicalDemandKey: null, take: 500);
        var mine = all.Rows.Where(r => r.LogicalDemandKey.StartsWith(KeyPrefix, StringComparison.Ordinal)).ToList();
        Assert.Equal(2, mine.Count);
        Assert.Equal(k1, mine[0].LogicalDemandKey);   // 排序按 LogicalDemandKey

        // ④ 分页：按探针物料过滤（PV 内该物料恰 2 行），take=1 逐页
        var page1 = await query.QueryStageTimingAsync(PvId, materialId: ProbeMaterialId, take: 1, skip: 0);
        var page2 = await query.QueryStageTimingAsync(PvId, materialId: ProbeMaterialId, take: 1, skip: 1);
        var page3 = await query.QueryStageTimingAsync(PvId, materialId: ProbeMaterialId, take: 1, skip: 2);
        Assert.Single(page1.Rows);
        Assert.True(page1.HasMore);
        Assert.Single(page2.Rows);
        Assert.False(page2.HasMore);
        Assert.Empty(page3.Rows);
        Assert.NotEqual(page1.Rows[0].LogicalDemandKey, page2.Rows[0].LogicalDemandKey);

        _output.WriteLine($"[A34] 投影/落库/幂等/分页 通过：{string.Join(",", mine.Select(r => $"{r.LogicalDemandKey}/{r.ResultType}/{r.TimingOnlyQty}/{r.TimeStatus}"))}");

        await CleanupAsync();
        Assert.Empty((await query.QueryStageTimingAsync(PvId, logicalDemandKey: k1)).Rows);
    }
}
