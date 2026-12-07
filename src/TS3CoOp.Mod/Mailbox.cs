using System;

namespace TS3CoOp
{
    /// <summary>
    /// A small block of memory the external bridge can find and read.
    /// The game has no networking, so this is how the mod talks to the outside world.
    /// </summary>
    public static class Mailbox
    {
        // Static, so it lives as long as the game runs and isn't garbage collected.
        public static byte[] Buffer;

        public const int Size = 160;
        public const int Version = 3;

        public const int VersionOffset = 16;
        public const int CounterOffset = 20;
        public const int CommandOffset = 24;
        public const int LengthOffset = 28;
        public const int SessionOffset = 32;
        public const int AckOffset = 36;       // the last command we showed, so the bridge knows it can send the next one
        // 40-63 reserved for later header fields
        public const int TextOffset = 64;
        public const int MaxText = 96;

        public static void Init()
        {
            // A previous world left its mailbox behind. Wipe it so the bridge can't latch onto it.
            if (Buffer != null)
                for (int i = 0; i < Buffer.Length; i++) Buffer[i] = 0;

            Buffer = new byte[Size];
            string marker = "TS3COOP!MAILBOX1";
            for (int i = 0; i < marker.Length; i++) Buffer[i] = (byte)marker[i];
            WriteInt(VersionOffset, Version);
            WriteInt(CounterOffset, 0);

            // New random ID for every world load. Local bookkeeping only, never used for security.
            WriteInt(SessionOffset, new Random().Next(1, int.MaxValue));
        }

        // Zero the mailbox so the bridge drops it. Called when leaving a world and before making a new one.
        public static void Retire()
        {
            if (Buffer != null)
                for (int i = 0; i < Buffer.Length; i++) Buffer[i] = 0;
        }

        public static int ReadInt(int offset)
        {
            return Buffer[offset] | (Buffer[offset + 1] << 8) | (Buffer[offset + 2] << 16) | (Buffer[offset + 3] << 24);
        }

        public static string ReadText(int length)
        {
            char[] chars = new char[length];
            for (int i = 0; i < length; i++) chars[i] = (char)Buffer[TextOffset + i];
            return new string(chars);
        }

        // Writes an int as 4 bytes, least significant byte first (how x86 stores it).
        public static void WriteInt(int offset, int value)
        {
            Buffer[offset] = (byte)value;
            Buffer[offset + 1] = (byte)(value >> 8);
            Buffer[offset + 2] = (byte)(value >> 16);
            Buffer[offset + 3] = (byte)(value >> 24);
        }
    }
}