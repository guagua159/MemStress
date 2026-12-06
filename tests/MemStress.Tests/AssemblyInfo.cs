using Xunit;

// 测试必须串行：模式内核依赖 [ThreadStatic] _faultPending 与静态 SliceBytes，
// 且 GuardedBuffer 释放后地址即失效。并行执行会让一个测试的注入标志串到另一个测试，
// 或让模式内核读写已释放的哨兵缓冲区——那是测试自身的竞争，不是被测代码的缺陷。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
