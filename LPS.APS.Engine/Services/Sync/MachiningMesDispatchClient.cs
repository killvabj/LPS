using System.Net;
using System.Text;
using System.Text.Json;
using LPS.APS.Core.Constants;
using LPS.APS.Core.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace LPS.APS.Engine.Services.Sync;

/// <summary>
/// 加工 MES 建单出站实现（2号位 自有通道；组装仍走 5号位 <see cref="IMesDispatchAdapter"/>）。
///
/// <para>配置键：`MesDispatch:Machining:BaseUrl`（空=不外呼→Unknown/NOT_CONFIGURED）、
/// `MesDispatch:Machining:TimeoutSeconds`（默认 30）、`MesDispatch:ApiKey`（非空时带 X-Api-Key）。</para>
///
/// <para>报文约定（MES 侧接口由 Owner 编写，按本契约对接）：
/// 请求＝<see cref="MachiningWorkOrderRequest"/> 的 camelCase 单对象；
/// 应答＝`{ "success": true, "workOrderNo": "..." }`，或
/// `{ "success": false, "failureCode": "...", "failureReason": "..." }`。
/// 兼容 `result`/`data` 信封与 `mesWorkOrderNo` 别名；2xx 但拿不到工单号＝Unknown（无确认证据）。</para>
///
/// <para>三态红线：4xx＝Rejected；超时/断连/5xx/不可解析/未配置＝Unknown，**不落 FAILED**。</para>
/// </summary>
public class MachiningMesDispatchClient : IMachiningMesDispatchClient
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IConfiguration _configuration;
    private readonly ILogger<MachiningMesDispatchClient> _logger;

    public MachiningMesDispatchClient(
        IConfiguration configuration,
        ILogger<MachiningMesDispatchClient> logger)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<MesDispatchResult> CreateWorkOrderAsync(MachiningWorkOrderRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var baseUrl = _configuration["MesDispatch:Machining:BaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
            return Unknown("NOT_CONFIGURED:MES 加工建单接口地址未配置（MesDispatch:Machining:BaseUrl）");

        var payload = new
        {
            interfaceVersion = "1.0",
            referenceNo = request.ReferenceNo,
            productionInstructionNo = request.ProductionInstructionNo,
            stageCode = request.StageCode,
            sourcePlanVersionId = request.SourcePlanVersionId,
            materialCode = request.MaterialCode,
            materialSpec = request.MaterialSpec,
            firstOperationCode = request.FirstOperationCode,
            firstOperationName = request.FirstOperationName,
            quantity = request.Quantity,
            uom = request.Uom,
            factoryCode = request.FactoryCode,
            productionDepartmentCode = request.ProductionDepartmentCode,
            resourceCode = request.ResourceCode,
            plannedStartTime = request.PlannedStartTime.ToString("yyyy-MM-dd HH:mm:ss"),
            plannedEndTime = request.PlannedEndTime.ToString("yyyy-MM-dd HH:mm:ss"),
            dispatchedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };

        // 与 MES 端口签名一致：数组进、数组出（当前每次只发一组，单元素）。
        var json = JsonSerializer.Serialize(new[] { payload }, JsonOpts);
        var timeoutSeconds = _configuration.GetValue<int?>("MesDispatch:Machining:TimeoutSeconds") ?? 30;

        HttpResponseMessage response;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            response = await SendAsync(baseUrl.Trim(), json, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Unknown($"MES_TRANSPORT:加工建单超时({timeoutSeconds}s)");
        }
        catch (HttpRequestException ex)
        {
            return Unknown($"MES_TRANSPORT:加工建单连接失败:{ex.Message}");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseResult(response.StatusCode, body, request.ReferenceNo);
        }
    }

    /// <summary>单次外呼（测试可覆写替身，避免真网络）。</summary>
    protected virtual async Task<HttpResponseMessage> SendAsync(string baseUrl, string json, CancellationToken ct)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Post, baseUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        var apiKey = _configuration["MesDispatch:ApiKey"];
        if (!string.IsNullOrWhiteSpace(apiKey))
            msg.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);

        using var http = new HttpClient();
        return await http.SendAsync(msg, ct).ConfigureAwait(false);
    }

    private MesDispatchResult ParseResult(HttpStatusCode status, string body, string referenceNo)
    {
        var code = (int)status;

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(body);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return code is >= 400 and < 500
                ? new MesDispatchResult(MesDispatchKind.Rejected, null, null,
                    $"MES 拒绝（HTTP {code}）：应答非 JSON：{Truncate(body)}", body)
                : Unknown($"MES_TRANSPORT:应答非 JSON（HTTP {code}）：{Truncate(body)}");
        }

        // 宽容单元素数组（MES 若沿用组装端口"数组进数组出"的形态，不至于整组判 Unknown）
        if (root.ValueKind == JsonValueKind.Array
            && root.GetArrayLength() > 0
            && root[0].ValueKind == JsonValueKind.Object)
            root = root[0];

        // 常见信封：result / data 包一层
        var node = root;
        foreach (var name in new[] { "result", "data" })
        {
            if (node.ValueKind == JsonValueKind.Object
                && node.TryGetProperty(name, out var inner)
                && inner.ValueKind == JsonValueKind.Object)
            {
                node = inner;
                break;
            }
        }

        var workOrderNo = ReadString(node, "workOrderNo")
                          ?? ReadString(node, "mesWorkOrderNo")
                          ?? ReadString(root, "workOrderNo")
                          ?? ReadString(root, "mesWorkOrderNo");
        // 兼容组装端口既有键名（errorCode/message），MES 两侧不必各造一套词
        var failureCode = ReadString(node, "failureCode") ?? ReadString(root, "failureCode")
                          ?? ReadString(node, "errorCode") ?? ReadString(root, "errorCode");
        var failureReason = ReadString(node, "failureReason") ?? ReadString(root, "failureReason")
                            ?? ReadString(node, "message") ?? ReadString(root, "message");
        var success = ReadBool(node, "success") ?? ReadBool(root, "success");

        // ABP/异常信封：2xx + error ⇒ 无确认证据，归 Unknown 重试
        if (code is >= 200 and < 300
            && root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("error", out _)
            && workOrderNo is null)
        {
            return Unknown($"MES_TRANSPORT:错误信封（HTTP {code}）：{Truncate(body)}");
        }

        if (code is >= 400 and < 500)
        {
            return new MesDispatchResult(
                MesDispatchKind.Rejected, null, NormalizeRejectCode(failureCode),
                ComposeRejectReason(failureReason, failureCode, code, body), body);
        }

        if (code >= 500)
            return Unknown($"MES_TRANSPORT:HTTP {code}：{Truncate(body)}");

        if (success == false)
        {
            return new MesDispatchResult(
                MesDispatchKind.Rejected, null, NormalizeRejectCode(failureCode),
                ComposeRejectReason(failureReason, failureCode, code, body), body);
        }

        if (!string.IsNullOrWhiteSpace(workOrderNo))
            return new MesDispatchResult(MesDispatchKind.Accepted, workOrderNo.Trim(), null, null, body);

        // 2xx 但没有工单号 = 没有确认证据（不能当成功，否则回写空号）
        return Unknown($"MES_TRANSPORT:HTTP {code} 应答缺 workOrderNo：{Truncate(body)}");
    }

    private static string? ReadString(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private static bool? ReadBool(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    /// <summary>
    /// MES 拒绝码归一到九码（`TaskDispatchFailureCode.All`）：表外码一律落 `MES_REJECT_UNMAPPED`，
    ///   原码写进 `FailureReason`（列 `nvarchar(max)`，不丢证据）。与 5号位 Adapter 同口径，
    ///   避免 MES 自造码绕过受控词表。
    /// </summary>
    private static string NormalizeRejectCode(string? failureCode)
        => !string.IsNullOrWhiteSpace(failureCode)
           && TaskDispatchFailureCode.All.Contains(failureCode.Trim())
           && !string.Equals(failureCode.Trim(), TaskDispatchFailureCode.MesTransport, StringComparison.Ordinal)
            ? failureCode.Trim()
            : TaskDispatchFailureCode.MesRejectUnmapped;

    private static string ComposeRejectReason(
        string? failureReason, string? failureCode, int httpStatus, string body)
    {
        var reason = string.IsNullOrWhiteSpace(failureReason)
            ? $"MES 拒绝（HTTP {httpStatus}）：{Truncate(body)}"
            : failureReason.Trim();

        if (!string.IsNullOrWhiteSpace(failureCode)
            && !TaskDispatchFailureCode.All.Contains(failureCode.Trim()))
            reason = $"{reason}（MES 原码：{failureCode.Trim()}）";

        return reason;
    }

    private static string Truncate(string? s) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= 500 ? s : s[..500]);

    private static MesDispatchResult Unknown(string reason) =>
        new(MesDispatchKind.Unknown, null, null, reason, null);
}
