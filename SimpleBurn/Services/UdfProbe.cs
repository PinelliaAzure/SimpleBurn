using System;
using System.Text;

namespace SimpleBurn.Services;

/// <summary>探测结论：决定界面显示哪种状态卡。</summary>
public enum ProbeKind
{
    /// <summary>设备或扇区读不到（可能无盘）。</summary>
    Unreadable,
    /// <summary>没有 UDF 锚点，也没有 ISO9660 卷描述符 → 空白盘。</summary>
    Blank,
    /// <summary>UDF 2.01 → 可直接追加。</summary>
    Udf201,
    /// <summary>有 UDF 但版本不是 2.01（常见 2.50）→ 需重格。</summary>
    UdfOther,
    /// <summary>有 ISO9660/其他数据但无 UDF → 需重格。</summary>
    NonUdfData
}

public sealed record ProbeResult(ProbeKind Kind, ushort Revision, string VolumeLabel)
{
    public bool IsUdf201 => Kind == ProbeKind.Udf201;
    public static ProbeResult Of(ProbeKind kind) => new(kind, 0, string.Empty);
}

/// <summary>
/// 直接读光盘原始扇区解析 UDF 锚点（AVDP）与逻辑卷描述符（LVD），
/// 从 domain identifier 里取 UDF revision。这样就不需要先挂载，也不依赖各平台挂载工具的输出差异。
/// </summary>
/// <remarks>
/// 扇区布局（均为小端）：
/// - LBA 16 的 AVDP：tag id=2；偏移 16 是主卷描述符序列的起始 LBA，偏移 20 是长度。
/// - LVD：tag id=9；偏移 32 是 128 字节卷标 dstring；偏移 228 是 UDF revision（0x0201 / 0x0250）。
/// </remarks>
public static class UdfProbe
{
    public const int SectorSize = 2048;
    public const int AvdpSector = 16;
    private const ushort AvdpTag = 2;
    private const ushort LvdTag = 9;
    private const ushort Udf201Revision = 0x0201;
    private const byte DStringUtf16 = 0x10;

    /// <summary>
    /// 用回调读取扇区，避免把文件 IO 与解析绑在一起，便于单测注入假数据。
    /// read(lba, sectorCount) 返回至少 sectorCount * SectorSize 字节。
    /// </summary>
    public static ProbeResult Probe(Func<int, int, byte[]> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        byte[] anchor;
        try { anchor = read(AvdpSector, 1); }
        catch { return ProbeResult.Of(ProbeKind.Unreadable); }
        if (anchor.Length < 24) return ProbeResult.Of(ProbeKind.Unreadable);

        ushort tag = ReadU16(anchor, 0);

        if (tag == AvdpTag)
        {
            uint mainLba = ReadU32(anchor, 16);
            uint mainLength = ReadU32(anchor, 20);
            if (mainLength > 0 && mainLba < int.MaxValue)
            {
                try
                {
                    int count = (int)Math.Clamp(mainLength, 1, 64);
                    byte[] vds = read((int)mainLba, count);
                    var lvd = FindLvd(vds);
                    if (lvd is not null)
                    {
                        ushort revision = ReadU16(vds, lvd.Value + 228);
                        string label = DecodeDString(vds, lvd.Value + 32);
                        var kind = revision == Udf201Revision
                            ? ProbeKind.Udf201
                            : ProbeKind.UdfOther;
                        return new ProbeResult(kind, revision, label);
                    }
                }
                catch { /* 读不到描述符序列就退化成按其它特征判断 */ }
            }
        }

        // ISO9660 主卷描述符：扇区 16 起，字节 1..5 为 "CD001"。
        bool hasIso = HasIsoDescriptor(anchor);
        if (!hasIso)
        {
            try
            {
                byte[] next = read(AvdpSector + 1, 1);
                hasIso = HasIsoDescriptor(next);
            }
            catch { /* 读不到就按空白处理 */ }
        }

        return ProbeResult.Of(hasIso ? ProbeKind.NonUdfData : ProbeKind.Blank);
    }

    private static int? FindLvd(byte[] vds)
    {
        for (int off = 0; off + 256 <= vds.Length; off += 4)
        {
            if (ReadU16(vds, off) != LvdTag) continue;
            // 用 domain identifier 里的固定串 "OSTA UDF Compliant" 二次校验，避免误判。
            if (off + 228 > vds.Length) continue;
            if (ContainsAscii(vds, off + 196, "OSTA UDF Compliant"))
                return off;
        }
        return null;
    }

    private static bool HasIsoDescriptor(byte[] sector)
    {
        if (sector.Length < 6) return false;
        return sector[1] == (byte)'C' && sector[2] == (byte)'D' &&
               sector[3] == (byte)'0' && sector[4] == (byte)'0' && sector[5] == (byte)'1';
    }

    private static bool ContainsAscii(byte[] data, int offset, string text)
    {
        if (offset < 0 || offset + text.Length > data.Length) return false;
        for (int i = 0; i < text.Length; i++)
            if (data[offset + i] != (byte)text[i]) return false;
        return true;
    }

    private static ushort ReadU16(byte[] data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadU32(byte[] data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) |
               (data[offset + 2] << 16) | (data[offset + 3] << 24));

    /// <summary>解码 UDF dstring：0x10 表示 UTF-16BE，否则按 ASCII。</summary>
    internal static string DecodeDString(byte[] data, int offset)
    {
        if (offset < 0 || offset >= data.Length) return string.Empty;
        try
        {
            if (data[offset] == DStringUtf16)
            {
                var chars = new char[63];
                int n = 0;
                for (int i = offset + 1; i + 1 < data.Length && n < chars.Length; i += 2)
                {
                    ushort code = (ushort)((data[i] << 8) | data[i + 1]);
                    if (code == 0) break;
                    chars[n++] = (char)code;
                }
                return new string(chars, 0, n);
            }
            int start = offset + 1;
            int end = start;
            while (end < data.Length && data[end] != 0) end++;
            return Encoding.ASCII.GetString(data, start, Math.Min(end, start + 127) - start).Trim();
        }
        catch { return string.Empty; }
    }
}
