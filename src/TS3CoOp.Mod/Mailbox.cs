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

        public const int Size = 736;
        public const int Version = 7;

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
        public const int SyncModeOffset = 60;   // what the clock correction is doing on a client, written by the mod: see the Sync constants below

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

        // Outbox: an interaction our player's Sim started, written by the mod for the bridge. Seq is written last.
        public const int OutSeqOffset = 312;
        public const int OutAckOffset = 316;      // the bridge writes the last seq it took, so we know the slot is free
        public const int OutLengthOffset = 320;   // in characters
        public const int OutTextOffset = 324;     // ASCII, one byte per character

        // Inbox: an interaction the other player's Sim started, written by the bridge for the mod. Seq is written last.
        public const int InSeqOffset = 524;
        public const int InAckOffset = 528;       // the mod writes the last seq it took, so the bridge can send the next one
        public const int InLengthOffset = 532;    // in characters
        public const int InTextOffset = 536;      // ASCII
        public const int MaxActionText = 200;     // 536 + 200 = 736, the end of the mailbox

        // Interactions waiting for the outbox slot. Capped, so with no bridge running it can't grow forever.
        public const int MaxPendingActions = 32;
        private static System.Collections.Generic.List<string> sPendingActions = new System.Collections.Generic.List<string>();
        private static int sOutSeq = 0;
        private static int sLastInSeq = 0;

        // How many messages wait for the outbox slot. A few is normal; a long line means the bridge is slow or not running.
        public static int PendingCount { get { return sPendingActions.Count; } }

        public const int FlagClockPaused = 1;   // the player paused the clock
        public const int FlagGamePaused = 2;    // the game itself paused (a dialog, Edit Town, ...)
        public const int FlagSpeedLocked = 4;   // the game doesn't allow speed changes right now (CAS, options, ...)
        public const int FlagLiveMode = 8;      // we're in live mode, not build/buy/CAS
        public const int FlagAway = 16;         // not really playing right now: build/buy, CAS or a menu has stopped the clock. The speed we send is then the last real one.
        public const int FlagBuildBuy = 32;     // away, in build/buy
        public const int FlagCas = 64;          // away, in create-a-Sim (or dressing a Sim)

        // What the clock correction on a client is doing (stored at SyncModeOffset).
        public const int SyncInStep = 0;
        public const int SyncHolding = 1;       // we're ahead of the host: paused until it catches up
        public const int SyncCatchingUp = 2;    // we're behind the host: running faster than it
        public const int SyncTooFar = 3;        // too far apart to fix with speed, only reported
        public const int SyncHostAway = 4;      // the host is in build/buy/CAS and its clock is stopped, so we just keep running
        public const int SyncWeAway = 5;        // we're in build/buy/CAS ourselves

        private static int sStateSeq = 0;

        // Zero the mailbox so the bridge drops it. Called when leaving a world and before making a new one.
        public static void Retire()
        {
            if (Buffer != null)
                for (int i = 0; i < Buffer.Length; i++) Buffer[i] = 0;
            sPendingActions.Clear();   // anything not sent yet belongs to the old world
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
            sOutSeq = 0;
            sLastInSeq = 0;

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

        // Puts an interaction in line for the bridge. FlushActions writes it once the outbox slot is free.
        public static void QueueAction(string text)
        {
            if (text.Length > MaxActionText) return;   // too long to fit, and nothing we make is that long
            if (sPendingActions.Count >= MaxPendingActions) sPendingActions.RemoveAt(0);   // drop the oldest, it's stale anyway
            sPendingActions.Add(text);
        }

        // One slot, one message at a time: only write when the bridge has acked the previous one.
        public static void FlushActions()
        {
            if (Buffer == null || sPendingActions.Count == 0) return;
            if (ReadInt(OutAckOffset) != sOutSeq) return;   // the bridge hasn't taken the last one yet

            string text = sPendingActions[0];
            sPendingActions.RemoveAt(0);
            WriteAscii(OutTextOffset, text);
            WriteInt(OutLengthOffset, text.Length);
            sOutSeq++;
            WriteInt(OutSeqOffset, sOutSeq);   // last, so the bridge never reads half a message
        }

        // Returns the bridge's next interaction, or null if there's nothing new. Acks it right away.
        public static string TryReadAction()
        {
            if (Buffer == null) return null;
            int seq = ReadInt(InSeqOffset);
            if (seq == 0 || seq == sLastInSeq) return null;

            sLastInSeq = seq;
            int length = ReadInt(InLengthOffset);
            if (length < 0 || length > MaxActionText) length = 0;   // never trust what comes in from outside
            char[] chars = new char[length];
            for (int i = 0; i < length; i++) chars[i] = (char)Buffer[InTextOffset + i];
            WriteInt(InAckOffset, seq);   // tell the bridge the slot is free for the next one
            return new string(chars);
        }

        private static void WriteAscii(int offset, string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                Buffer[offset + i] = c < 128 ? (byte)c : (byte)'?';   // type names and action keys are plain ASCII
            }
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