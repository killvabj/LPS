using System;
using System.Collections.Generic;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Entities.APS;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 计算器输入的行级 `ResolvedPathId` 填值（2026-12-04，5号位 A1-a）：
/// 用 `TechProcessNum` 码前缀定 Path；组装行（无码串）、无物料、无路由、前缀例外一律 null。
/// </summary>
public class OperationProgressResolvedPathIdTests
{
    private static RoutingOperation Op(int materialId, int pathId, string code)
        => new()
        {
            MaterialId = materialId,
            PathId = pathId,
            OperationCode = code,
            OperationName = code,
            StageCode = "BJ_MACH",
            RouteCode = "NC,清洗,选别",
            IsActive = true
        };

    private static IReadOnlyDictionary<int, IReadOnlyList<RoutingOperation>> Routing() =>
        new Dictionary<int, IReadOnlyList<RoutingOperation>>
        {
            [1] = new[]
            {
                Op(1, 1, "J101"), Op(1, 1, "J102"),
                Op(1, 2, "J201"), Op(1, 2, "J202"),
            }
        };

    private static IReadOnlyDictionary<string, int> PiMap() =>
        new Dictionary<string, int>(StringComparer.Ordinal) { ["PI1"] = 1 };

    [Fact(DisplayName = "加工码前缀唯一 ⇒ 填 Path1（同文本多 Path 也可定）")]
    public void UniquePrefix_Filled()
    {
        PeggingOrchestrator.ResolveOperationProgressPathId("J101,J102", "PI1", PiMap(), Routing())
            .Should().Be(1);
    }

    [Fact(DisplayName = "无 TechProcessNum（组装行）⇒ null，行为保持现状")]
    public void NoTechProcessNum_ReturnsNull()
    {
        PeggingOrchestrator.ResolveOperationProgressPathId(null, "PI1", PiMap(), Routing())
            .Should().BeNull();
    }

    [Fact(DisplayName = "PI 不在物料映射 ⇒ null")]
    public void PiNotMapped_ReturnsNull()
    {
        PeggingOrchestrator.ResolveOperationProgressPathId("J101,J102", "PI_X", PiMap(), Routing())
            .Should().BeNull();
    }

    [Fact(DisplayName = "物料无路由事实 ⇒ null")]
    public void MaterialWithoutRouting_ReturnsNull()
    {
        var routing = new Dictionary<int, IReadOnlyList<RoutingOperation>>();
        PeggingOrchestrator.ResolveOperationProgressPathId("J101,J102", "PI1", PiMap(), routing)
            .Should().BeNull();
    }

    [Fact(DisplayName = "前缀推出的 Path 在物料路由里不存在 ⇒ null")]
    public void MissingPath_ReturnsNull()
    {
        PeggingOrchestrator.ResolveOperationProgressPathId("J301,J302", "PI1", PiMap(), Routing())
            .Should().BeNull();
    }

    [Fact(DisplayName = "混合前缀 ⇒ null，不猜")]
    public void MixedPrefix_ReturnsNull()
    {
        PeggingOrchestrator.ResolveOperationProgressPathId("J101,J201", "PI1", PiMap(), Routing())
            .Should().BeNull();
    }
}
