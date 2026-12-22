using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

public sealed class FlashPartition
{
    public int Number;
    public string Name;
    public Guid Id;
    public Guid Type;
    public long Offset;
    public long Size;
    public int Entry;
}

public static class FlashDisk
{
    public static readonly Guid EspType = new Guid("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    public static readonly Guid BasicType = new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
    public static readonly Guid UserdataType = new Guid("1b81e7e6-f50d-419b-a739-2aeef8da3335");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);

    static SafeFileHandle Open(int number, bool write)
    {
        var handle = CreateFile(@"\\.\PhysicalDrive" + number, write ? 0xc0000000u : 0x80000000u, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return handle;
    }

    static byte[] Read(SafeFileHandle handle)
    {
        var buffer = new byte[1048576];
        int returned;
        if (!DeviceIoControl(handle, 0x70050, null, 0, buffer, buffer.Length, out returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (returned < 48 || BitConverter.ToInt32(buffer, 0) != 1) throw new InvalidOperationException("目标不是 GPT 磁盘。");
        var count = BitConverter.ToInt32(buffer, 4);
        if (count < 1 || count > 4096 || 48L + count * 144L > returned) throw new InvalidOperationException("分区结构长度无效。");
        Array.Resize(ref buffer, 48 + count * 144);
        return buffer;
    }

    public static byte[] ReadLayout(int number) { using (var handle = Open(number, false)) return Read(handle); }
    public static Guid GuidAt(byte[] data, int offset)
    {
        var bytes = new byte[16];
        Array.Copy(data, offset, bytes, 0, 16);
        return new Guid(bytes);
    }
    static void Put(byte[] data, int offset, byte[] value) { Array.Copy(value, 0, data, offset, value.Length); }

    public static FlashPartition[] Rows(byte[] layout)
    {
        if (layout.Length < 48 || BitConverter.ToInt32(layout, 0) != 1) throw new InvalidOperationException("GPT 布局无效。");
        var count = BitConverter.ToInt32(layout, 4);
        if (count < 1 || count > 4096 || 48L + count * 144L != layout.Length) throw new InvalidOperationException("GPT 布局长度无效。");
        var rows = new List<FlashPartition>();
        for (var i = 0; i < count; i++)
        {
            var offset = 48 + i * 144;
            var type = GuidAt(layout, offset + 32);
            if (type == Guid.Empty)
            {
                if (BitConverter.ToInt64(layout, offset + 16) != 0) throw new InvalidOperationException("非空分区缺少 GPT 类型。");
                continue;
            }
            if (BitConverter.ToInt32(layout, offset) != 1) throw new InvalidOperationException("分区不是 GPT 类型。");
            rows.Add(new FlashPartition { Number = BitConverter.ToInt32(layout, offset + 24),
                Name = Encoding.Unicode.GetString(layout, offset + 72, 72).TrimEnd('\0'),
                Id = GuidAt(layout, offset + 48), Type = type, Offset = BitConverter.ToInt64(layout, offset + 8),
                Size = BitConverter.ToInt64(layout, offset + 16), Entry = offset });
        }
        rows.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        return rows.ToArray();
    }

    public static FlashPartition Find(byte[] layout, string name) { return Find(Rows(layout), name); }

    static FlashPartition Find(FlashPartition[] rows, string name)
    {
        FlashPartition found = null;
        foreach (var row in rows) if (row.Name == name || name.Equals("esp", StringComparison.OrdinalIgnoreCase) && row.Name.Equals("esp", StringComparison.OrdinalIgnoreCase))
        {
            if (found != null) throw new InvalidOperationException("重复分区名称：" + name);
            found = row;
        }
        if (found == null) throw new InvalidOperationException("缺少分区：" + name);
        return found;
    }

    public static void Validate(byte[] layout, int sector, long diskSize) { CheckedRows(layout, sector, diskSize); }

    static FlashPartition[] CheckedRows(byte[] layout, int sector, long diskSize)
    {
        if (sector != 4096) throw new InvalidOperationException("仅支持 4096 字节逻辑扇区。");
        var rows = Rows(layout);
        var start = BitConverter.ToInt64(layout, 24);
        var length = BitConverter.ToInt64(layout, 32);
        var end = checked(start + length);
        if (GuidAt(layout, 8) == Guid.Empty || start < sector * 2L || start % sector != 0 || diskSize < sector || length <= 0 || end > diskSize - sector || end % sector != 0)
            throw new InvalidOperationException("GPT 可用范围无效。");
        var ids = new HashSet<Guid>();
        var numbers = new HashSet<int>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var cursor = start;
        foreach (var row in rows)
        {
            if (row.Number < 1 || row.Number > BitConverter.ToUInt32(layout, 40) || !numbers.Add(row.Number) ||
                row.Id == Guid.Empty || !ids.Add(row.Id) || row.Name.Length == 0 || !names.Add(row.Name) ||
                row.Size <= 0 || row.Offset < cursor || row.Offset > end - row.Size || row.Offset % sector != 0 || row.Size % sector != 0)
                throw new InvalidOperationException("分区重叠、越界、未对齐或身份重复。");
            cursor = checked(row.Offset + row.Size);
        }
        var userdata = Find(rows, "userdata");
        if (userdata.Type != UserdataType) throw new InvalidOperationException("userdata 分区类型不符。");
        foreach (var row in rows) if (row.Offset > userdata.Offset &&
            !(row.Name.Equals("esp", StringComparison.OrdinalIgnoreCase) && row.Type == EspType || row.Name == "als" && row.Type == BasicType))
            throw new InvalidOperationException("userdata 后存在未知分区。");
        return rows;
    }

    public static byte[] Plan(byte[] before, int sector, long diskSize, long userdataSize, long espSize, string mode)
    {
        var rows = CheckedRows(before, sector, diskSize);
        var userdata = Find(rows, "userdata");
        var end = checked(BitConverter.ToInt64(before, 24) + BitConverter.ToInt64(before, 32));
        bool remove = mode == "Remove";
        if (remove || mode == "Existing")
        {
            var esp = Find(rows, "esp");
            var als = Find(rows, "als");
            if (esp.Type != EspType || als.Type != BasicType || esp.Offset <= userdata.Offset || als.Offset <= userdata.Offset)
                throw new InvalidOperationException("仅支持 userdata 后的 esp 和 als，分区类型及位置必须匹配。");
            if (!remove) return (byte[])before.Clone();
            userdataSize = end - userdata.Offset;
        }
        else if (mode != "Repartition" || userdataSize <= 0 || espSize < 100L * 1024 * 1024 ||
                 espSize > 32768L * 1024 * 1024 || userdataSize % sector != 0 || espSize % sector != 0)
            throw new InvalidOperationException("分区方式或容量无效。");
        var kept = new List<FlashPartition>();
        int number = 0;
        foreach (var row in rows) if (row.Offset <= userdata.Offset)
        {
            if (row.Name.Equals("esp", StringComparison.OrdinalIgnoreCase) || row.Name == "als") throw new InvalidOperationException("ESP 或 als 位于 userdata 之前。");
            kept.Add(row);
            number = Math.Max(number, row.Number);
        }
        int count = kept.Count + (remove ? 0 : 2);
        var after = new byte[48 + count * 144];
        Array.Copy(before, after, 48);
        Put(after, 4, BitConverter.GetBytes(count));
        for (var i = 0; i < kept.Count; i++)
        {
            var offset = 48 + i * 144;
            Array.Copy(before, kept[i].Entry, after, offset, 144);
            after[offset + 28] = 1;
            if (kept[i].Name == "userdata") Put(after, offset + 16, BitConverter.GetBytes(userdataSize));
        }
        if (remove)
        {
            Validate(after, sector, diskSize);
            return after;
        }
        if ((long)number + 2 > BitConverter.ToUInt32(before, 40)) throw new InvalidOperationException("GPT 分区编号空间不足。");
        var espStart = checked(userdata.Offset + userdataSize);
        var alsStart = checked(espStart + espSize);
        if (alsStart > end - 20L * 1024 * 1024 * 1024) throw new InvalidOperationException("Windows 分区不足 20 GiB。");
        var starts = new[] { espStart, alsStart };
        var sizes = new[] { espSize, end - alsStart };
        var types = new[] { EspType, BasicType };
        var names = new[] { "esp", "als" };
        for (var i = 0; i < 2; i++)
        {
            var offset = 48 + (kept.Count + i) * 144;
            Put(after, offset, BitConverter.GetBytes(1));
            Put(after, offset + 8, BitConverter.GetBytes(starts[i]));
            Put(after, offset + 16, BitConverter.GetBytes(sizes[i]));
            Put(after, offset + 24, BitConverter.GetBytes(number + i + 1));
            after[offset + 28] = 1;
            Put(after, offset + 32, types[i].ToByteArray());
            Put(after, offset + 48, Guid.NewGuid().ToByteArray());
            Put(after, offset + 72, Encoding.Unicode.GetBytes(names[i]));
        }
        Validate(after, sector, diskSize);
        return after;
    }

    public static string Describe(byte[] layout)
    {
        var rows = new List<string>();
        foreach (var row in Rows(layout)) rows.Add(row.Number + "|" + row.Id + "|" + row.Type + "|" + row.Name + "|" + row.Offset + "|" + row.Size + "|" + BitConverter.ToUInt64(layout, row.Entry + 64));
        rows.Sort(StringComparer.Ordinal);
        return GuidAt(layout, 8) + "|" + BitConverter.ToInt64(layout, 24) + "|" + BitConverter.ToInt64(layout, 32) + "|" + BitConverter.ToUInt32(layout, 40) + "\n" + string.Join("\n", rows.ToArray());
    }

    public static void Verify(int number, byte[] expected)
    {
        if (Describe(ReadLayout(number)) != Describe(expected)) throw new InvalidOperationException("磁盘分区布局已变化。");
    }

    const int Sector = 4096;

    static uint Crc(byte[] bytes, int length)
    {
        uint crc = uint.MaxValue;
        for (int i = 0; i < length; i++)
        {
            crc ^= bytes[i];
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        }
        return ~crc;
    }

    static byte[] ReadBlocks(Stream disk, long lba, int bytes)
    {
        var data = new byte[bytes];
        disk.Position = checked(lba * Sector);
        if (disk.Read(data, 0, bytes) != bytes) throw new IOException("读取 GPT 不完整。");
        return data;
    }

    static byte[] Header(Stream disk, long lba, long other, byte[] layout)
    {
        var h = ReadBlocks(disk, lba, Sector);
        uint checksum = BitConverter.ToUInt32(h, 16);
        Array.Clear(h, 16, 4);
        long start = BitConverter.ToInt64(layout, 24);
        if (Encoding.ASCII.GetString(h, 0, 8) != "EFI PART" || BitConverter.ToUInt32(h, 8) != 65536 ||
            BitConverter.ToInt32(h, 12) != 92 || Crc(h, 92) != checksum ||
            BitConverter.ToInt64(h, 24) != lba || BitConverter.ToInt64(h, 32) != other ||
            BitConverter.ToInt64(h, 40) != start / Sector ||
            BitConverter.ToInt64(h, 48) != (start + BitConverter.ToInt64(layout, 32)) / Sector - 1 ||
            GuidAt(h, 56) != GuidAt(layout, 8) || BitConverter.ToInt32(h, 84) != 128)
            throw new InvalidOperationException("GPT 表头校验失败，扇区 " + lba);
        return h;
    }

    static bool CheckGpt(FileStream disk, byte[] layout, long size, bool repair)
    {
        var rows = CheckedRows(layout, Sector, size).ToDictionary(r => r.Id);
        long last = size / Sector - 1;
        var h = Header(disk, 1, last, layout);
        long table = BitConverter.ToInt64(h, 72);
        int count = BitConverter.ToInt32(h, 80);
        if (count < 1 || count > 1024 || table < 2 || table > BitConverter.ToInt64(h, 40) - (count + 31) / 32)
            throw new InvalidOperationException("GPT 分区表范围无效。");
        int bytes = (count + 31) / 32 * Sector;
        var entries = ReadBlocks(disk, table, bytes);
        uint crc = BitConverter.ToUInt32(h, 88);
        bool misplaced = Crc(entries, count * 128) != crc;
        if (misplaced)
        {
            if (!repair || table != 5 || count != 32 || BitConverter.ToInt64(h, 40) != 6 ||
                BitConverter.ToInt64(h, 48) != last - 2)
                throw new InvalidOperationException("主 GPT 分区表校验失败，已停止。请检查主表和备份表。");
            var backup = Header(disk, last, 1, layout);
            entries = ReadBlocks(disk, 2, Sector);
            if (BitConverter.ToInt64(backup, 72) != last - 1 || BitConverter.ToInt32(backup, 80) != count ||
                BitConverter.ToUInt32(backup, 88) != crc || Crc(entries, Sector) != crc ||
                !entries.SequenceEqual(ReadBlocks(disk, last - 1, Sector)))
                throw new InvalidOperationException("GPT 主副本不一致，已停止修复。");
        }
        for (int i = 0; i < count * 128; i += 128)
        {
            var type = GuidAt(entries, i);
            if (type == Guid.Empty) continue;
            var id = GuidAt(entries, i + 16);
            FlashPartition part;
            if (!rows.TryGetValue(id, out part) || type != part.Type || Encoding.Unicode.GetString(entries, i + 56, 72).TrimEnd('\0') != part.Name ||
                BitConverter.ToInt64(entries, i + 32) != part.Offset / Sector ||
                BitConverter.ToInt64(entries, i + 40) != (part.Offset + part.Size) / Sector - 1 ||
                BitConverter.ToUInt64(entries, i + 48) != BitConverter.ToUInt64(layout, part.Entry + 64))
                throw new InvalidOperationException("实盘 GPT 与安装计划不符，分区 GUID " + id);
            rows.Remove(id);
        }
        if (rows.Count != 0) throw new InvalidOperationException("实盘 GPT 分区数量与安装计划不符。");
        if (!misplaced) return false;
        Put(h, 72, BitConverter.GetBytes(2L));
        Put(h, 16, BitConverter.GetBytes(Crc(h, 92)));
        disk.Position = Sector;
        disk.Write(h, 0, Sector);
        disk.Flush(true);
        if (!h.SequenceEqual(ReadBlocks(disk, 1, Sector))) throw new IOException("主 GPT 表头修复后回读失败。");
        return true;
    }

    public static void VerifyGpt(int number, byte[] expected, long size)
    {
        using (var disk = new FileStream(Open(number, false), FileAccess.Read))
            CheckGpt(disk, expected, size, false);
    }

    public static bool Apply(int number, byte[] before, byte[] after, long size)
    {
        using (var handle = Open(number, true))
        {
            if (Describe(Read(handle)) != Describe(before)) throw new InvalidOperationException("写入前分区布局已变化。");
            int returned;
            if (!DeviceIoControl(handle, 0x7c054, after, after.Length, null, 0, out returned, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            using (var disk = new FileStream(handle, FileAccess.ReadWrite))
                return CheckGpt(disk, after, size, true);
        }
    }
}
