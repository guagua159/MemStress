namespace MemStress.Core;

/// <summary>
/// y-cruncher 一次运行的结局。**独立工具页与交叉验证必须共用这一个判定**：
/// 早先两边各写一套条件（独立页只把负退出码当中止、交叉验证要求退出码为 0），
/// 同一组输入可以得出「通过」与「不通过」两个结论。
/// </summary>
public enum YcOutcome
{
    /// <summary>日志有 Passed、有结束标记、无失败、正常退出、未超时——五项齐全才算通过。</summary>
    Pass,
    /// <summary>日志里出现过失败措辞。</summary>
    Failed,
    /// <summary>被中止：用户取消、外部终止或超时强杀。测试没跑完，不能算通过。</summary>
    Aborted,
    /// <summary>无法判定：有 Passed 也好、没有也好，证据不足（未见结束标记、非零退出码、无 Passed）。</summary>
    Unknown
}

/// <summary>
/// y-cruncher 结果的统一判定入口。判定条件只写这一处，
/// 调用方拿 <see cref="YcOutcome"/> 去渲染文案或填 <c>CrossCheckResult.Passed</c>。
///
/// 为什么「未见结束标记」与「非零退出码」都必须挡在通过之外：
/// 日志里出现一行 Passed 只证明**某一轮**过了，不证明整场跑完。
/// 进程被外部杀掉、日志写到一半、工具以非零码退出时，早先那行 Passed 仍然留在文件里，
/// 拿它当整场结论就是把「跑了一部分」说成「跑完且通过」。
/// </summary>
public static class YcVerdict
{
    /// <summary>
    /// 判定一次运行。
    /// </summary>
    /// <param name="exitCode">进程退出码。负数表示被中止。</param>
    /// <param name="timedOut">是否超过「时限 + 宽限」被强制收尾。</param>
    /// <param name="sawFailure">日志里出现过失败措辞。</param>
    /// <param name="sawPassed">日志里出现过至少一行 Passed。</param>
    /// <param name="sawFinished">日志里出现过结束标记（Test Finished）。</param>
    public static YcOutcome Classify(int exitCode, bool timedOut, bool sawFailure, bool sawPassed, bool sawFinished)
    {
        // 日志里已经出现过失败措辞，就是实打实的不通过证据：
        // 随后进程被杀、超时强杀或被用户中止，都不能把「已经失败」洗成「只是中止」。
        if (sawFailure) return YcOutcome.Failed;
        if (exitCode < 0) return YcOutcome.Aborted;
        if (timedOut) return YcOutcome.Aborted;
        if (!sawFinished) return YcOutcome.Unknown;
        if (exitCode != 0) return YcOutcome.Unknown;
        if (!sawPassed) return YcOutcome.Unknown;
        return YcOutcome.Pass;
    }

    /// <summary>按 <see cref="ExternalTool.RunResult"/> 判定。</summary>
    public static YcOutcome Classify(ExternalTool.RunResult r) =>
        Classify(r.ExitCode, r.TimedOut, r.SawFailure, r.SawPassed, r.SawFinished);
}
