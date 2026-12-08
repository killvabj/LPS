namespace LPS.APS.BusinessRules.Services;

/// <summary>
/// P02/P03 联合裁决（0号位 12-04 v1.0）§二/§三/§四.3 的读侧纯函数：**节点定位键＋合并需求关联键由后端给出**
/// （§七 5号位职责⑤），前端/页面禁止以物料码反查父需求或厂（甲方案禁用，§4.3）。
///
/// <para>厂归属判定沿用 <c>BomExplosionService</c> 既有规则（O65，11-10 ①~⑥）的同款语义：
/// 边上 <c>ChildRequiredFactory</c> 有值且主档可解析 ⇒ EDGE；为空 ⇒ 继承页内最近可解析祖先的已解析厂
/// （ANCESTOR_INHERITED，**不是**直接跳根订单厂）；无祖先 ⇒ 订单厂（ORDER_FALLBACK，页面按"继承推定"显示）；
/// 边有值但主档无该码 ⇒ UNKNOWN_EDGE_VALUE（取值仍走祖先/订单，原始码进 EdgeRaw 回显，不静默丢弃）。</para>
///
/// <para><b>WorksetId 不参与任何键</b>：系 workset 表 identity、夜批 TRUNCATE 后从 1 重排（易失号，
/// 我方 12-04 回执 §1.6；裁决 §4.3 引用同一定性）——跨批对账一律用业务坐标（BatchNo/RequestDetailId/Path、
/// BOMNO/父/子），节点上如需当批行号仅可随 BatchNo 点查。</para>
///
/// <para><see cref="BuildMergedDemandKey"/> 与 A34 <c>DemandKey</c>／PSA 三列拼键同构
/// （`ORDER_{orderId}_{物料码}_{厂Id}`，2号位 12-04《更正PSA口径》自报 100% 同构、5号位未复算；
/// 正式读侧关联合同以 2号位 后续交付为准——裁决 §三）。多父边（A-X/B-X）指向**同一**合并键：
/// 共享供给账只计一次、不得按父劈分（裁决 §二层3）。</para>
/// </summary>
public static class BomDemandKeyResolver
{
    public const char KeySep = '|';

    /// <summary>解析来源枚举（字面量即返回值，防漂移由 Position5 护栏钉住）。</summary>
    public const string BasisEdge = "EDGE";
    public const string BasisAncestorInherited = "ANCESTOR_INHERITED";
    public const string BasisOrderFallback = "ORDER_FALLBACK";
    public const string BasisUnknownEdgeValue = "UNKNOWN_EDGE_VALUE";
    public const string BasisNone = "NONE";
    /// <summary>R1（12-07 4号位件）：**承接侧可观测**——该 (订单,物料) 在 PSA 有唯一需求厂，
    /// 键的厂位取该值（与裁决「节点键=(RootOrderId,MaterialCode,DemandFactoryCode)」严格一致）。</summary>
    public const string BasisHandoverPsa = "HANDOVER_PSA";
    /// <summary>同物料 PSA 需求厂出现多值（12-07 实测 PV 全集=0 组；防御分支）⇒ 厂位不可判、键=null，不择一。</summary>
    public const string BasisHandoverMulti = "HANDOVER_MULTI";

    /// <summary>一条边的需求厂判定结果。<c>Code=null</c> 且 <c>Basis=NONE</c> ⇒ 不可判定，关联键必须为 null（不造键）。</summary>
    public sealed record DemandFactoryResolution(string? Code, int? Id, string? EdgeRawCode, string Basis);

    /// <summary>
    /// 单步解析一条边的需求厂。祖先值由调用方按 Path 链自下而上取**最近一个可解析**的有效厂后传入
    /// （<c>ancestorCode</c>；页内无祖先行时为 null——此时退订单厂并如实标 ORDER_FALLBACK，不冒充边值）。
    /// </summary>
    public static DemandFactoryResolution Resolve(
        string? edgeRequiredFactory,
        string? ancestorCode,
        string? orderFactoryCode,
        IReadOnlyDictionary<string, int> factoryIdByCode)
    {
        var own = string.IsNullOrWhiteSpace(edgeRequiredFactory) ? null : edgeRequiredFactory!.Trim();
        var anc = string.IsNullOrWhiteSpace(ancestorCode) ? null : ancestorCode!.Trim();
        var ord = string.IsNullOrWhiteSpace(orderFactoryCode) ? null : orderFactoryCode!.Trim();

        if (own is not null && factoryIdByCode.TryGetValue(own, out var ownId))
            return new DemandFactoryResolution(own, ownId, null, BasisEdge);

        if (own is not null)
        {
            // ③边有值但主档无该码：值退祖先/订单，原始码回显（UNKNOWN 态仍给后代提供有效厂，同 O65 规则③）
            var eff = anc ?? ord;
            int? effId = eff is not null && factoryIdByCode.TryGetValue(eff, out var eid) ? eid : null;
            return new DemandFactoryResolution(eff, effId, own, BasisUnknownEdgeValue);
        }

        if (anc is not null && factoryIdByCode.TryGetValue(anc, out var ancId))
            return new DemandFactoryResolution(anc, ancId, null, BasisAncestorInherited);

        if (ord is not null && factoryIdByCode.TryGetValue(ord, out var ordId))
            return new DemandFactoryResolution(ord, ordId, null, BasisOrderFallback);

        return new DemandFactoryResolution(null, null, own, BasisNone);
    }

    /// <summary>
    /// R1（12-07 4号位件·口径修正）：**合并需求键的厂位以承接侧（PSA 需求厂）为权威**——
    /// 联合裁决 §二 节点键=(RootOrderId, MaterialCode, DemandFactoryCode)，第三列即 PSA/A34 那一列；
    /// 结构边值 <c>ChildRequiredFactory</c>＝**账面归属厂**（07:872「这个子件在哪造」），是**另一个事实**，
    /// 不得顶替键的厂位（12-07 实测 6 单 9 行边=BJ／承接=CN·TJ，两口径混用致树徽标与同页供给账矛盾）。
    /// 本重载在归属链结果之上做覆盖：PSA 唯一厂⇒<see cref="BasisHandoverPsa"/>；PSA 多厂（实测全集 0 组，
    /// 防御）⇒ null+<see cref="BasisHandoverMulti"/>；PSA 无行/查无码⇒保留归属链（页面按"推定"标注）。
    /// 归属链值仍原样在 <c>childRequiredFactory</c> 键上可见（裁决不动）。
    /// </summary>
    public static DemandFactoryResolution ApplyHandoverPriority(
        DemandFactoryResolution edgeResolution,
        string? handoverFactoryCode,
        int handoverDistinctCount,
        IReadOnlyDictionary<string, int> factoryIdByCode)
    {
        if (handoverDistinctCount > 1)
            return new DemandFactoryResolution(null, null, edgeResolution.EdgeRawCode, BasisHandoverMulti);
        if (handoverDistinctCount == 1 && !string.IsNullOrWhiteSpace(handoverFactoryCode)
            && factoryIdByCode.TryGetValue(handoverFactoryCode.Trim(), out var hid))
            return new DemandFactoryResolution(handoverFactoryCode.Trim(), hid, edgeResolution.EdgeRawCode, BasisHandoverPsa);
        return edgeResolution;   // PSA 无行（未承接）或码查无＝退回归属链
    }

    /// <summary>节点定位键 = <c>BatchNo|RequestDetailId|Path</c>（12-01 实测三件套子树内唯一）；任一缺失 ⇒ 空串（页面按"不可定位"处理）。</summary>
    public static string BuildNodeKey(string? batchNo, int? requestDetailId, string? path)
        => string.IsNullOrWhiteSpace(batchNo) || requestDetailId is null || string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : string.Join(KeySep, batchNo!.Trim(), requestDetailId.Value, path!.Trim());

    /// <summary>
    /// 合并需求关联键 = <c>ORDER_{orderId}_{物料码}_{厂Id}</c>（与 A34 DemandKey／PSA 三列同构）。
    /// 任一要素缺失 ⇒ null：页面显示"无法可靠关联"，**禁止**回退按物料码模糊匹配（裁决 §三/§4.3）。
    /// </summary>
    public static string? BuildMergedDemandKey(long orderId, string? materialCode, int? demandFactoryId)
        => string.IsNullOrWhiteSpace(materialCode) || demandFactoryId is null
            ? null
            : $"ORDER_{orderId}_{materialCode!.Trim()}_{demandFactoryId.Value}";
}
