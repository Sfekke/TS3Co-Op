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

        public const int Size = 312;
        public const int Version = 6;

        public const int VersionOffset = 16;
        public const int CounterOffset = 20;
        public const int CommandOffset = 24;
        public const int LengthOffset = 28;
        public const int SessionOffset = 32;
        public const int AckOffset = 36;        // the last command we showed, so the bridge knows it can send the next one

        // Game state, written by the mod: time, speed and pause.
        public const int StateSeqOffset = 40;   // goes up on every state write, written last
        public const int TicksLowOffset = 44;   // SimClock.CurrentTicks is a long, so it's split in two ints
        public const int TicksHighOffset = 48;
        public const int SpeedOffset = 52;      // 0 pause, 1 normal, 2 fast (3x), 3 faster (10x), 4 skip
        public const int FlagsOffset = 56;      // see the Flag constants below
        // 60-63 reserved

        public const int TextOffset = 64;
        public const int MaxText = 96;

        // What the host's game is doing, written by the bridge on a client. Seq is written last; 0 means "not following anyone".
        public const int FollowSeqOffset = 160;
        public const int FollowTicksLowOffset = 164;   // for clock correction later
        public const int FollowTicksHighOffset = 168;
        public const int FollowSpeedOffset = 172;

        // The name of the loaded save, written by the mod. Seq is written last.
        public const int SaveSeqOffset = 176;
        public const int SaveLengthOffset = 180;   // in characters
        public const int SaveTextOffset = 184;     // UTF-16, two bytes per character
        public const int MaxSaveChars = 64;
        private static int sSaveSeq = 0;

        public const int FlagClockPaused = 1;   // the player paused the clock
        public const int FlagGamePaused = 2;    // the game itself paused (a dialog, Edit Town, ...)
        public const int FlagSpeedLocked = 4;   // the game doesn't allow speed changes right now (CAS, options, ...)
        public const int FlagLiveMode = 8;      // we're in live mode, not build/buy/CAS

        private static int sStateSeq = 0;

        // Zero the mailbox so the bridge drops it. Called when leaving a world and before making a new one.
        public static void Retire()
        {
            if (Buffer != null)
                for (int i = 0; i < Buffer.Length; i++) Buffer[i] = 0;
        }

        public static void Init()
        {
            Retire();

            Buffer = new byte[Size];
            string marker = "TS3COOP!MAILBOX1";
            for (int i = 0; i < marker.Length; i++) Buffer[i] = (byte)marker[i];
            WriteInt(VersionOffset, Version);
            WriteInt(CounterOffset, 0);
            sStateSeq = 0;   // 0 means "no state yet", so the bridge never mistakes an empty mailbox for "paused at tick 0"
            sSaveSeq = 0;

            // New random ID for every world load. Local bookkeeping only, never used for security.
            WriteInt(SessionOffset, new Random().Next(1, int.MaxValue));
        }

        // Values first, sequence number last, so the bridge never acts on half an update.
        public static void WriteState(long ticks, int speed, int flags)
        {
            WriteInt(TicksLowOffset, (int)(ticks & 0xFFFFFFFF));
            WriteInt(TicksHighOffset, (int)(ticks >> 32));
            WriteInt(SpeedOffset, speed);
            WriteInt(FlagsOffset, flags);
            sStateSeq++;
            WriteInt(StateSeqOffset, sStateSeq);
        }

        // The name of the loaded save, for the bridge. Text first, then the length, and the sequence number last.
        public static void WriteSaveName(string name)
        {
            int length = name.Length < MaxSaveChars ? name.Length : MaxSaveChars;
            for (int i = 0; i < length; i++)
            {
                char c = name[i];
                Buffer[SaveTextOffset + i * 2] = (byte)c;              // low byte first, like WriteInt
                Buffer[SaveTextOffset + i * 2 + 1] = (byte)(c >> 8);
            }
            WriteInt(SaveLengthOffset, length);
            sSaveSeq++;
            WriteInt(SaveSeqOffset, sSaveSeq);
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