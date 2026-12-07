// S3SA writer ported from s3pi ScriptResource.cs, Copyright (C) 2009 Peter L Jones, GPLv3.
using System;
using System.IO;
using System.Text;

namespace TS3CoOp.Packer
{
    /// <summary>
    /// Wraps a DLL as an S3SA script resource, the way the game expects to load it.
    /// The DLL is split into 512-byte blocks and run through an XOR "encryption" keyed by a table.
    /// We write an all-zero table, like S3PE does, so the stored bytes end up being the DLL itself.
    /// </summary>
    public static class ScriptResource
    {
        public static byte[] Build(byte[] dll)
        {
            int blocks = (dll.Length + 511) / 512;
            byte[] table = new byte[blocks * 8];       // 8 table bytes per block, left at zero
            byte[] clear = new byte[blocks * 512];     // the DLL, zero-padded to whole blocks
            Array.Copy(dll, clear, dll.Length);

            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write((byte)2);                          // S3SA format version
            // Game version string. Written as length + UTF-16 by hand, because
            // BinaryWriter.Write(string) uses .NET's own format, which the game can't read.
            w.Write("0.0.0.32".Length);
            w.Write(Encoding.Unicode.GetBytes("0.0.0.32"));
            w.Write((uint)0x2BC4F79F);                 // unknown; copied from a package the game accepts
            w.Write(new byte[64]);                     // checksum field; the game doesn't verify it (tested)
            w.Write((ushort)blocks);
            w.Write(table);
            w.Write(Encrypt(clear, table));
            return ms.ToArray();
        }

        // s3pi's algorithm: each output byte decides where in the table the next key byte comes from.
        // With a zero table every key byte is 0, so this returns the input unchanged.
        public static byte[] Encrypt(byte[] clear, byte[] table)
        {
            ulong seed = 0;
            for (int i = 0; i < table.Length; i += 8) seed += BitConverter.ToUInt64(table, i);
            seed = (ulong)(table.Length - 1) & seed;

            byte[] output = new byte[clear.Length];
            for (int i = 0; i < clear.Length; i++)
            {
                output[i] = (byte)(clear[i] ^ table[seed]);
                seed = (seed + output[i]) % (ulong)table.Length;
            }
            return output;
        }
    }
}