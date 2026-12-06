using System.Runtime.InteropServices;
using MemStress.Core;

namespace MemStress.Tests;

/// <summary>
/// 带哨兵页的测试缓冲区：<c>VirtualAlloc</c> 一段「数据区 + 尾部一个 <c>PAGE_NOACCESS</c> 页」，
/// 把数据区对齐到页边界，使它紧贴哨兵页。
///
/// **为什么需要它**：模式内核的越界写如果落在可写内存上，会静默污染数据并被
/// 后续校验报成「假内存错误」——那正是 Retention 那个 32 字节越界写当初的真实表现，
/// 靠人工逐行复核才被发现。紧贴哨兵页之后，任何越过 <c>len</c> 的写/读都会当场
/// 触发访问违例（<see cref="System.AccessViolationException"/>），
/// 把「静默内存破坏」变成「测试必然失败」。
///
/// 内存布局（以 4 KiB 页为例，len 为页大小的整数倍）：
/// <code>
///   [ 数据区 len 字节 ][ PAGE_NOACCESS 1 页 ]
///   ^base               ^guard
/// </code>
/// </summary>
internal sealed unsafe class GuardedBuffer : IDisposable
{
    private const uint MEM_COMMIT = 0x1000;
    private const uint MEM_RESERVE = 0x2000;
    private const uint MEM_RELEASE = 0x8000;
    private const uint PAGE_READWRITE = 0x04;
    private const uint PAGE_NOACCESS = 0x01;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(IntPtr lpAddress, nuint dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFree(IntPtr lpAddress, nuint dwSize, uint dwFreeType);

    private static readonly int PageSize = Environment.SystemPageSize;
    private IntPtr _raw;
    private long _dataLen;

    public byte* Base { get; private set; }
    public long Length => _dataLen;
    public MemoryBlock Block { get; private set; }

    /// <summary>
    /// 分配 <paramref name="dataLen"/> 字节可写数据区 + 1 个不可访问的哨兵页。
    /// <paramref name="dataLen"/> 会被向上取整到页大小（否则数据区尾部落不进整页，
    /// 哨兵页就拦不住最后几个字节的越界）。
    /// </summary>
    public GuardedBuffer(long dataLen, int blockIndex = 0)
    {
        long aligned = ((dataLen + PageSize - 1) / PageSize) * PageSize;
        long total = aligned + PageSize;
        _raw = VirtualAlloc(IntPtr.Zero, (nuint)total, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (_raw == IntPtr.Zero)
            throw new InvalidOperationException($"VirtualAlloc 失败，err={Marshal.GetLastWin32Error()}");

        // 最后一页改成不可访问。数据区紧贴它，越界 1 字节就会崩。
        IntPtr guard = _raw + (nint)aligned;
        if (!VirtualProtect(guard, (nuint)PageSize, PAGE_NOACCESS, out _))
        {
            int err = Marshal.GetLastWin32Error();
            VirtualFree(_raw, 0, MEM_RELEASE);
            _raw = IntPtr.Zero;
            throw new InvalidOperationException($"VirtualProtect 失败，err={err}");
        }

        Base = (byte*)_raw;
        _dataLen = dataLen;
        // 块对象只为满足模式内核的 MemoryBlock 参数；Base/Size 指向本缓冲区，
        // 绝不能对它调 Release（那会 VirtualFree 测试自己的内存）。
        Block = new MemoryBlock { Index = blockIndex, Base = Base, Size = dataLen };
    }

    /// <summary>填充整个数据区（用于测试前准备已知底色）。</summary>
    public void Fill(byte value)
    {
        for (long i = 0; i < _dataLen; i++) Base[i] = value;
    }

    /// <summary>读回数据区前 n 字节。</summary>
    public byte[] Read(long offset, int count)
    {
        var buf = new byte[count];
        for (int i = 0; i < count; i++) buf[i] = Base[offset + i];
        return buf;
    }

    public void Dispose()
    {
        if (_raw == IntPtr.Zero) return;
        VirtualFree(_raw, 0, MEM_RELEASE);
        _raw = IntPtr.Zero;
        Base = null;
    }
}
