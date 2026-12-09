using System.Collections.Generic;
using LPS.APS.Application.Services;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// PM v1.14 §60.4（2026-12-08）：PSA `DemandFactoryCode` 必须写**需求侧工厂**，
/// 不得继续写供给厂（`SupplyAllocationItem.FactoryCode`）。
/// 本测试锁住解析优先级：需求本体 &gt; DemandKey 的 FactoryId &gt; NULL（不回退供给厂）。
/// </summary>
public class DemandFactoryCodeResolutionTests
{
    private static readonly IReadOnlyDictionary<int, string> Factories =
        new Dictionary<int, string> { [2] = "CN", [3] = "BJ", [4] = "CN6" };

    [Fact(DisplayName = "需求本体有厂码时优先用它")]
    public void UsesDemandLpdFactoryFirst()
    {
        var code = PeggingOrchestrator.ResolveDemandFactoryCode(
            "ORDER_123_WIP-A_B_2", lpdFactoryCode: "BJ", Factories);

        Assert.Equal("BJ", code);
    }

    [Fact(DisplayName = "无 LPD 时从 DemandKey 的 FactoryId 映射厂码（物料码含下划线）")]
    public void FallsBackToDemandKeyFactoryId()
    {
        var code = PeggingOrchestrator.ResolveDemandFactoryCode(
            "ORDER_123_WIP-A_B_2", lpdFactoryCode: null, Factories);

        Assert.Equal("CN", code);
    }

    [Fact(DisplayName = "FactoryId 在 Factory 表找不到时返回 NULL，不猜")]
    public void ReturnsNullWhenFactoryUnknown()
    {
        var code = PeggingOrchestrator.ResolveDemandFactoryCode(
            "ORDER_123_WIP-A_B_9", lpdFactoryCode: null, Factories);

        Assert.Null(code);
    }

    [Fact(DisplayName = "DemandKey 不可解析时返回 NULL，不回退供给厂")]
    public void ReturnsNullWhenDemandKeyInvalid()
    {
        var code = PeggingOrchestrator.ResolveDemandFactoryCode(
            demandKey: null, lpdFactoryCode: null, Factories);

        Assert.Null(code);
    }

    [Fact(DisplayName = "需求厂与供给厂不同：只取需求厂")]
    public void DoesNotUseSupplyFactory()
    {
        // DemandKey 的 FactoryId=3(BJ)，供给厂假设为 CN；方法没有供给厂入参，结果必须是 BJ。
        var code = PeggingOrchestrator.ResolveDemandFactoryCode(
            "ORDER_123_WIP-A_B_3", lpdFactoryCode: null, Factories);

        Assert.Equal("BJ", code);
        Assert.NotEqual("CN", code);
    }
}
