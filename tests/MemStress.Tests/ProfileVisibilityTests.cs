using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// 模式档位与勾选区可见性的一致性。
///
/// 守的不变量：**下拉框显示的档位**与**下面是否摊着自定义勾选框**必须一致。
///
/// 曾经出现过矛盾状态（2026-12-06 修复）：偏好里存着
/// <c>profileIndex=2</c>（自定义）而 <c>patterns=[]</c>（一个都没勾），
/// 恢复时只按 profileIndex 决定可见性、没设下拉框，于是
/// 「下拉框写着快速筛查、下面却摊着一排自定义勾选框」。
/// </summary>
public sealed class ProfileVisibilityTests
{
    /// <summary>
    /// 引擎侧：自定义档一个都没勾时**抛异常**，不再静默按全部模式跑。
    ///
    /// 静默回退的实际后果是跑全部 8 种（含 Retention，静置 5 分钟起步），
    /// 与用户「取消勾选」的意图完全相反。
    /// </summary>
    [Fact]
    public void CustomProfile_WithNoPatterns_Throws()
    {
        var opt = new TestOptions
        {
            Profile = StressProfile.Custom,
            CustomPatterns = Array.Empty<string>()
        };
        Assert.Throws<ArgumentException>(() => opt.Patterns);
    }

    /// <summary>自定义档有勾选时，正常返回那些模式。</summary>
    [Fact]
    public void CustomProfile_WithPatterns_ReturnsThem()
    {
        var opt = new TestOptions
        {
            Profile = StressProfile.Custom,
            CustomPatterns = new[] { "MovingInversion", "Checkerboard" }
        };
        Assert.Equal(new[] { "MovingInversion", "Checkerboard" }, opt.Patterns);
    }

    /// <summary>预设档不受「空勾选」影响——快速档照常返回那 3 种。</summary>
    [Theory]
    [InlineData(StressProfile.Quick)]
    [InlineData(StressProfile.Thorough)]
    public void PresetProfiles_AreNotAffectedByEmptyCustomPatterns(StressProfile profile)
    {
        var opt = new TestOptions { Profile = profile, CustomPatterns = Array.Empty<string>() };
        Assert.NotEmpty(opt.Patterns);
    }

    /// <summary>
    /// <c>OnlyPattern</c>（CLI 的 --pattern）优先于档位：它指定「只跑这一个模式」，
    /// 即使 CustomPatterns 为空也不该报错——矩阵就是这么跑的。
    /// </summary>
    [Fact]
    public void OnlyPattern_OverridesEmptyCustomPatterns()
    {
        var opt = new TestOptions
        {
            Profile = StressProfile.Custom,
            CustomPatterns = Array.Empty<string>(),
            OnlyPattern = "ModuloX"
        };
        Assert.Equal(new[] { "ModuloX" }, opt.Patterns);
    }
}
