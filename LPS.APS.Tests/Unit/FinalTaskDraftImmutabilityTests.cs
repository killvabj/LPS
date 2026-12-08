using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **K06-2 深层不可变守卫**（0号位 v2.13 §4.1）：
/// `FinalTaskDraft` 的对象引用快照要成为**完整不可变快照**，必须同时满足：
/// <list type="number">
///   <item>没有 `List`/`Dictionary`/数组等**嵌套可变集合**属性；</item>
///   <item>所有 setter 均为 `init`（不能事后重新赋值）。</item>
/// </list>
/// 任一新增字段破坏该不变式 ⇒ 本用例红，提醒改用深拷贝/不可变载体，而不是默认为“对象快照=全状态”。
/// </summary>
public class FinalTaskDraftImmutabilityTests
{
    [Fact]
    public void FinalTaskDraft_无嵌套集合且全部init_only()
    {
        var props = typeof(FinalTaskDraft)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance);

        Assert.NotEmpty(props);

        foreach (var p in props)
        {
            var t = p.PropertyType;

            // string 实现 IEnumerable<char>，但它本身不可变，必须排除。
            var isCollection = typeof(IEnumerable).IsAssignableFrom(t) && t != typeof(string);
            Assert.False(isCollection, $"{p.Name} 是集合型属性（{t}）⇒ 对象引用快照不再是完整不可变快照");

            if (p.SetMethod is not null)
            {
                var modifiers = p.SetMethod.ReturnParameter.GetRequiredCustomModifiers();
                Assert.True(
                    modifiers.Contains(typeof(System.Runtime.CompilerServices.IsExternalInit)),
                    $"{p.Name} 的 setter 不是 init-only");
            }
        }
    }
}
