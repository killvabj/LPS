namespace LPS.APS.Engine.Services.Sync;

/// <summary>
/// **BOM 推送「成功即跳过」的**唯一**判定**（2026-11-30 从 `NightlyBatchOrchestrator` Step 4.6 抽出，行为不变，供隔离模拟直测）。
///
/// <para><b>背景</b>（0号位 2026-11-29 §8）：11-23 A22 修的是「推送挪到订单装载之后 + 按订单水位判断新鲜度」。
/// 0号位 要求确认**现行是否仍有「成功即跳过」的另一入口**，并用隔离模拟验证「新增 / 更新 / 同数据重试」三种情形。</para>
///
/// <para><b>全仓盘点结论</b>：`BOMRequestService.PushBOMRequestToODSAsync` 只有
/// `NightlyBatchOrchestrator` Step 4.6 一个调用点；除本判定外，没有任何其它代码按「已有 SUCCESS」跳过推送。
/// （`BomBatchExpandService` / `BOMResultPullService` 里的 SKIPPED 是**批状态**判断，不是推送跳过。）</para>
///
/// <para><b>语义（保持原实现逐字）</b>：只有同时满足以下三条才跳过——</para>
/// <list type="number">
///   <item>当夜恰好一条 `BomRequestPush/SUCCESS`（<paramref name="isUnique"/>）；</item>
///   <item>该推送时间 ≥ 订单水位（`Order_Canonical` 的 `MAX(CreatedAt, UpdatedAt)`）；</item>
///   <item>水位本身可得（为 null 时**不跳过**，退化为重推，宁可重推不用旧批）。</item>
/// </list>
///
/// <para>任一不满足 ⇒ 重推（并把旧 SUCCESS 标 SUPERSEDED，保持「当夜恰好一条」契约）。</para>
/// </summary>
public static class BomPushFreshness
{
    /// <summary>
    /// 本次 Step 4.6 是否可跳过推送。
    /// </summary>
    /// <param name="isUnique">当夜是否恰好一条 SUCCESS 推送记录。</param>
    /// <param name="pushAt">该唯一 SUCCESS 的创建时间；不唯一/无记录时传 null。</param>
    /// <param name="orderWatermark">订单水位（Order_Canonical 的 MAX(CreatedAt, UpdatedAt)）；取不到传 null。</param>
    /// <returns>true＝跳过（复用旧批）；false＝重推。</returns>
    public static bool ShouldSkip(bool isUnique, DateTime? pushAt, DateTime? orderWatermark)
        => isUnique
           && pushAt.HasValue
           && orderWatermark.HasValue
           && pushAt.Value >= orderWatermark.Value;
}
