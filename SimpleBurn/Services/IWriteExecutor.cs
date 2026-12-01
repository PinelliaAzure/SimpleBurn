using System;
using System.Threading;
using System.Threading.Tasks;
using SimpleBurn.Models;

namespace SimpleBurn.Services;

/// <summary>写入执行方式抽象：GUI 视图模型不关心写入是进程内直写还是提权 worker。</summary>
public interface IWriteExecutor
{
    Task WriteAsync(WriteRequest request, IProgress<WriteProgress> progress, CancellationToken ct);
}

/// <summary>进程内直写：Windows（manifest 已提权），或用户已用 sudo 启动的场景。</summary>
public sealed class DirectWriteExecutor(IDiscService disc) : IWriteExecutor
{
    public Task WriteAsync(WriteRequest request, IProgress<WriteProgress> progress, CancellationToken ct) =>
        disc.WriteAsync(request, progress, ct);
}
