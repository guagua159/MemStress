using System.Runtime.InteropServices;
using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// 越界守卫测试：每个模式内核都必须在 <c>[base, base+len)</c> 内完成全部读写。
///
/// 守的是一类**静默**缺陷：越界写落在可写内存上时不会崩，只会让后续校验把
/// 「程序自己写坏的数据」报成「被测内存的故障」。Retention 那个 32 字节越界写
/// （<c>WriteRetentionPattern</c> 的 <c>i + 4 &lt;= count</c> 守卫写错）正是这样被发现的——
/// 靠人工逐行复核，而矩阵与 12 项自检都抓不到它（矩阵只验证「注入了能否检出」，
/// 不验证「有没有写坏隔壁」）。
///
/// 这里用 <see cref="GuardedBuffer"/> 把数据区紧贴一个 <c>PAGE_NOACCESS</c> 页：
/// 任何越过 <c>len</c> 的访问都会当场抛 <see cref="AccessViolationException"/>，
/// 「静默内存破坏」变成「测试必然失败」。
/// </summary>
public sealed unsafe class PatternBoundsTests
{
    /// <summary>
    /// 每个模式在多种长度下都不得越界。
    ///
    /// 长度取这些值的原因：
    /// · 1 页（4 KiB）——最小可分配单位，覆盖「刚好整页」的边界；
    /// · 1 MiB + 32 —— 覆盖向量循环的 128 字节步长跨越块尾的边界；
    /// · 64 KiB + 4096 —— 覆盖非页对齐长度下尾部补齐循环；
    /// · 2 页 —— 覆盖切片大于数据区时的单切片路径。
    /// </summary>
    [Theory]
    [InlineData(PatternKind.MovingInversion)]
    [InlineData(PatternKind.AddressAsData)]
    [InlineData(PatternKind.RandomFill)]
    [InlineData(PatternKind.BlockCopy)]
    [InlineData(PatternKind.WalkingOnes)]
    [InlineData(PatternKind.Checkerboard)]
    [InlineData(PatternKind.ModuloX)]
    [InlineData(PatternKind.Retention)]
    public void Pattern_DoesNotWriteOrReadPastBufferEnd(PatternKind kind)
    {
        long[] lengths = { 4096, 4096 * 2, (1 << 20) + 32, 65536 + 4096 };

        foreach (long len in lengths)
        {
            using var buf = new GuardedBuffer(len);
            var engine = NewEngine();
            var errors = new List<MemoryError>();
            engine.ErrorFound += e => errors.Add(e);

            // 越界访问会以 AccessViolationException 终止进程（.NET 默认不捕获硬件异常），
            // 所以这里不用 Assert 包裹：能走到下一行就说明没有越界。
            engine.RunPatternForTest(kind, buf.Base, len, buf.Block, pass: 1);

            // 干净内存上不应产生任何错误：有错误说明模式自己的校验有 bug。
            // 注意消息里不能直接索引 errors[0]——C# 的插值字符串是**先求值**的，
            // errors 为空时会先抛 ArgumentOutOfRangeException，把真实断言掩盖成测试自身崩溃。
            Assert.True(errors.Count == 0, errors.Count == 0
                ? ""
                : $"{kind} @ len={len} 在干净内存上报了 {errors.Count} 条错误" +
                  $"（首条：偏移 0x{errors[0].OffsetInBlock:X} 期望 0x{errors[0].Expected:X16} 实际 0x{errors[0].Actual:X16}）");
        }
    }

    /// <summary>
    /// Retention 的越界写曾经是 <c>i + 4 &lt;= count</c> 守卫写错导致的 32 字节越界。
    /// 这里单独钉住这个回归：长度取 8 的倍数（Retention 的向量循环按 ulong 计），
    /// 且让 <c>count</c> 落在「最后一次迭代会写出 q+count」的区间内。
    /// </summary>
    [Theory]
    [InlineData(4096)]
    [InlineData(65536)]
    [InlineData(1 << 20)]
    public void Retention_DoesNotWritePastBufferEnd(long len)
    {
        using var buf = new GuardedBuffer(len);
        var engine = NewEngine();
        engine.RunPatternForTest(PatternKind.Retention, buf.Base, len, buf.Block, pass: 1);
        // 走到这里 = 没有越界。哨兵页会把越界变成进程终止，测试就永远不会绿。
    }

    /// <summary>
    /// 哨兵页本身必须有效：若 <see cref="GuardedBuffer"/> 没把最后一页设成不可访问，
    /// 上面所有测试都会假绿。
    ///
    /// **不能用 <c>Assert.Throws&lt;AccessViolationException&gt;</c> 验**：.NET 不允许托管代码
    /// 捕获访问违例，AV 会直接终止测试宿主进程（实测：本测试当初这么写，整个测试运行被
    /// 「测试主机进程崩溃」中止，11 个测试里 8 个被连带判失败）。
    /// 改为查 Win32 的 <c>VirtualQuery</c>：哨兵页的保护属性必须含 <c>PAGE_NOACCESS</c>。
    /// </summary>
    [Fact]
    public void GuardPage_IsActuallyNoAccess()
    {
        using var buf = new GuardedBuffer(4096);
        IntPtr guard = (IntPtr)buf.Base + 4096;
        var info = new MEMORY_BASIC_INFORMATION();
        int written = VirtualQuery(guard, ref info, (nuint)Marshal.SizeOf<MEMORY_BASIC_INFORMATION>());
        Assert.True(written > 0, "VirtualQuery 失败，哨兵页状态未知");
        Assert.Equal(PAGE_NOACCESS, info.Protect);
        // 数据区本身必须可写，否则上面的模式测试是在写保护区，同样没有意义。
        var data = new MEMORY_BASIC_INFORMATION();
        Assert.True(VirtualQuery((IntPtr)buf.Base, ref data, (nuint)Marshal.SizeOf<MEMORY_BASIC_INFORMATION>()) > 0);
        Assert.Equal(PAGE_READWRITE, data.Protect);
    }

    private const uint PAGE_NOACCESS = 0x01;
    private const uint PAGE_READWRITE = 0x04;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_BASIC_INFORMATION
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int VirtualQuery(IntPtr lpAddress, ref MEMORY_BASIC_INFORMATION lpBuffer, nuint dwLength);

    private static StressEngine NewEngine()
    {
        // 时长设 1 秒：Retention 的 Settle 会按「配置时长 − 已运行」夹取，
        // 于是静置被压到约 1 秒，测试不会睡满 180 秒的下限。
        return new StressEngine(new TestOptions
        {
            DurationSeconds = 1,
            RetentionSeconds = 1,
            OnlyPattern = "Retention"
        });
    }
}
