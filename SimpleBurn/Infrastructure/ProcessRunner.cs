// 外部进程统一入口：命令行拆成 argv 交给 ArgumentList，不经过 shell。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace SimpleBurn.Infrastructure;

public static class ProcessRunner
{
    public static ProcessStartInfo CreateStartInfo(string fileName, string commandLine)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in SplitArguments(commandLine))
            psi.ArgumentList.Add(arg);
        return psi;
    }

    public static IReadOnlyList<string> SplitArguments(string? commandLine)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(commandLine)) return result;

        var current = new StringBuilder();
        bool inQuotes = false, hasToken = false;
        int i = 0;
        while (i < commandLine.Length)
        {
            char c = commandLine[i];
            if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (hasToken) { result.Add(current.ToString()); current.Clear(); hasToken = false; }
                i++; continue;
            }
            if (c == '\\')
            {
                int slashes = 0;
                while (i < commandLine.Length && commandLine[i] == '\\') { slashes++; i++; }
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    current.Append('\\', slashes / 2);
                    if (slashes % 2 == 0) inQuotes = !inQuotes;
                    else current.Append('"');
                    i++;
                }
                else current.Append('\\', slashes);
                hasToken = true; continue;
            }
            if (c == '"')
            {
                if (inQuotes && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
                { current.Append('"'); i += 2; }
                else { inQuotes = !inQuotes; i++; }
                hasToken = true; continue;
            }
            current.Append(c); hasToken = true; i++;
        }
        if (hasToken) result.Add(current.ToString());
        return result;
    }

    public static string Quote(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        bool needsQuote = false;
        foreach (char c in value)
            if (char.IsWhiteSpace(c) || c == '"') { needsQuote = true; break; }
        if (!needsQuote) return value;

        var sb = new StringBuilder(value.Length + 8);
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0; continue;
            }
            if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
            sb.Append(c);
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }
}
