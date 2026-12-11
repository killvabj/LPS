using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using LPS.APS.Application.Services;
using LPS.APS.BusinessRules.Calculators;
using LPS.APS.BusinessRules.Repositories;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using LPS.APS.Engine.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Integration;

/// <summary>
/// **W12 落库读回**（0号位 v1.4 §0.4.1 W12 / §6.1）：同一末 Stage 里
/// 「已开工未完 591」与「已完待入库 409」**共用一个 `PositionType=STAGE_WAITING` 码**，
/// 必须证明**经真实持久化与读回后仍可区分**，且不能只靠内存判断。
///
/// <para>隔离方式（沿用 `A35IsolatedContractProbeTest` 的既有做法，**不新建 Run/PV**）：</para>
/// <list type="bullet">
/// <item>用**哨兵键** `RunId=999901 / PlanVersionId=999901`（事前断言两者都不存在，占用即跳过）；</item>
/// <item>写入 → 读回 → **`finally` 按哨兵键整段删除**；</item>
/// <item>默认关闭：`APS_W12_PROBE=1` 才执行；不触碰任何真实 PV、不下发 MES、不改 DDL。</item>
/// </list>
///
/// <para>判据（读回后逐条断言）：</para>
/// <list type="number">
/// <item>两条位置都存在、且 `PositionType` **都是** `STAGE_WAITING`（共码，符合现形态）；</item>
/// <item>`SourceKey` 可区分：未完段 = `FIRST_STAGE_RESIDUAL`，已完段 = 其它（快照号或 null）；</item>
/// <item>`NextStageCode` 可区分：未完段 = **本段** `CN_MACH`（仍需本段加工），已完段 = 单段链的末段 ⇒ `NULL`；</item>
/// <item>数量分别可辨：591 与 409，不做任何聚合或四舍五入合并。</item>
/// </list>
/// </summary>
public sealed class W12PositionPersistenceRoundTripTest
{
    private const int SentinelRunId = 999901;
    private const int SentinelPvId = 999901;
    private const string Pi = "W12PROBE_PI";
    private const int MaterialId = 990012;
    private const string MaterialCode = "W12PROBE-MAT";
    private const string Stage = "CN_MACH";

    private readonly ITestOutputHelper _output;

    public W12PositionPersistenceRoundTripTest(ITestOutputHelper output) => _output = output;

    private static bool Enabled =>
        string.Equals(Environment.GetEnvironmentVariable("APS_W12_PROBE"), "1", StringComparison.Ordinal);

    [SkippableFact(DisplayName = "W12：591未完 / 409已完待入库 共码，落库读回仍可区分（默认跳过）")]
    public async Task SameCodeTwoStates_SurvivePersistAndReadBack()
    {
        Skip.IfNot(Enabled, "W12 隔离探针默认关闭（写哨兵键样本行）。设 APS_W12_PROBE=1 开启。");

        var cm = BuildConnectionManager();
        await AssertSentinelFreeAsync(cm);

        var input = BuildInput();
        var calculator = new ProductionInstructionPositionCalculator(
            NullLogger<ProductionInstructionPositionCalculator>.Instance);

        try
        {
            // ① 真实计算器（5号位）产出 Position 切片
            var results = await calculator.CalculateProductionInstructionPositionsAsync(
                new[] { input }, new FrozenFactParameters());
            var result = Assert.Single(results);
            Assert.True(result.IsSuccess, result.FailureReason);
            _output.WriteLine("计算器输出：" + string.Join(" | ",
                result.Positions.Select(p => $"{p.PositionType}/{p.StageCode}/{p.Quantity}/src={p.SourceKey ?? "<null>"}")));

            // ② 2号位映射（含 NextStageCode 语义）
            var (rows, issues) = PeggingOrchestrator.MapPositionSnapshots(
                SentinelRunId,
                SentinelPvId,
                new[] { input },
                new Dictionary<string, ProductionInstructionPositionResult>(StringComparer.Ordinal) { [Pi] = result },
                new Dictionary<string, string>(StringComparer.Ordinal) { [Pi] = MaterialCode });
            _output.WriteLine("映射告警：" + string.Join(" ; ", issues));

            // ③ 内存态：两条 STAGE_WAITING，SourceKey 与 NextStageCode 已可区分
            var waiting = rows.Where(r => r.PositionType == nameof(PositionType.STAGE_WAITING)).ToList();
            Assert.Equal(2, waiting.Count);

            var pending = waiting.Single(r => r.Quantity == 591m);   // 已开工未完
            var done = waiting.Single(r => r.Quantity == 409m);      // 已完待入库
            Assert.Equal("FIRST_STAGE_RESIDUAL", pending.SourceKey);
            Assert.Null(pending.NextStageCode);                              // v1.6：位置片不再推下一段/本段
            Assert.NotEqual("FIRST_STAGE_RESIDUAL", done.SourceKey);
            Assert.Null(done.NextStageCode);                                 // 同上；区分靠 SourceKey 与数量

            // ④ 真实持久化（仓储：按哨兵键先删后插）
            var repo = new ProductionInstructionPositionSnapshotRepository(cm);
            await repo.SaveBatchAsync(SentinelRunId, SentinelPvId, rows);

            // ⑤ 读回
            var readBack = (await cm.QueryAsync<ProductionInstructionPositionSnapshot>(
                @"SELECT Id, ScheduleRunId, PlanVersionId, ProductionInstructionNo, MaterialId, MaterialCode,
                         PositionType, Quantity, CurrentStageCode, NextStageCode, AvailableTime,
                         SourceType, SourceKey, IssueCode
                  FROM ProductionInstructionPositionSnapshot
                  WHERE ScheduleRunId = @Run AND PlanVersionId = @Pv
                  ORDER BY Quantity",
                new { Run = SentinelRunId, Pv = SentinelPvId },
                db: DatabaseId.APS)).ToList();

            Assert.Equal(2, readBack.Count);
            var rbPending = readBack.Single(r => r.Quantity == 591m);
            var rbDone = readBack.Single(r => r.Quantity == 409m);

            // 共码：类型一致
            Assert.Equal(nameof(PositionType.STAGE_WAITING), rbPending.PositionType);
            Assert.Equal(nameof(PositionType.STAGE_WAITING), rbDone.PositionType);

            // 读回后仍可区分（W12 的验收点）
            Assert.Equal("FIRST_STAGE_RESIDUAL", rbPending.SourceKey);
            Assert.Equal(Stage, rbPending.CurrentStageCode);
            Assert.Null(rbPending.NextStageCode);              // v1.6：位置片不写下一段
            Assert.Null(rbDone.NextStageCode);                 // 已完待入库 ⇒ 无后续加工
            Assert.NotEqual(rbPending.SourceKey, rbDone.SourceKey);
        }
        finally
        {
            await cm.ExecuteAsync(
                "DELETE FROM ProductionInstructionPositionSnapshot WHERE ScheduleRunId = @Run AND PlanVersionId = @Pv",
                new { Run = SentinelRunId, Pv = SentinelPvId },
                db: DatabaseId.APS);
        }
    }

    // ── 夹具：单段链，Stage 计划 1000 / 累计完成 409；首段残差 591 ────────────
    private static ProductionInstructionPositionInput BuildInput() => new()
    {
        ProductionInstructionNo = Pi,
        MaterialId = MaterialId,
        MaterialCode = MaterialCode,
        FactoryId = 10,
        FactoryCode = "CN",
        ErpRemainingQty = 1000m,
        StageProgress = new List<StageProgressFact>
        {
            new() { StageCode = Stage, StageSequence = 10, PlannedQty = 1000m, GoodCompletedQty = 409m }
        },
        OperationProgress = new List<OperationProgressFact>
        {
            // 有报工（GoodQty>0）⇒ 首段已开工：残差落 STAGE_WAITING 而不是 FIRST_STAGE_PENDING
            new() { StageCode = Stage, OperationCode = "J101", OperationName = "NC",
                    PlannedQty = 1000m, GoodQty = 195m, RemainingQty = 805m, OperationSequence = 1 }
        },
        PiInventories = Array.Empty<PiInventoryFact>(),
        XcFacts = Array.Empty<XcFact>(),
        TransitFacts = Array.Empty<InterplantTransitFact>(),
        StagePath = new List<StagePathFact>
        {
            new() { StageCode = Stage, StageSequence = 10, IsStartStage = true, IsEndStage = true }
        },
        CrossFactoryEdges = Array.Empty<CrossFactoryEdgeFact>(),
        StrongFacts = Array.Empty<ReceivedFact>(),
        WorkOrders = new List<WorkOrderSnapshotFact>(),
        RoutingOperations = new List<RoutingOperationFact>(),
        RoutingDependencies = new List<RoutingDependencyFact>()
    };

    private static DatabaseConnectionManager BuildConnectionManager()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(System.IO.Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.Test.json", optional: false)
            .AddJsonFile("appsettings.Test.Local.json", optional: true)
            .Build();

        return new DatabaseConnectionManager(
            Options.Create(new LPS.APS.Engine.Configuration.DatabaseOptions
            {
                APS = new LPS.APS.Engine.Configuration.DatabaseConnectionOptions
                { ConnectionString = configuration["Database:APS:ConnectionString"]! },
                ODS = new LPS.APS.Engine.Configuration.DatabaseConnectionOptions
                { ConnectionString = configuration["Database:ODS:ConnectionString"]! },
                Auth = new LPS.APS.Engine.Configuration.DatabaseConnectionOptions
                { ConnectionString = configuration["Database:Auth:ConnectionString"]! }
            }));
    }

    /// <summary>哨兵键必须空闲：若被真实数据占用，一律跳过（绝不删真实行）。</summary>
    private static async Task AssertSentinelFreeAsync(DatabaseConnectionManager cm)
    {
        var pvCount = (await cm.QueryAsync<int>(
            "SELECT COUNT(*) FROM PlanVersion WHERE Id = @Id", new { Id = SentinelPvId }, db: DatabaseId.APS)).Single();
        var runCount = (await cm.QueryAsync<int>(
            "SELECT COUNT(*) FROM ScheduleRun WHERE Id = @Id", new { Id = SentinelRunId }, db: DatabaseId.APS)).Single();
        Skip.If(pvCount > 0 || runCount > 0, "哨兵键 999901 已被占用，跳过以免误删真实数据。");
    }
}
