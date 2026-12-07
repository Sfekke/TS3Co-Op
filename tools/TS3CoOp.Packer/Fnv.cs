using System.Text;
namespace TS3CoOp.Packer
{
    public static class Fnv
    {
        const ulong Offset64 = 0xCBF29CE484222325; // start value
        const ulong Prime64 = 0x00000100000001B3; // the FNV prime

        public static ulong Hash64(string name)
        {
            ulong hash = Offset64;
            foreach (byte b in Encoding.ASCII.GetBytes(name.ToLowerInvariant()))
            {
                hash *= Prime64;   // multiply first (overflow is fine and intended)
                hash ^= b;         // then mix in the byte
            }
            return hash;
        }
    }
}