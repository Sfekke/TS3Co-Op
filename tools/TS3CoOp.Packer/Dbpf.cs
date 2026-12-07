using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TS3CoOp.Packer
{
    /// <summary>One entry in a package: its type/group/instance key plus the raw bytes.</summary>
    public class DbpfResource
    {
        public uint Type; public uint Group; public ulong Instance; public byte[] Data;
        public DbpfResource(uint type, uint group, ulong instance, byte[] data)
        { Type = type; Group = group; Instance = instance; Data = data; }
    }

    /// <summary>
    /// Writes a TS3 package (DBPF 2.0): header, then the resources, then an index of where they are.
    /// Nothing is compressed; the game reads uncompressed packages just fine.
    /// </summary>
    public static class DbpfWriter
    {
        public static void Write(string path, IList<DbpfResource> resources)
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var w = new BinaryWriter(fs))
            {
                // The header needs the index position and size, which we only know at the end,
                // so reserve the space now and come back to fill it in.
                w.Write(new byte[96]);

                var offsets = new uint[resources.Count];
                for (int i = 0; i < resources.Count; i++)
                {
                    offsets[i] = (uint)fs.Position;
                    w.Write(resources[i].Data);
                }

                uint indexPosition = (uint)fs.Position;
                w.Write((uint)0); // index type 0 = every entry stores all its own fields
                for (int i = 0; i < resources.Count; i++)
                {
                    DbpfResource r = resources[i];
                    w.Write(r.Type);
                    w.Write(r.Group);
                    // TS3 stores the 64-bit instance as two halves, high half first.
                    w.Write((uint)(r.Instance >> 32));
                    w.Write((uint)(r.Instance & 0xFFFFFFFF));
                    w.Write(offsets[i]);
                    // The top bit is always set on the size in TS3 packages; S3PE and the game expect it.
                    w.Write((uint)r.Data.Length | 0x80000000);
                    w.Write((uint)r.Data.Length);  // uncompressed size, same as above since we don't compress
                    w.Write((ushort)0);            // not compressed
                    w.Write((ushort)1);            // unknown, but always 1 in EA's packages
                }
                uint indexSize = (uint)fs.Position - indexPosition;

                fs.Position = 0;
                w.Write(Encoding.ASCII.GetBytes("DBPF"));
                w.Write(2); w.Write(0);                                   // format version 2.0
                fs.Position = 36; w.Write(resources.Count); w.Write(0); w.Write(indexSize);
                fs.Position = 60; w.Write(3); w.Write(indexPosition);     // index version 3, then where it starts
            }
        }
    }
}