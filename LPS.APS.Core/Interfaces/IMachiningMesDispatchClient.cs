namespace LPS.APS.Core.Interfaces;

/// <summary>
/// **加工 MES 建单出站口**（2号位 自有通道）。
///
/// 分工（Owner 2026-11-23 口径、2026-12-01 复述）：
///   · 组装（ASSY）走 5号位 的 <see cref="IMesDispatchAdapter"/>；
///   · **加工（MACH）走本接口**——加工与组装在 MES 侧是两套表/两套接口，
///     报文也不同（加工只要首工序、型号、设备），因此**不复用**组装的 Command 字段集。
///
/// 【聚合粒度】一次调用 = 一个 `(PI, Stage, PV)` 组 = 一张新 MES 工单。
/// 组量 = 本 PV 内各执行批（TaskNo）批量之和；**不按行求和**（每批的各工序行都冗余整批量）。
///
/// 【三态】沿用 <see cref="MesDispatchResult"/> 的 <see cref="MesDispatchKind"/>：
/// Accepted 才回填工单号；Rejected 落 FAILED；Unknown（超时/断连/5xx/未配置）**保持 PENDING 可重试**。
/// </summary>
public interface IMachiningMesDispatchClient
{
    Task<MesDispatchResult> CreateWorkOrderAsync(MachiningWorkOrderRequest request, CancellationToken ct);
}

/// <summary>
/// 加工 MES 建单请求（一组 = 一张工单）。
///
/// 字段集按「加工 MES 实际只需要什么」裁剪（用户 2026-11-30/12-01 口径）：
///   工艺路线（首工序即整条路线第一道）、首工序名称/编码、型号、数量、部门、设备。
/// `PathId` 实测恒为 1、零信息量，**不发**；`RouteCode`（工序名逗号序列）是 APS 内部形态，**不发**。
/// </summary>
public sealed record MachiningWorkOrderRequest(
    string ReferenceNo,                 // 幂等参考号 `{PI}|{Stage}|{PV}`，同参考号重传 MES 必须回原工单号
    string ProductionInstructionNo,     // 生产指示号（ERP InstructionNo，≠OrderNo）
    string StageCode,                   // 如 BJ_MACH；工单不跨 Stage
    int SourcePlanVersionId,            // 来源 PV，追溯用
    string MaterialCode,                // 物料编码（带 WIP- 前缀）
    string? MaterialSpec,               // 型号（Material.Spec，如 C5G32-03FAR422）
    string FirstOperationCode,          // 首工序编码（如 J101）
    string? FirstOperationName,         // 首工序名称（如 切断）
    decimal Quantity,                   // 本 PV 内各批批量之和（净合格）
    string Uom,
    string FactoryCode,                 // 工厂码
    string? ProductionDepartmentCode,   // 部门：取 ProductionDepartment.SourceDeptCode（如 116211），**不是**长串 DeptCode（Owner 2026-12-01）
    string? ResourceCode,               // 设备码；人工槽为「部门码+槽码」组合身份
    DateTime PlannedStartTime,          // 工厂墙钟 naive
    DateTime PlannedEndTime);
