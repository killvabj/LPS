using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Entities.APS;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 加工 A/B 的 PathId 反推（2026-12-03）：**只看**工单 `TechProcessNum` 的码前缀
/// （<c>{族字母}{PathId}{两位工序号}</c>），不比较整串工序码、不比较路线名/Stage。
/// 钉死各类边界，防止把"缺路径/混合前缀/字母系列"猜成某条 Path。
/// </summary>
public class MachiningPathResolverTests
{
    private static RoutingOperation Op(int pathId, string code, string stage = "BJ_MACH", string route = "NC,清洗,选别")
        => new()
        {
            MaterialId = 1,
            PathId = pathId,
            OperationCode = code,
            OperationName = code,
            StageCode = stage,
            RouteCode = route,
            IsActive = true
        };

    private static IReadOnlyList<RoutingOperation> Path1And2() => new[]
    {
        Op(1, "J101"), Op(1, "J102"), Op(1, "J104"),
        Op(2, "J201"), Op(2, "J202"), Op(2, "J204"),
    };

    [Fact]
    public void 工单J103与路由J102不同_但前缀J1唯一_应定Path1()
    {
        var path = MachiningPathResolver.ResolvePathId("J101,J103,J104", Path1And2());

        path.Should().Be(1, "同一 Path 内码差异（J103/J102）不影响路径判定");
    }

    [Fact]
    public void 前缀对应的Path不在路由里_返回null()
    {
        var path = MachiningPathResolver.ResolvePathId("J301,J302,J303", Path1And2());

        path.Should().BeNull("缺 Path3 是数据问题，不造路径");
    }

    [Fact]
    public void 工单码前缀混合_不猜_返回null()
    {
        var path = MachiningPathResolver.ResolvePathId("J101,J201", Path1And2());

        path.Should().BeNull("一条工单跨两条 Path，前缀不唯一");
    }

    [Fact]
    public void 字母系列前缀_返回null()
    {
        var path = MachiningPathResolver.ResolvePathId("JA02", Path1And2());

        path.Should().BeNull("JA 系列无数字路径号，不猜");
    }

    [Fact]
    public void 三位工序号J1001_得J10_路由无Path10_返回null()
    {
        var path = MachiningPathResolver.ResolvePathId("J1001,J1002", Path1And2());

        path.Should().BeNull("J1001 去末两位得 J10，不能误配到 Path1");
    }

    [Fact]
    public void 路线名与Stage不同_不影响路径判定()
    {
        // 实测形态：工单路线「追加工,NC,清洗,精修」、路由路线「NC,追加工,清洗,特铸品精修」。
        var rows = new[]
        {
            Op(1, "J101", "BJ_MACH", "NC,追加工,清洗,特铸品精修"),
            Op(1, "J103", "BJ_MACH", "NC,追加工,清洗,特铸品精修"),
            Op(1, "J104", "BJ_MACH", "NC,追加工,清洗,特铸品精修"),
        };

        var path = MachiningPathResolver.ResolvePathId("J101,J103,J104", rows);

        path.Should().Be(1, "PathId 只由码前缀决定，路线名/Stage 不参与");
    }

    [Fact]
    public void Path1下没有同族前缀的工序_返回null()
    {
        // Path1 存在，但其工序码是 J2xx ⇒ 工单 J101 找不到同族前缀行，拒绝。
        var rows = new[]
        {
            Op(1, "J201", "BJ_MACH", "NC,精修,选别"),
            Op(1, "J202", "BJ_MACH", "NC,精修,选别"),
        };

        MachiningPathResolver.ResolvePathId("J101,J102", rows)
            .Should().BeNull("路径号存在但码族不一致时不得猜");
    }

    [Fact]
    public void 模具S系码_同样按前缀定Path()
    {
        var rows = new[]
        {
            Op(1, "S101", "BJ_MOLD", "模具,清洗"),
            Op(1, "S102", "BJ_MOLD", "模具,清洗"),
            Op(2, "S201", "BJ_MOLD", "模具,清洗"),
        };

        MachiningPathResolver.ResolvePathId("S101,S102", rows)
            .Should().Be(1, "S 系与 J 系同一约定：族字母 + 路径号 + 两位工序号");
    }

    [Fact]
    public void 小写族字母工单码_大写归一后命中()
    {
        var rows = new[]
        {
            Op(1, "Y101", "CN_FORGE", "锻造"),
            Op(1, "Y102", "CN_FORGE", "锻造"),
        };

        MachiningPathResolver.ResolvePathId("y101,Y102", rows)
            .Should().Be(1, "MES 工单存在小写 y101，与路由 Y101 是同一族");
    }

    [Fact]
    public void 字段为空_返回null()
    {
        MachiningPathResolver.ResolvePathId("", Path1And2()).Should().BeNull();
    }
}
