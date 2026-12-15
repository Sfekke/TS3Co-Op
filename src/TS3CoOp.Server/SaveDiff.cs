using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace TS3CoOp.Server
{
    // Measurement only (round 10): how much of a new save could be rebuilt from the previous one, if we sent only what changed.
    // Three ways, per file and in total: fixed 64 KB chunks, content-defined chunks (FastCDC-style gear hash, ~16 KB average),
    // and per DBPF resource (a .package is an index of resources keyed by Type/Group/Instance; unchanged resource = same bytes).
    // Logged to the console and to save-diff.log next to the server. Nothing about the transfer changes.
    internal static class SaveDiff
    {
        sealed class FileInfo2
        {
            public long Size;
            public HashSet<string> Fixed = new HashSet<string>();
            public HashSet<string> Cdc = new HashSet<string>();
            public Dictionary<string, string>? Resources;   // "type:group:instance" -> hash; null = not a DBPF package
        }

        static Dictionary<string, FileInfo2>? previous;   // the last measured save, by relative file name
        static readonly object gate = new object();

        const int FixedSize = 64 * 1024;
        const int CdcMin = 4 * 1024, CdcMax = 64 * 1024;
        const ulong MaskHard = 0x0003590703530000UL, MaskEasy = 0x0000d90003530000UL;   // FastCDC normalized masks (15 / 13 bits) around 16 KB
        const int CdcNormal = 16 * 1024;
        static readonly ulong[] Gear = MakeGear();

        // Reads the files now (the folder may be replaced soon), measures in the background.
        public static void Measure(string folder, string label)
        {
            Dictionary<string, byte[]> files = new Dictionary<string, byte[]>();
            try
            {
                foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                    files[Path.GetRelativePath(folder, file).Replace('\\', '/')] = File.ReadAllBytes(file);
            }
            catch (Exception ex) { Log("save diff: couldn't read " + folder + ": " + ex.Message); return; }
            Task.Run(() =>
            {
                try { lock (gate) Compare(files, label); }
                catch (Exception ex) { Log("save diff failed: " + ex.Message); }
            });
        }

        static void Compare(Dictionary<string, byte[]> files, string label)
        {
            Dictionary<string, FileInfo2> now = new Dictionary<string, FileInfo2>();
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== save diff " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + label + (previous == null ? " (first save, nothing to compare)" : ""));
            long total = 0, fixedSame = 0, cdcSame = 0, resBytes = 0, resSame = 0;
            int resCount = 0, resCountSame = 0;
            foreach (KeyValuePair<string, byte[]> f in files)
            {
                byte[] data = f.Value;
                FileInfo2 info = new FileInfo2 { Size = data.Length };
                FileInfo2? old = null;
                if (previous != null) previous.TryGetValue(f.Key, out old);

                long fs = 0;
                for (int pos = 0; pos < data.Length; pos += FixedSize)
                {
                    int len = Math.Min(FixedSize, data.Length - pos);
                    string h = Hash(data, pos, len);
                    info.Fixed.Add(h);
                    if (old != null && old.Fixed.Contains(h)) fs += len;
                }
                long cs = 0;
                int start = 0;
                while (start < data.Length)
                {
                    int len = CdcCut(data, start);
                    string h = Hash(data, start, len);
                    info.Cdc.Add(h);
                    if (old != null && old.Cdc.Contains(h)) cs += len;
                    start += len;
                }
                info.Resources = ReadDbpf(data);
                string res = "";
                if (info.Resources != null)
                {
                    int same = 0;
                    long sameBytes = 0, bytes = 0;
                    foreach (KeyValuePair<string, string> r in info.Resources)
                    {
                        long size = long.Parse(r.Value.Substring(r.Value.IndexOf(':') + 1));
                        bytes += size;
                        string? oldHash = null;
                        if (old != null && old.Resources != null && old.Resources.TryGetValue(r.Key, out oldHash) && oldHash == r.Value) { same++; sameBytes += size; }
                    }
                    resCount += info.Resources.Count; resCountSame += same; resBytes += bytes; resSame += sameBytes;
                    res = ", resources " + same + "/" + info.Resources.Count + " unchanged (" + Pct(sameBytes, bytes) + " of resource bytes)";
                }
                total += data.Length; fixedSame += fs; cdcSame += cs;
                if (previous != null)
                    sb.AppendLine("  " + f.Key + ": " + Kb(data.Length) + (old == null ? " NEW" : "") + ", fixed64k " + Pct(fs, data.Length)
                        + ", cdc16k " + Pct(cs, data.Length) + res);
                now[f.Key] = info;
            }
            if (previous != null)
            {
                sb.AppendLine("  TOTAL " + Kb(total) + ": reusable fixed64k " + Pct(fixedSame, total) + " (send " + Kb(total - fixedSame) + "), cdc16k "
                    + Pct(cdcSame, total) + " (send " + Kb(total - cdcSame) + "), DBPF resources " + resCountSame + "/" + resCount
                    + " unchanged (send " + Kb(resBytes - resSame) + " of " + Kb(resBytes) + ")");
            }
            else sb.AppendLine("  " + files.Count + " files, " + Kb(total));
            previous = now;
            Log(sb.ToString().TrimEnd());
        }

        // FastCDC cut point: no cut before CdcMin, the stricter mask up to the normal size, the easier one after, forced at CdcMax.
        static int CdcCut(byte[] d, int start)
        {
            int n = d.Length - start;
            if (n <= CdcMin) return n;
            int max = Math.Min(n, CdcMax), normal = Math.Min(n, CdcNormal);
            ulong fp = 0;
            int i = CdcMin;
            for (; i < normal; i++) { fp = (fp << 1) + Gear[d[start + i]]; if ((fp & MaskHard) == 0) return i; }
            for (; i < max; i++) { fp = (fp << 1) + Gear[d[start + i]]; if ((fp & MaskEasy) == 0) return i; }
            return max;
        }

        // DBPF 2.0 (TS3): header "DBPF", index entry count at 36, index position at 64. Index: a flags word; for each of the first
        // three fields (type, group, instance high) whose bit is set, one constant value; then per entry the non-constant fields
        // plus instance low, offset, file size (bit 31 = flag), memory size, compressed/committed. Null when it isn't one.
        static Dictionary<string, string>? ReadDbpf(byte[] d)
        {
            try
            {
                if (d.Length < 96 || d[0] != 'D' || d[1] != 'B' || d[2] != 'P' || d[3] != 'F' || BitConverter.ToInt32(d, 4) != 2) return null;
                int count = BitConverter.ToInt32(d, 36);
                int pos = BitConverter.ToInt32(d, 64);
                if (count < 0 || pos <= 0 || pos >= d.Length) return null;
                uint flags = BitConverter.ToUInt32(d, pos); pos += 4;
                uint[] constant = new uint[3];
                for (int b = 0; b < 3; b++) if ((flags & (1u << b)) != 0) { constant[b] = BitConverter.ToUInt32(d, pos); pos += 4; }
                Dictionary<string, string> res = new Dictionary<string, string>();
                for (int e = 0; e < count; e++)
                {
                    uint[] tgi = new uint[3];
                    for (int b = 0; b < 3; b++)
                        if ((flags & (1u << b)) != 0) tgi[b] = constant[b];
                        else { tgi[b] = BitConverter.ToUInt32(d, pos); pos += 4; }
                    uint instLo = BitConverter.ToUInt32(d, pos);
                    int offset = BitConverter.ToInt32(d, pos + 4);
                    int size = (int)(BitConverter.ToUInt32(d, pos + 8) & 0x7FFFFFFF);
                    pos += 20;   // instance low, offset, file size, memory size, compressed + committed
                    if (offset < 0 || size < 0 || offset + (long)size > d.Length) return null;
                    string key = tgi[0].ToString("X8") + ":" + tgi[1].ToString("X8") + ":" + tgi[2].ToString("X8") + instLo.ToString("X8");
                    res[key] = Hash(d, offset, size) + ":" + size;
                }
                return res;
            }
            catch { return null; }
        }

        static string Hash(byte[] d, int offset, int len)
        {
            return Convert.ToHexString(SHA1.HashData(new ReadOnlySpan<byte>(d, offset, len)));
        }

        static ulong[] MakeGear()
        {
            ulong[] g = new ulong[256];
            ulong x = 0x9E3779B97F4A7C15UL;
            for (int i = 0; i < 256; i++) { x ^= x << 13; x ^= x >> 7; x ^= x << 17; g[i] = x; }   // fixed seed: same cuts every run
            return g;
        }

        static string Pct(long part, long whole) { return whole == 0 ? "-" : (100.0 * part / whole).ToString("0.0") + "%"; }
        static string Kb(long bytes) { return (bytes / 1024).ToString("N0") + " KB"; }

        static void Log(string text)
        {
            Console.WriteLine(text);
            try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "save-diff.log"), text + Environment.NewLine); } catch { }
        }
    }
}
