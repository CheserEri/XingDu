using Xunit;

// 协议开关是进程级静态状态，测试间禁用并行避免相互影响。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
