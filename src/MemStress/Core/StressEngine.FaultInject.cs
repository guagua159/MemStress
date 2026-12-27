namespace MemStress.Core;

/// <summary>
/// 故障类型。每种对应真实的 DRAM / IMC 失效模式，依据见各类注释中的 URL。
///
/// 分类学依据：[Memory Fault Models, Complete: From Stuck-At to NPSF](https://www.vlsi.kr/en/memory-fault-models-mbist-matrix-en/)
/// 给出的经典集合是 stuck-at / transition / address decoder / 三类耦合故障（CFst、CFid、CFin）。
/// 本枚举在此基础上补充了总线、突发、间歇三类偏系统侧的失效。
/// </summary>
public enum FaultKind
{
    /// <summary>单字节取反（原有行为，保留兼容）。</summary>
    ByteFlip,
    /// <summary>固定位：某一位恒为 0 或恒为 1。</summary>
    StuckAt,
    /// <summary>单比特翻转：一次读回时某一位取反。</summary>
    BitFlip,
    /// <summary>数据总线 lane 故障：整个 64 位 beat 中同一条 lane 出错。</summary>
    BusLane,
    /// <summary>地址译码故障：写入 A 却出现在 B（别名）。</summary>
    AddressAlias,
    /// <summary>方向性相邻单元耦合：只在邻居为 1 时把目标位拉偏。</summary>
    Coupling,
    /// <summary>整行故障：同一 word-line 上连续一段一起坏。</summary>
    RowStripe,
    /// <summary>多比特突发：连续 8–32 字节同时损坏。</summary>
    Burst,
    /// <summary>间歇性：随机时刻才出现，模拟时序临界。</summary>
    Intermittent
}

/// <summary>
/// 故障注入（仅 --inject-error / --inject-fault 自检使用）。
///
/// 目的：验证**每个模式自己的校验代码**能不能抓到被破坏的数据。
///
/// 为什么需要单独实现（教训）：
/// 早期版本是「写坏一个字节，然后手工构造一条 MemoryError 调 Report()」。
/// 那段代码跟模式完全无关——无论哪个模式、校验逻辑对不对，它都必然产生一条错误记录。
/// 于是「六个模式注入全部检出」这句话虽然是真的，却什么也没证明。
///
/// 现在的做法：各模式在**写完数据、开始校验之前**调用 ApplyFault，
/// 由注入器按故障类型破坏内存，让模式自己的校验去发现。
///
/// 多点注入（关键设计）：单点注入对跨步访问的模式（ModuloX 只校验第 0、20、40… 字节）
/// 几乎必然落空，于是得到「注入了却检出 0 条」的假象。改为在块内**均匀注入多个错点**，
/// 点数按注入粒度取，保证任何子采样模式都会命中至少一个。
/// </summary>
public sealed unsafe partial class StressEngine
{
    private FaultKind _faultKind = FaultKind.ByteFlip;
    /// <summary>
    /// 「本次执行到第几次 ApplyFault 时落地」。[ThreadStatic]：注入只对 worker 0 的块 0 置位，
    /// 但 ApplyFault 被所有 worker 调用；若字段是引擎级共享的，其他 worker 在
    /// 置位到清位的几微秒窗口内撞进来就会「偷走」注入（审计 B 项，实测错误落在块 11）。
    ///
    /// 语义是「第 N 段校验之前注入一次」，N 由 ArmFault 决定（默认第 1 段，
    /// --inject-segment 可指定）。早先是「武装几次就消耗几次」的计数：一个模式有几段
    /// 只有模式自己知道，段数写在调用点之外，两处必然漂移；而且武装多次等于「每段都注入」，
    /// 一旦某段不检测，整轮照样有别的段报错，矩阵反而分不清是哪一段漏了。
    /// 改成「命中第几次调用」后，段号就是唯一口径。
    /// </summary>
    [ThreadStatic]
    private static int _injectAtCall;
    [ThreadStatic]
    private static int _applyCalls;
    private int _faultSerial;   // 每次武装 +1，供间歇故障的「时有时无」
    // 矩阵第 64 格的真实因果计数：旧判据数 errors.csv 里「没出现过的轮次号」，
    // 但 CSV 受每 (块,模式) 200 条上报上限截断，第 2 轮起的大量轮次是被截断而非未注入（假通过）。
    private long _intermittentApplied;
    private long _intermittentSkipped;
    /// <summary>间歇注入中实际落地写入故障的次数（不受 CSV 截断影响）。</summary>
    public long IntermittentApplied => Interlocked.Read(ref _intermittentApplied);
    /// <summary>间歇注入中因 serial % 3 == 0 按周期跳过的次数。</summary>
    public long IntermittentSkipped => Interlocked.Read(ref _intermittentSkipped);

    /// <summary>块内均匀注入的错点数量。足够覆盖任何子采样模式（如 ModuloX 的 1/20 跨步）。</summary>
    private const int MultiPointCount = 64;

    /// <summary>
    /// 一个模式一次完整执行里调用几次 ApplyFault，即「有几个校验段」。
    ///
    /// 这是段数的唯一权威：ArmFault 用它夹取段号，--segmenttest 按它遍历。
    /// 加新模式、或给某模式加一段校验，必须同步改这里——漏改不会有任何报警：
    /// 矩阵只验第 1 段，新段会静默地从未被注入验证过。
    /// </summary>
    internal static int SegmentCount(PatternKind kind) => kind switch
    {
        PatternKind.AddressAsData => 1,
        PatternKind.RandomFill => 1,
        _ => 2,
    };

    /// <summary>
    /// 武装本 (模式, 块) 的注入，落在第 TestOptions.InjectSegment 段校验之前。
    ///
    /// 间歇故障的「时有时无」按**整次执行**决定，不按段决定：按段决定会让同一轮里
    /// 一段注入、一段不注入，于是「某些 pass 完全无错误」这个间歇证据永远不成立
    /// （矩阵第 64 格验的就是它）。serial 每武装一次 +1，每 3 次跳过一次。
    /// </summary>
    private void ArmFault(PatternKind kind)
    {
        _applyCalls = 0;
        _faultSerial++;
        if (_faultKind == FaultKind.Intermittent && _faultSerial % 3 == 0)
        {
            Interlocked.Increment(ref _intermittentSkipped);
            _injectAtCall = 0;
            return;
        }
        int want = _opt.InjectSegment <= 0 ? 1 : _opt.InjectSegment;
        _injectAtCall = Math.Clamp(want, 1, SegmentCount(kind));
    }

    private static void DisarmFault() { _injectAtCall = 0; _applyCalls = 0; }

    /// <summary>
    /// 写入阶段末尾调用。必须在**校验之前**，否则篡改会被后续写入覆盖。
    ///
    /// 只有第 _injectAtCall 次调用真正落地，其余次直接返回：后面的段仍然正常校验，
    /// 只是看到干净数据。要验后面的段，用 --inject-segment k 单独武装
    /// （--segmenttest 会对每个模式的每一段各跑一遍）。
    /// </summary>
    private void ApplyFault(byte* p, long len)
    {
        if (_injectAtCall == 0) return;
        if (++_applyCalls != _injectAtCall) return;
        if (_faultKind == FaultKind.Intermittent) Interlocked.Increment(ref _intermittentApplied);

        switch (_faultKind)
        {
            case FaultKind.ByteFlip: DoByteFlip(p, len); break;
            case FaultKind.StuckAt: DoStuckAt(p, len); break;
            case FaultKind.BitFlip: DoBitFlip(p, len); break;
            case FaultKind.BusLane: DoBusLane(p, len); break;
            case FaultKind.AddressAlias: DoAddressAlias(p, len); break;
            case FaultKind.Coupling: DoCoupling(p, len); break;
            case FaultKind.RowStripe: DoRowStripe(p, len); break;
            case FaultKind.Burst: DoBurst(p, len); break;
            case FaultKind.Intermittent: DoIntermittent(p, len); break;
        }
    }

    /// <summary>
    /// 在块内取第 i 个注入点（i 从 0 起）：均匀步长 + 与 i 相关的相位抖动。
    ///
    /// 为什么需要抖动：纯均匀 `len * i / total` 的步长是 len/64，对 64 MiB 块正好是 1 MiB，
    /// 所有注入点恒 ≡ 0 (mod 64)——永远 64 字节对齐。后果（2026-12-02 实测）：
    ///   - ModuloX 只校验 i ≡ offset (mod 20) 的 20 个 offset，64 个点全落在 mod 20 ∈ {0,4,8,12,16}，
    ///     只覆盖 1/4 的 offset 空间，检出 25~34 而非 64；
    ///   - Burst 的 16 段全从「对齐 + 24」开始，永远不跨 4 KiB 页、不在缓存行首尾；
    ///   - RowStripe 的 16 段全部 64 字节对齐起点，永远不测「坏段从行中间开始」。
    ///
    /// 抖动量 i*37：37 是质数，与 20（ModuloX）、32（向量）、64（缓存行）、8（beat）全互质，
    /// 64 个点一圈下来覆盖所有相位。抖动不随 len 缩放，小块（≥1 MiB）也保留至少 ~2.3 KB 的错位。
    /// 第 0 个点不加抖动（否则首字节永远测不到）。
    /// </summary>
    private static long PointAt(long len, int i, int total) =>
        total <= 0 ? 0 : Math.Clamp(len * i / total + (long)i * 37, 0, Math.Max(0, len - 1));

    /// <summary>原有行为：单字节整体取反。保留以兼容 --inject-error 的历史语义。</summary>
    private void DoByteFlip(byte* p, long len)
    {
        for (int i = 0; i < MultiPointCount; i++) p[PointAt(len, i, MultiPointCount)] ^= 0xFF;
    }

    /// <summary>
    /// 固定位故障（SAF）：单元恒为 0 或恒为 1，写什么都读不回原值。
    /// 依据：[Understanding memory fault models](https://www.embedded.com/understanding-memory-fault-models/)——
    /// 「the logic value of a cell is always 0 or 1」，单元无法保存相反值。
    ///
    /// 极性必须自适应：只做 stuck-at-0 时，若该处原值本来就是 0x00（WalkingOnes/ModuloX 的底色），
    /// `&amp;= 0xFE` 什么也没改，于是得到「注入了却检出 0 条」的假象。
    /// 真实 SAF 两个极性都存在，选一个**确实能改变该字节**的极性才是正确的注入。
    /// </summary>
    private void DoStuckAt(byte* p, long len)
    {
        for (int i = 0; i < MultiPointCount; i++)
        {
            long off = PointAt(len, i, MultiPointCount);
            byte v = p[off];
            // 必须选一个**确实会改变该字节**的极性，否则等于没注入：
            //   v == 0x00 → 注入 stuck-at-1（全 1）
            //   否则       → 注入 stuck-at-0，但清掉的是「确实为 1 的最低位」
            //                （用 v & (v-1) 而不是 v & 0xFE，后者对 0x3C 这类偶数字节无效）
            p[off] = v == 0x00 ? (byte)0xFF : (byte)(v & (v - 1));
        }
    }

    /// <summary>
    /// 单比特翻转：一次读回时某一位取反，模拟漏电 / 保持时间不足。
    /// 依据：[DRAM read disturbance 研究](https://arxiv.org/html/2607.28233v1) 中记录的
    /// 位翻转现象（0→1 与 1→0 都会发生）。
    /// 与 SAF 的区别：翻转是「这一次读到的值与写入的不同」，不是永久固定。
    /// </summary>
    private void DoBitFlip(byte* p, long len)
    {
        for (int i = 0; i < MultiPointCount; i++)
        {
            long off = PointAt(len, i, MultiPointCount);
            p[off] ^= (byte)(1 << (i & 7));   // 每次翻不同的位
        }
    }

    /// <summary>
    /// 数据总线 lane 故障：一条数据 lane 卡在固定电平，**每个** 64 位 beat 的同一字节位置都读到该值。
    /// 依据：[Memory fault models and testing](https://www.edn.com/memory-fault-models-and-testing/)——
    /// 故障可发生在 sense amplifier 或 driver 上，表现为整条数据通道固定。
    ///
    /// 语义是「所有 beat 的 lane 3 都坏」，不是「每 776 字节坏一个 beat」——后者是稀疏单点写，
    /// 与 ByteFlip 无本质区别，只是位置规律。此前那样写在 64 MiB 下产生约 8.5 万个注入点，
    /// 全部被 MaxReportsPerScope=200 截断，矩阵「通过」只证明前 200 个被检出。
    ///
    /// 限定在块的前 4 KiB（512 个 beat）：保持「连续 beat 全坏」的 lane 语义，
    /// 注入量 512 可被逐条上报（去重后仍超 200 上限，但至少不再是「8.5 万里看 200」）。
    /// 对 ModuloX：前 4 KiB 内落在 lane 3 且 ≡ offset (mod 20) 的字节约 100 个，足够检出。
    /// </summary>
    private void DoBusLane(byte* p, long len)
    {
        const int LaneSpanBytes = 4096;
        long span = Math.Min(len, LaneSpanBytes) & ~7L;   // 8 字节对齐，不写半个 beat
        for (long off = 0; off + 8 <= span; off += 8)
        {
            // 与 DoStuckAt 同一个坑：若该处原值就是 0xFF，写 0xFF 等于没注入，会得到
            // 「检出 0 条」的假象。真实 lane 故障两个电平都存在，按原值选一个确实会改变它的：
            //   原 0xFF → 卡低（写 0x00）；否则 → 卡高（写 0xFF）。
            // ModuloX 第二趟极性的底图就是 0xFF，会走卡低分支。
            p[off + 3] = p[off + 3] == 0xFF ? (byte)0x00 : (byte)0xFF;
        }
    }

    /// <summary>
    /// 地址译码故障：读地址 B 返回的是地址 A 的内容（别名）。
    /// 依据：[Memory fault models and testing](https://www.edn.com/memory-fault-models-and-testing/)——
    /// 行/列译码器故障会让不同地址映射到同一存储单元，表现为 B 处读出 A 的值。
    ///
    /// 语义必须是「B 处的值等于 A 处的值」，这正是校验器要抓的东西：B 处期望值是 pattern(b)，
    /// 实际读到 pattern(a)。此前的写法是 `p[b] = p[a]; p[b] ^= 0xFF;`——第二行把第一行覆盖了，
    /// B 处最终是 ~p[a]，既不是别名也不是「B 取反」，与 ByteFlip 在 B 处无法区分。
    /// 矩阵里 AddressAlias 那一行实际上测的是「位置由奇数 PointAt 决定的 ByteFlip」。
    ///
    /// 防无效注入的正确做法：若 A 与 B 原值相等，别名写 `p[b] = p[a]` 等于没改。这时**改 A**
    /// （翻 A 的最低位），再让 B 等于 A——别名语义保持，B 处确实变了。
    /// 对需要「相邻字节不同」的模式（Checkerboard 0x55/0xAA 交替），a/b 相邻时原值必不等，
    /// 自然不会走到改 A 的分支；对均匀底色（MovingInversion 0xA5、WalkingOnes 0x01）则必走。
    /// </summary>
    private void DoAddressAlias(byte* p, long len)
    {
        if (len < 4096) return;
        for (int i = 0; i < MultiPointCount / 2; i++)
        {
            long a = PointAt(len, i * 2, MultiPointCount);
            long b = PointAt(len, i * 2 + 1, MultiPointCount);
            if (a == b) continue;
            if (p[a] == p[b]) p[a] ^= 0x01;   // 原值相等：翻 A，否则别名写等于没改
            p[b] = p[a];                        // 别名：读 B 得到 A
        }
    }

    /// <summary>
    /// 方向性相邻单元耦合故障（CFst）：写邻居时把目标位拉偏，
    /// 且**只在邻居为 1 时发生**——这是现实中最难检出的极性。
    /// 依据：[Memory Fault Models, Complete](https://www.vlsi.kr/en/memory-fault-models-mbist-matrix-en/)——
    /// 耦合故障分 CFst / CFid / CFin，其中 CFst 是「耦合单元的状态固定影响被耦合单元」。
    ///
    /// 为什么要把侵略位强制置 1：故障的定义是「侵略位=1 时受害位被拉偏」。
    /// 若底色本来就是 0（WalkingOnes / ModuloX 的标记位），侵略条件不成立，
    /// 注入就什么都没发生，会得到「检出 0 条」的假象。
    /// 先把侵略位置 1（这正是现实里触发该故障所需的写操作），再拉偏受害位。
    /// 只做单向，因为双向都做会让检测难度虚低。
    /// </summary>
    private void DoCoupling(byte* p, long len)
    {
        for (int i = 0; i < MultiPointCount; i++)
        {
            long off = PointAt(len, i, MultiPointCount);
            long next = off + 1;
            if (next >= len) continue;
            p[off] |= 0x01;      // 侵略位置 1：这是触发 CFst 的前提条件
            p[next] ^= 0x01;     // 受害位被拉偏
        }
    }

    /// <summary>
    /// 整行故障：同一 word-line（同一 DRAM 行）上连续一段一起坏。
    /// 依据：[Revisiting RowHammer](https://arxiv.org/html/2005.13121v2) 指出
    /// 扰动错误在空间上沿行聚集，同一行的多个单元会一起受影响。
    /// 这里用 256 字节的连续段模拟一行内的坏区。
    /// </summary>
    private void DoRowStripe(byte* p, long len)
    {
        const int stripe = 256;
        for (int i = 0; i < MultiPointCount / 4; i++)
        {
            long start = PointAt(len, i * 4, MultiPointCount);
            long end = Math.Min(len, start + stripe);
            for (long off = start; off < end; off++) p[off] ^= 0xFF;
        }
    }

    /// <summary>
    /// 多比特突发错误：连续 8–32 字节同时损坏，模拟 IMC / SoC 侧的不稳定。
    /// 依据：[DRAM read disturbance](https://arxiv.org/html/2607.28233v1) 与
    /// [RowHammer 实验](https://users.ece.cmu.edu/~yoonguk/papers/kim-isca14.pdf) 都记录到
    /// 多比特同时翻转；系统侧（IMC/SoC）不稳定通常表现为整段数据一起错。
    /// 长度取 32 字节，并故意**跨越 32 字节向量边界**，使按向量整体比较的模式必须回退到逐字节定位。
    /// </summary>
    private void DoBurst(byte* p, long len)
    {
        const int burst = 32;
        for (int i = 0; i < MultiPointCount / 4; i++)
        {
            // 起点偏移 24 字节，让 32 字节的坏段横跨两个 32 字节向量
            long start = PointAt(len, i * 4, MultiPointCount) + 24;
            long end = Math.Min(len, start + burst);
            for (long off = start; off < end; off++) p[off] ^= 0xFF;
        }
    }

    /// <summary>
    /// 间歇性故障：只在随机时刻出现，模拟时序临界 / 温度相关的不稳定。
    /// 依据：[Understanding memory fault models](https://www.embedded.com/understanding-memory-fault-models/)——
    /// 间歇故障（intermittent）只在特定条件（电压、温度、时序余量）下出现，是超频不稳的典型表现。
    /// 用 _faultSerial 决定本轮是否注入，保证多轮运行中时有时无。
    /// </summary>
    private void DoIntermittent(byte* p, long len)
    {
        // 注不注入由 ArmFault 按「整次执行」决定（serial % 3 == 0 跳过），
        // 这里只负责落地——判定与落地分开，才不会出现「同一轮里一段注入一段不注入」。
        DoBitFlip(p, len);
    }
}
