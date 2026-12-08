using System.Collections.Generic;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 2026-12-08：按 SH 源 LPD 键给 link 补跨厂 Lag（在 LinkSharedPiProductionSource 回填 producer 之后）。
/// 样本：PV999725 / 订单 15791796，link `999725_1 → 999725_27` Lag 0 → 应 1440（BJ→CN 24h）。
/// </summary>
public class ShSourceLpdLagPatchTests
{
    private static MaterialRequirementLink Link(string consumerLpd, string? producerLpd, decimal qty, decimal lag = 0m)
        => new()
        {
            ConsumerLogicalDemandKey = consumerLpd,
            ProducerLogicalDemandKey = producerLpd,
            ChildDemandKey = "ORDER_1_WIP-X_2",
            ConsumerMaterialId = 10255001,
            ProducerMaterialId = 907186,
            RequiredQty = qty,
            ProducerAllocationSequence = 27,
            LagMinutes = lag
        };

    private static LogicalProductionDemand Lpd(string key, int factoryId, string factoryCode)
        => new() { LogicalDemandKey = key, FactoryId = factoryId, FactoryCode = factoryCode };

    private static SupplyAllocationItem ShAlloc(string shNo, int? sourceFactoryId, string? sourceFactoryCode)
        => new()
        {
            SourceType = SupplySourceType.INTER_FACTORY_ORDER,
            ShippingInstructionNo = shNo,
            SourceFactoryId = sourceFactoryId,
            SourceFactoryCode = sourceFactoryCode
        };

    private static CrossFactoryLeadTimeRule Rule(string from, string to, int hours)
        => new() { FromFactoryCode = from, ToFactoryCode = to, CrossFactoryLeadTimeHours = hours, IsActive = true };

    [Fact(DisplayName = "BJ 源 / CN 消费：BFS 边 Lag 0 → 1440")]
    public void CrossFactory_PatchesTo1440()
    {
        var links = new List<MaterialRequirementLink> { Link("FG_1", "SH_SRC", 1162m) };
        var demands = new[] { Lpd("FG_1", 2, "CN"), Lpd("SH_SRC", 3, "BJ") };
        var shMap = new Dictionary<string, string> { ["O20762929"] = "SH_SRC" };
        var allocs = new[] { ShAlloc("O20762929", 3, "BJ") };

        var r = PeggingOrchestrator.ApplyShLagToLinksBySourceLpd(
            links, demands, shMap, allocs, new[] { Rule("BJ", "CN", 24) });

        Assert.Equal(1, r.Patched);
        Assert.Equal(1440m, links[0].LagMinutes);
        Assert.Equal(1162m, links[0].RequiredQty);
        Assert.Equal(27L, links[0].ProducerAllocationSequence);
    }

    [Fact(DisplayName = "同厂（源厂=消费厂）⇒ 0")]
    public void SameFactory_Zero()
    {
        var links = new List<MaterialRequirementLink> { Link("FG_1", "SH_SRC", 100m, lag: 1440m) };
        var demands = new[] { Lpd("FG_1", 3, "BJ"), Lpd("SH_SRC", 3, "BJ") };
        var shMap = new Dictionary<string, string> { ["O1"] = "SH_SRC" };
        var allocs = new[] { ShAlloc("O1", 3, "BJ") };

        var r = PeggingOrchestrator.ApplyShLagToLinksBySourceLpd(
            links, demands, shMap, allocs, new[] { Rule("BJ", "CN", 24) });

        Assert.Equal(0m, links[0].LagMinutes);
        Assert.Equal(1, r.SameFactory);
    }

    [Fact(DisplayName = "异厂无规则 ⇒ 保持原值并计数")]
    public void NoRule_KeepOriginal()
    {
        var links = new List<MaterialRequirementLink> { Link("FG_1", "SH_SRC", 50m, lag: 7m) };
        var demands = new[] { Lpd("FG_1", 2, "CN"), Lpd("SH_SRC", 3, "BJ") };
        var shMap = new Dictionary<string, string> { ["O1"] = "SH_SRC" };
        var allocs = new[] { ShAlloc("O1", 3, "BJ") };

        var r = PeggingOrchestrator.ApplyShLagToLinksBySourceLpd(
            links, demands, shMap, allocs, new[] { Rule("CN", "BJ", 24) });

        Assert.Equal(0, r.Patched);
        Assert.Equal(1, r.NoRule);
        Assert.Equal(7m, links[0].LagMinutes);
    }

    [Fact(DisplayName = "producer 非 SH 源 ⇒ 不动")]
    public void OtherProducer_Untouched()
    {
        var links = new List<MaterialRequirementLink>
        {
            Link("FG_1", "PI_LPD", 10m, lag: 30m),
            Link("FG_1", "SH_SRC", 20m)
        };
        var demands = new[] { Lpd("FG_1", 2, "CN"), Lpd("SH_SRC", 3, "BJ"), Lpd("PI_LPD", 2, "CN") };
        var shMap = new Dictionary<string, string> { ["O1"] = "SH_SRC" };
        var allocs = new[] { ShAlloc("O1", 3, "BJ") };

        PeggingOrchestrator.ApplyShLagToLinksBySourceLpd(
            links, demands, shMap, allocs, new[] { Rule("BJ", "CN", 24) });

        Assert.Equal(30m, links[0].LagMinutes);
        Assert.Equal(1440m, links[1].LagMinutes);
    }
}
