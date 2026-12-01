using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Application.Services;
using LPS.APS.Application.Services.Query;
using LPS.APS.Core.Dto;
using LPS.APS.Engine.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Integration;

/// <summary>
/// **A35 最小隔离真实合同探针**（0号位 2026-11-29 §7：无自然 CONFLICT 也要能用正反例验
/// 投影 → 持久化 → Query 读回；不造生产坏数据）。
///
/// 用合成的一条 CONFLICT 绑定（真实 DTO 形状）走完整链路；结束按前缀清理。
/// 默认跳过；开门：<c>APS_A35_PROBE=1</c>，样本 PV 可用 <c>APS_A35_PROBE_PV</c> 覆盖（默认 999680）。
/// </summary>
public class A35IsolatedContractProbeTest
{
    private static string? Env(string n) => Environment.GetEnvironmentVariable(n);
    private static bool Enabled => string.Equals(Env("APS_A35_PROBE"), "1", StringComparison.Ordinal);
    private static int PvId => int.TryParse(Env("APS_A35_PROBE_PV"), out var v) && v > 0 ? v : 999680;
    private const int RunId = 999539;
    private const string Domain = "A35_PROBE";
    private const string KeyPrefix = "A35PROBE_";
    private const int ProbeMaterialId = 990002;   // 探针专用物料，供分页过滤

    private readonly ITestOutputHelper _output;
    public A35IsolatedContractProbeTest(ITestOutputHelper output) => _output = output;

    [Fact(DisplayName = "2号位: A35 投影→持久化→Query 正反例（默认跳过）")]
    public async Task Projection_Persist_Query_RoundTripAsync()
    {
        Skip.IfNot(Enabled, "A35 隔离探针默认关闭（写样本 PV）。设 APS_A35_PROBE=1 开启。");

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

        var key = KeyPrefix + DateTime.Now.ToString("yyyyMMddHHmmssfff");
        var now = DateTime.Now;

        async Task CleanupAsync() =>
            await cm.ExecuteAsync(
                "DELETE FROM dbo.APS_DemandScheduleTechnicalIssue WHERE PlanVersionId = @Pv AND LogicalDemandKey LIKE @P",
                new { Pv = PvId, P = KeyPrefix + "%" }, db: DatabaseId.APS);

        await CleanupAsync();

        // ── 输入：真实 DTO 形状，一条 CONFLICT ─────────────────────────────
        var demand = new LogicalProductionDemand
        {
            LogicalDemandKey = key,
            PlanVersionId = PvId,
            DomainKey = Domain,
            DemandKey = "ORDER_1_M_1",
            OrderId = 1,
            IsRootDemand = true,
            BomNo = "PROBE_B1",
            RepWorksetId = 11,
            MaterialId = ProbeMaterialId,
            NetOutputQty = 100m,
            StartStageCode = "TJ_MACH"
        };
        var binding = new DemandStageChainBinding
        {
            LogicalDemandKey = key,
            BindingKey = "ROOT|PROBE_B1|11",
            ChainRefId = "ROOT:~PA~11~PROBE_B1",
            Status = StageChainBindingStatus.Conflict,
            StageScopeType = "ROOT",
            ResolvedBOMNO = "PROBE_B1",
            RepWorksetId = 11,
            CandidateChainSignatures = new[] { "10:A|20:B", "10:A|20:C" },
            CandidateChainCount = 2
        };

        // ── ① 投影（正例）────────────────────────────────────────────────
        var result = DemandTechnicalIssueProjector.Project(
            PvId, RunId, Domain, new[] { demand }, new[] { binding }, now);
        Assert.Single(result.Rows);
        var row = result.Rows[0];
        Assert.Equal(key, row.LogicalDemandKey);
        Assert.Equal(DemandScheduleIssueCode.StageChainIdentityAmbiguous, row.IssueCode);
        Assert.Equal("ERROR", row.Severity);
        Assert.Equal(DemandScheduleIssueStatus.Detected, row.IssueStatus);
        Assert.Contains("10:A|20:B", row.EvidenceJson);
        _output.WriteLine($"[A35] 投影 1 行：{row.IssueCode}/{row.Severity}/{row.IssueStatus}");

        // ── ② 持久化（与生产同表同列；Id 自增）────────────────────────────
        await cm.ExecuteAsync(
            @"INSERT INTO dbo.APS_DemandScheduleTechnicalIssue
                  (PlanVersionId, ScheduleRunId, DomainKey, LogicalDemandKey, BindingKey, DemandKey,
                   OrderId, MaterialId, StageScopeType, ResolvedBOMNO, RepWorksetId,
                   IssueCode, Severity, IssueStatus, EvidenceJson, CreatedAt)
              VALUES
                  (@PlanVersionId, @ScheduleRunId, @DomainKey, @LogicalDemandKey, @BindingKey, @DemandKey,
                   @OrderId, @MaterialId, @StageScopeType, @ResolvedBOMNO, @RepWorksetId,
                   @IssueCode, @Severity, @IssueStatus, @EvidenceJson, @CreatedAt)",
            row, db: DatabaseId.APS);
        _output.WriteLine("[A35] 持久化 1 行");

        // ── ③ Query 读回（走生产读侧服务）──────────────────────────────────
        var page = await query.QueryTechnicalIssuesAsync(PvId, key);
        var read = page.Rows.Single();
        Assert.Equal(DemandScheduleIssueCode.StageChainIdentityAmbiguous, read.IssueCode);
        Assert.Equal("ROOT|PROBE_B1|11", read.BindingKey);
        Assert.Equal("ERROR", read.Severity);
        Assert.Equal(DemandScheduleIssueStatus.Detected, read.IssueStatus);
        Assert.Contains("10:A|20:C", read.EvidenceJson);
        // ── ③-b 17 列逐列读回（15 业务 + Id + CreatedAt；Id 由查询忽略）──────────
        var raw = (await cm.QueryAsync<DemandScheduleTechnicalIssueRow>(
            @"SELECT PlanVersionId, ScheduleRunId, DomainKey, LogicalDemandKey, BindingKey, DemandKey,
                     OrderId, MaterialId, StageScopeType, ResolvedBOMNO, RepWorksetId,
                     IssueCode, Severity, IssueStatus, EvidenceJson, CreatedAt
                FROM dbo.APS_DemandScheduleTechnicalIssue
               WHERE PlanVersionId = @Pv AND LogicalDemandKey = @Key",
            new { Pv = PvId, Key = key }, db: DatabaseId.APS)).Single();
        Assert.Equal(row.PlanVersionId, raw.PlanVersionId);
        Assert.Equal(row.ScheduleRunId, raw.ScheduleRunId);
        Assert.Equal(row.DomainKey, raw.DomainKey);
        Assert.Equal(row.LogicalDemandKey, raw.LogicalDemandKey);
        Assert.Equal(row.BindingKey, raw.BindingKey);
        Assert.Equal(row.DemandKey, raw.DemandKey);
        Assert.Equal(row.OrderId, raw.OrderId);
        Assert.Equal(row.MaterialId, raw.MaterialId);
        Assert.Equal(row.StageScopeType, raw.StageScopeType);
        Assert.Equal(row.ResolvedBOMNO, raw.ResolvedBOMNO);
        Assert.Equal(row.RepWorksetId, raw.RepWorksetId);
        Assert.Equal(row.IssueCode, raw.IssueCode);
        Assert.Equal(row.Severity, raw.Severity);
        Assert.Equal(row.IssueStatus, raw.IssueStatus);
        Assert.Equal(row.EvidenceJson, raw.EvidenceJson);
        Assert.True((row.CreatedAt - raw.CreatedAt).Duration() < TimeSpan.FromSeconds(1));
        _output.WriteLine("[A35] 17 列逐列读回一致");

        // ── ③-c 第二条（同物料、不同需求/绑定）用于分页 ─────────────────────
        var key2 = key + "_B";
        var demand2 = new LogicalProductionDemand
        {
            LogicalDemandKey = key2,
            PlanVersionId = PvId,
            DomainKey = Domain,
            DemandKey = "ORDER_2_M_1",
            OrderId = 2,
            IsRootDemand = true,
            BomNo = "PROBE_B1",
            RepWorksetId = 11,
            MaterialId = ProbeMaterialId,
            NetOutputQty = 50m,
            StartStageCode = "TJ_MACH"
        };
        var binding2 = new DemandStageChainBinding
        {
            LogicalDemandKey = key2,
            BindingKey = "ROOT|PROBE_B1|12",
            ChainRefId = "ROOT:~PA~12~PROBE_B1",
            Status = StageChainBindingStatus.Conflict,
            StageScopeType = "ROOT",
            ResolvedBOMNO = "PROBE_B1",
            RepWorksetId = 11,
            CandidateChainSignatures = new[] { "10:A|20:B", "10:A|20:D" },
            CandidateChainCount = 2
        };
        var result2 = DemandTechnicalIssueProjector.Project(
            PvId, RunId, Domain, new[] { demand2 }, new[] { binding2 }, now);
        Assert.Single(result2.Rows);
        var row2 = result2.Rows[0];
        await cm.ExecuteAsync(
            @"INSERT INTO dbo.APS_DemandScheduleTechnicalIssue
                  (PlanVersionId, ScheduleRunId, DomainKey, LogicalDemandKey, BindingKey, DemandKey,
                   OrderId, MaterialId, StageScopeType, ResolvedBOMNO, RepWorksetId,
                   IssueCode, Severity, IssueStatus, EvidenceJson, CreatedAt)
              VALUES
                  (@PlanVersionId, @ScheduleRunId, @DomainKey, @LogicalDemandKey, @BindingKey, @DemandKey,
                   @OrderId, @MaterialId, @StageScopeType, @ResolvedBOMNO, @RepWorksetId,
                   @IssueCode, @Severity, @IssueStatus, @EvidenceJson, @CreatedAt)",
            row2, db: DatabaseId.APS);

        var page1 = await query.QueryTechnicalIssuesAsync(PvId, materialId: ProbeMaterialId, take: 1, skip: 0);
        var page2 = await query.QueryTechnicalIssuesAsync(PvId, materialId: ProbeMaterialId, take: 1, skip: 1);
        var page3 = await query.QueryTechnicalIssuesAsync(PvId, materialId: ProbeMaterialId, take: 1, skip: 2);
        Assert.Single(page1.Rows);
        Assert.True(page1.HasMore);
        Assert.Single(page2.Rows);
        Assert.False(page2.HasMore);
        Assert.Empty(page3.Rows);
        Assert.NotEqual(page1.Rows[0].LogicalDemandKey, page2.Rows[0].LogicalDemandKey);
        _output.WriteLine("[A35] 分页：2 行 take=1 → HasMore true/false、无重复");

        // ── ③-d 幂等：删前缀后重写两行，行数不增 ───────────────────────────
        await CleanupAsync();
        foreach (var rr in new[] { row, row2 })
        {
            await cm.ExecuteAsync(
                @"INSERT INTO dbo.APS_DemandScheduleTechnicalIssue
                      (PlanVersionId, ScheduleRunId, DomainKey, LogicalDemandKey, BindingKey, DemandKey,
                       OrderId, MaterialId, StageScopeType, ResolvedBOMNO, RepWorksetId,
                       IssueCode, Severity, IssueStatus, EvidenceJson, CreatedAt)
                  VALUES
                      (@PlanVersionId, @ScheduleRunId, @DomainKey, @LogicalDemandKey, @BindingKey, @DemandKey,
                       @OrderId, @MaterialId, @StageScopeType, @ResolvedBOMNO, @RepWorksetId,
                       @IssueCode, @Severity, @IssueStatus, @EvidenceJson, @CreatedAt)",
                rr, db: DatabaseId.APS);
        }
        var afterRetry = await query.QueryTechnicalIssuesAsync(PvId, materialId: ProbeMaterialId, take: 10);
        Assert.Equal(2, afterRetry.Rows.Count);
        _output.WriteLine("[A35] 幂等：重写后仍 2 行");

        _output.WriteLine($"[A35] Query 读回：{read.LogicalDemandKey}/{read.IssueCode}/{read.BindingKey}");

        // ── ④ 反例：非 CONFLICT 不投影、不落库 ─────────────────────────────
        var bindingNegative = new DemandStageChainBinding
        {
            LogicalDemandKey = key,
            BindingKey = "ROOT|PROBE_B1|11",
            ChainRefId = "ROOT:~PA~11~PROBE_B1",
            Status = StageChainBindingStatus.Resolved,
            StageScopeType = "ROOT",
            ResolvedBOMNO = "PROBE_B1",
            RepWorksetId = 11,
            CandidateChainSignatures = new[] { "10:A|20:B" },
            CandidateChainCount = 1
        };
        var negative = DemandTechnicalIssueProjector.Project(
            PvId, RunId, Domain, new[] { demand }, new[] { bindingNegative }, now);
        Assert.Empty(negative.Rows);
        Assert.Equal(1, (await query.QueryTechnicalIssuesAsync(PvId, key)).Rows.Count); // 表里仍只有正例那 1 行
        _output.WriteLine("[A35] 反例：Resolved 投影 0 行、库内仍 1 行");

        // ── ⑤ 清理 ─────────────────────────────────────────────────────────
        await CleanupAsync();
        Assert.Empty((await query.QueryTechnicalIssuesAsync(PvId, key)).Rows);
    }
}
