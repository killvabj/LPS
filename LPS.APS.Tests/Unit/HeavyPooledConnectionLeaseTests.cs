using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LPS.APS.Engine.Data;
using Microsoft.Data.SqlClient;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 「带闸门的只读池化连接」租约的**归还语义**钉死测试（5号位 2026-12-03 §4.3 指出：
/// 原 <c>OpenPooledConnectionAsync</c> 不过闸 ⇒ 多语句重查询会绕开 8 槽限制）。
///
/// <para>本组只测「闸门归还」这一件纯内存事实（不连库）：租约 Dispose 后槽位必须还回去，
/// 且**重复 Dispose 不得多归还**——多还一次会让闸门槽数凭空变大，等于悄悄取消限流。</para>
/// </summary>
public class HeavyPooledConnectionLeaseTests
{
    private static SqlConnection UnopenedConnection()
        => new("Server=(local);Database=NoSuchDb;Trusted_Connection=true;Connect Timeout=1;");

    [Fact]
    public async Task DisposeAsync_归还闸门槽位()
    {
        using var gate = new SemaphoreSlim(1, 1);
        await gate.WaitAsync();   // 模拟 OpenPooledHeavyConnectionAsync 已占槽

        var lease = new DatabaseConnectionManager.HeavyPooledConnectionLease(UnopenedConnection(), gate);

        await lease.DisposeAsync();

        gate.CurrentCount.Should().Be(1, "释放后槽位必须还回去，否则重查询会被永久拖慢");
        (await gate.WaitAsync(0)).Should().BeTrue();
        gate.Release();
    }

    [Fact]
    public void Dispose_重复调用_只归还一次()
    {
        using var gate = new SemaphoreSlim(1, 1);
        gate.WaitAsync().GetAwaiter().GetResult();

        var lease = new DatabaseConnectionManager.HeavyPooledConnectionLease(UnopenedConnection(), gate);

        lease.Dispose();
        lease.Dispose();   // 第二次不得再 Release
        lease.Dispose();

        gate.CurrentCount.Should().Be(1, "多归还一次会让槽数凭空变大，等于取消限流");
    }

    [Fact]
    public async Task DisposeAsync与Dispose混用_仍只归还一次()
    {
        using var gate = new SemaphoreSlim(1, 1);
        await gate.WaitAsync();

        var lease = new DatabaseConnectionManager.HeavyPooledConnectionLease(UnopenedConnection(), gate);

        lease.Dispose();
        await lease.DisposeAsync();

        gate.CurrentCount.Should().Be(1);
    }
}
