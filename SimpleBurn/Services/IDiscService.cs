using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SimpleBurn.Models;

namespace SimpleBurn.Services;

/// <summary>平台抽象：列出光驱、探测光盘状态、执行写入。</summary>
public interface IDiscService
{
    /// <summary>列出本机光驱及其中的光盘状态。</summary>
    IReadOnlyList<DiscDevice> ListDevices();

    /// <summary>执行写入（内部按状态决定是否格式化）。</summary>
    Task WriteAsync(WriteRequest request, IProgress<WriteProgress> progress, CancellationToken ct);
}
