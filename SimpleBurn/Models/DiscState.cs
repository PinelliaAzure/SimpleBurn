namespace SimpleBurn.Models;

/// <summary>光盘状态：由探测自动得出，用户不需要选择模式。</summary>
public enum DiscState
{
    /// <summary>没有光盘或没有可用光驱。</summary>
    NoDisc,
    /// <summary>空白可擦写盘：首次写入时自动初始化为 UDF 2.01。</summary>
    Blank,
    /// <summary>已是 UDF 2.01：直接追加，无需格式化。</summary>
    ReadyUdf201,
    /// <summary>有数据但不是 UDF 2.01：写入前需弹窗确认格式化。</summary>
    NeedsFormat,
    /// <summary>不支持的一次性介质（DVD-R/CD-R 等）：无法反复追加。</summary>
    NotRewritable
}
