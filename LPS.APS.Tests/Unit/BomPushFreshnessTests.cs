using System;
using LPS.APS.Engine.Services.Sync;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **BOM 推送「成功即跳过」唯一判定的隔离模拟**（0号位 2026-11-29 §8）。
///
/// 覆盖三种业务情形（不碰生产推送、不写任何表）：
///   · 新增订单：水位晚于上次推送 ⇒ 必须重推；
///   · 订单更新：水位晚于上次推送 ⇒ 必须重推；
///   · 同数据重试：水位不晚于推送 ⇒ 跳过（幂等）。
/// 另覆盖「不唯一 / 无水位 / 无推送」三类退化路径——一律重推，不得静默复用旧批。
/// </summary>
public class BomPushFreshnessTests
{
    private static readonly DateTime T0 = new(2026, 11, 30, 9, 0, 0, DateTimeKind.Unspecified);

    [Fact(DisplayName = "同数据重试：推送晚于水位 ⇒ 跳过")]
    public void PushNewerThanWatermark_Skip()
        => Assert.True(BomPushFreshness.ShouldSkip(true, T0.AddHours(1), T0));

    [Fact(DisplayName = "推送时间恰等于水位 ⇒ 跳过（>= 口径）")]
    public void PushEqualsWatermark_Skip()
        => Assert.True(BomPushFreshness.ShouldSkip(true, T0, T0));

    [Fact(DisplayName = "新增订单：水位晚于推送 ⇒ 必须重推")]
    public void WatermarkNewerThanPush_Repush()
        => Assert.False(BomPushFreshness.ShouldSkip(true, T0, T0.AddMinutes(1)));

    [Fact(DisplayName = "订单更新：水位晚于推送 ⇒ 必须重推")]
    public void OrderUpdatedAfterPush_Repush()
        => Assert.False(BomPushFreshness.ShouldSkip(true, T0, T0.AddSeconds(1)));

    [Fact(DisplayName = "当夜不止一条 SUCCESS ⇒ 必须重推")]
    public void NotUnique_Repush()
        => Assert.False(BomPushFreshness.ShouldSkip(false, T0.AddHours(1), T0));

    [Fact(DisplayName = "订单水位取不到 ⇒ 重推（不得静默复用旧批）")]
    public void NoWatermark_Repush()
        => Assert.False(BomPushFreshness.ShouldSkip(true, T0.AddHours(1), null));

    [Fact(DisplayName = "无推送记录 ⇒ 重推")]
    public void NoPush_Repush()
        => Assert.False(BomPushFreshness.ShouldSkip(false, null, T0));
}
