using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SimpleBurn.Models;

namespace SimpleBurn.Services;

/// <summary>
/// 文件名 / 路径兼容性检查。
/// ISO 9660 + Joliet 对名字与目录深度有限制，超限后部分读取器（尤其 Windows
/// 资源管理器）会看不到或截断文件；这里在写入前给出警告。
/// </summary>
public static class NameCompatibilityChecker
{
    /// <summary>Joliet 单个名字组件上限（UCS-2 字符）。</summary>
    public const int MaxComponentLength = 64;

    /// <summary>ISO 9660 目录层级上限（超出依赖 Rock Ridge 的深路径迁移）。</summary>
    public const int MaxDepth = 8;

    /// <summary>Windows 保留/非法字符（在 mac/Linux 合法，但 Windows 读盘时会出问题）。</summary>
    private static readonly char[] WindowsInvalid = { '<', '>', ':', '"', '|', '?', '*' };

    /// <summary>返回所有警告（不阻断写入）；最多返回 10 条。</summary>
    public static IReadOnlyList<string> Check(IEnumerable<PendingFile> files)
    {
        var warnings = new List<string>();
        foreach (var file in files)
        {
            string root = file.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string rel = file.IsDirectory ? string.Empty : Path.GetFileName(root);

            if (file.IsDirectory)
            {
                foreach (string sub in EnumerateRelativePaths(root))
                {
                    Collect(warnings, sub, $"{file.Name}/{sub}");
                    if (warnings.Count >= 10) return warnings;
                }
            }
            else
            {
                Collect(warnings, rel, file.Name);
                if (warnings.Count >= 10) return warnings;
            }
        }
        return warnings;
    }

    private static void Collect(List<string> warnings, string relativePath, string displayPath)
    {
        string[] components = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (components.Length > MaxDepth)
        {
            warnings.Add($"目录层级过深（>{MaxDepth} 层，Windows 可能读不到）：{displayPath}");
            return;
        }
        foreach (string component in components)
        {
            if (component.Length > MaxComponentLength)
            {
                warnings.Add($"名字超过 {MaxComponentLength} 字符（Joliet 上限）：{displayPath}");
                return;
            }
            if (component.IndexOfAny(WindowsInvalid) >= 0)
            {
                warnings.Add($"名字含 Windows 不兼容字符（<>:\"|?*）：{displayPath}");
                return;
            }
            if (component.EndsWith('.'))
            {
                warnings.Add($"名字以点结尾（Windows 读盘会被截断）：{displayPath}");
                return;
            }
        }
    }

    /// <summary>枚举目录下所有文件的相对路径（深度上限 MaxDepth，条数上限 500）。</summary>
    private static IEnumerable<string> EnumerateRelativePaths(string directory)
    {
        var stack = new Stack<(string Dir, string Rel)>();
        stack.Push((directory, string.Empty));
        int count = 0;
        while (stack.Count > 0 && count < 500)
        {
            var (dir, rel) = stack.Pop();
            // 枚举放在 try 外收集（迭代器里不能 yield return 于 catch 块内）。
            var entries = new List<string>();
            try { entries.AddRange(Directory.EnumerateFileSystemEntries(dir)); }
            catch { /* 权限不足等，跳过 */ }

            foreach (string entry in entries)
            {
                string name = Path.GetFileName(entry);
                string childRel = rel.Length == 0 ? name : rel + "/" + name;
                if (Directory.Exists(entry))
                {
                    // 走得比限制更深几层，让 Collect 能看到超深路径并给出警告（而不是悄悄漏掉）。
                    if (childRel.Split('/').Length < MaxDepth * 2) stack.Push((entry, childRel));
                }
                else
                {
                    count++;
                    yield return childRel;
                }
            }
        }
    }
}
