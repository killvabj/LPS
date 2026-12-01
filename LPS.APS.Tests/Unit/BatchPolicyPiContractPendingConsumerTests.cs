using System.Collections.Generic;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 主账 v1.20 §5「r14507 真实消费者」**：
/// r14507 把 PI 契约待核需求从 `BatchPolicyConflicts` / `BatchPolicyMissingDemandKeys`
/// **移到** `BatchPolicyPiContractPendingDemandKeys` 单列。若下游没有读者，这些需求在
/// Phase5 的未排明细 / 聚合计数 / 示例里全部丢失原因 ⇒ 就是把统计换了个名。
///
/// 本类锁三条生产读取路径（均为 Phase5 真实调用点）：
///   ① `FindBatchPolicyDetail`（未排明细与聚合计数取文本的唯一入口）；
///   ② `ComposeErrorMessage` 的 `[BatchPolicy]` 聚合（CONFLICT 路径不得再被算作真冲突）；
///   ③ `ComposeErrorMessage` 的 `[BatchPolicy]` 聚合（MISSING 路径里的 B010 待核须单列）。
/// 纯内存，不触库。
/// </summary>
public class BatchPolicyPiContractPendingConsumerTests
{
    [Fact]
    public void 未排明细能取到PI契约待核列的原因文本()
    {
        var result = new InitialScheduleResult();
        result.BatchPolicyPiContractPendingDemandKeys.Add(
            "[D-1] PI_LEGAL_QTY_CONTRACT_PENDING：Stage 合法自由量不可证");

        var detail = PhaseFiveCompression.FindBatchPolicyDetail(result, "D-1");

        Assert.NotNull(detail);
        Assert.StartsWith("[D-1] PI_LEGAL_QTY_CONTRACT_PENDING", detail);
        // 未命中键不得伪造
        Assert.Null(PhaseFiveCompression.FindBatchPolicyDetail(result, "D-2"));
    }

    [Fact]
    public void 冲突计数不把PI待核算成真冲突()
    {
        var result = new InitialScheduleResult();
        // r14507 后的真实形态：CONFLICT 路径的 PI 待核只进单列，不进 BatchPolicyConflicts。
        result.BatchPolicyHardFailures["D-1"] = "BATCH_POLICY_CONFLICT";
        result.BatchPolicyPiContractPendingDemandKeys.Add(
            "[D-1] PI_LEGAL_QTY_CONTRACT_PENDING：Stage 合法自由量不可证");
        result.BatchPolicyHardFailures["D-2"] = "BATCH_POLICY_CONFLICT";
        result.BatchPolicyConflicts.Add("[D-2] Min=6/Max=2 无合法切分");

        var text = PhaseFiveCompression.ComposeErrorMessage(null, null, result);

        Assert.NotNull(text);
        Assert.Contains("BATCH_POLICY_CONFLICT 1", text);
        Assert.Contains("PI 契约待核 1", text);
    }

    [Fact]
    public void 缺策略计数里的B010待核单独列出()
    {
        var result = new InitialScheduleResult();
        result.BatchPolicyHardFailures["D-1"] = "BATCH_POLICY_MISSING";
        result.BatchPolicyHardFailures["D-2"] = "BATCH_POLICY_MISSING";
        // 只有 D-1 是 B010 兜底前置事实缺失（PiQuantityContractPending，IsMissingPolicy=true）
        result.BatchPolicyPiContractPendingDemandKeys.Add(
            "[D-1] B010_PI_QUANTITY_CONTRACT_PENDING：唯一真实 MTS PI 来源不成立");
        result.BatchPolicyMissingDemandKeys.Add("[D-2] 该物料无有效 Batch Policy");

        var text = PhaseFiveCompression.ComposeErrorMessage(null, null, result);

        Assert.NotNull(text);
        // 总数仍按硬失败类别计（MISSING 2），其中 1 条是 PI 契约待核
        Assert.Contains("BATCH_POLICY_MISSING 2", text);
        Assert.Contains("其中 PI 契约待核 1", text);
    }
}
