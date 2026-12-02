using System.Net;
using System.Text;
using System.Text.Json;
using LPS.APS.Core.Interfaces;
using LPS.APS.Engine.Services.Sync;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 加工 MES 出站客户端纯单测（无网络）：报文取字段、三态映射、未配置不外呼。
/// 契约：加工与组装是两套接口（Owner 2026-11-23/12-01），加工报文只要首工序/型号/数量/部门/设备。
/// </summary>
public class MachiningMesDispatchClientTests
{
    private sealed class StubClient : MachiningMesDispatchClient
    {
        public List<(string Url, string Json)> Calls { get; } = new();
        public Func<HttpResponseMessage>? Responder { get; set; }

        public StubClient(IConfiguration config)
            : base(config, NullLogger<MachiningMesDispatchClient>.Instance) { }

        protected override Task<HttpResponseMessage> SendAsync(string baseUrl, string json, CancellationToken ct)
        {
            Calls.Add((baseUrl, json));
            return Task.FromResult(Responder?.Invoke()
                ?? Json(HttpStatusCode.OK, """{"success":true,"workOrderNo":"MO-TEST"}"""));
        }
    }

    private static IConfiguration Cfg(string? baseUrl = "http://mes.test/machining/create")
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MesDispatch:Machining:BaseUrl"] = baseUrl,
            })
            .Build();

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static MachiningWorkOrderRequest Req() => new(
        ReferenceNo: "17367276|BJ_MACH|999692",
        ProductionInstructionNo: "17367276",
        StageCode: "BJ_MACH",
        SourcePlanVersionId: 999692,
        MaterialCode: "WIP-C5G32-03FAR422",
        MaterialSpec: "C5G32-03FAR422",
        FirstOperationCode: "J101",
        FirstOperationName: "切断",
        Quantity: 1050m,
        Uom: "PS",
        FactoryCode: "BJ",
        ProductionDepartmentCode: "BJ_MACH_机加2-10号740HL",
        ResourceCode: "EQ-A12",
        PlannedStartTime: new DateTime(2026, 12, 1, 8, 0, 0),
        PlannedEndTime: new DateTime(2026, 12, 2, 18, 0, 0));

    [Fact]
    public async Task 未配置端点_不外呼_返回Unknown()
    {
        var stub = new StubClient(Cfg(baseUrl: ""));

        var result = await stub.CreateWorkOrderAsync(Req(), CancellationToken.None);

        Assert.Equal(MesDispatchKind.Unknown, result.Kind);
        Assert.Contains("NOT_CONFIGURED", result.FailureReason);
        Assert.Empty(stub.Calls);
    }

    [Fact]
    public async Task 受理_返回工单号()
    {
        var stub = new StubClient(Cfg());

        var result = await stub.CreateWorkOrderAsync(Req(), CancellationToken.None);

        Assert.Equal(MesDispatchKind.Accepted, result.Kind);
        Assert.Equal("MO-TEST", result.MesWorkOrderNo);
        Assert.Single(stub.Calls);
    }

    [Fact]
    public async Task 报文包含加工所需字段()
    {
        var stub = new StubClient(Cfg());

        await stub.CreateWorkOrderAsync(Req(), CancellationToken.None);

        using var doc = JsonDocument.Parse(stub.Calls[0].Json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(1, doc.RootElement.GetArrayLength());
        var root = doc.RootElement[0];
        Assert.Equal("17367276", root.GetProperty("productionInstructionNo").GetString());
        Assert.Equal("BJ_MACH", root.GetProperty("stageCode").GetString());
        Assert.Equal(999692, root.GetProperty("sourcePlanVersionId").GetInt32());
        Assert.Equal("C5G32-03FAR422", root.GetProperty("materialSpec").GetString());
        Assert.Equal("J101", root.GetProperty("firstOperationCode").GetString());
        Assert.Equal("切断", root.GetProperty("firstOperationName").GetString());
        Assert.Equal(1050m, root.GetProperty("quantity").GetDecimal());
        Assert.Equal("BJ", root.GetProperty("factoryCode").GetString());
        Assert.Equal("BJ_MACH_机加2-10号740HL", root.GetProperty("productionDepartmentCode").GetString());
        Assert.Equal("EQ-A12", root.GetProperty("resourceCode").GetString());
        Assert.Equal("17367276|BJ_MACH|999692", root.GetProperty("referenceNo").GetString());
        // 工艺路线/PV 之外的内部键不得出网
        Assert.False(root.TryGetProperty("routeCode", out _));
        Assert.False(root.TryGetProperty("pathId", out _));
        Assert.False(root.TryGetProperty("sourceTaskIds", out _));
    }

    [Fact]
    public async Task 明确拒绝_4xx_落Rejected并带拒绝码()
    {
        var stub = new StubClient(Cfg());
        stub.Responder = () => Json(HttpStatusCode.BadRequest,
            """{"success":false,"failureCode":"QTY_MISMATCH","failureReason":"超出可开量"}""");

        var result = await stub.CreateWorkOrderAsync(Req(), CancellationToken.None);

        Assert.Equal(MesDispatchKind.Rejected, result.Kind);
        Assert.Equal("QTY_MISMATCH", result.FailureCode);
        Assert.Contains("超出可开量", result.FailureReason);
    }

    [Fact]
    public async Task 表外拒绝码_归一为MES_REJECT_UNMAPPED并保留原码()
    {
        var stub = new StubClient(Cfg());
        stub.Responder = () => Json(HttpStatusCode.BadRequest,
            """{"success":false,"failureCode":"SOMETHING_NEW","failureReason":"MES 侧新码"}""");

        var result = await stub.CreateWorkOrderAsync(Req(), CancellationToken.None);

        Assert.Equal(MesDispatchKind.Rejected, result.Kind);
        Assert.Equal("MES_REJECT_UNMAPPED", result.FailureCode);
        Assert.Contains("SOMETHING_NEW", result.FailureReason);
    }

    [Fact]
    public async Task 服务端5xx_归Unknown可重试()
    {
        var stub = new StubClient(Cfg());
        stub.Responder = () => Json(HttpStatusCode.InternalServerError, """{"message":"boom"}""");

        var result = await stub.CreateWorkOrderAsync(Req(), CancellationToken.None);

        Assert.Equal(MesDispatchKind.Unknown, result.Kind);
    }

    [Fact]
    public async Task 受理但缺工单号_归Unknown不当成功()
    {
        var stub = new StubClient(Cfg());
        stub.Responder = () => Json(HttpStatusCode.OK, """{"success":true}""");

        var result = await stub.CreateWorkOrderAsync(Req(), CancellationToken.None);

        Assert.Equal(MesDispatchKind.Unknown, result.Kind);
        Assert.Null(result.MesWorkOrderNo);
    }

    [Fact]
    public async Task 兼容result信封与别名()
    {
        var stub = new StubClient(Cfg());
        stub.Responder = () => Json(HttpStatusCode.OK,
            """{"result":{"success":true,"mesWorkOrderNo":"MO-NESTED"}}""");

        var result = await stub.CreateWorkOrderAsync(Req(), CancellationToken.None);

        Assert.Equal(MesDispatchKind.Accepted, result.Kind);
        Assert.Equal("MO-NESTED", result.MesWorkOrderNo);
    }
}
