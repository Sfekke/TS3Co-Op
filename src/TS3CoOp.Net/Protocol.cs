using System;
using System.IO;
using System.Text;

namespace TS3CoOp.Net
{
    public enum MessageType : byte
    {
        Hello = 1,
        Chat = 2,
        SaveRequest = 3,   // client to server: please send me the world
        SaveBegin = 4,     // server to client: the size of the zipped save in bytes, as text ("0" = no save)
        SaveChunk = 5,     // server to client: the next piece of the zipped save
        SaveEnd = 6,       // server to client: that was all of it
        State = 7,         // every player to the server: ticks (8 bytes), speed (1 byte), flags (1 byte). The server passes on only the clock's
        Action = 8,        // any player to everyone else: an interaction a Sim started, as ASCII text (format in Instantiator.cs)
        Authority = 9,     // server to each player: who the clock is. 1 byte (1 = it's you), then the name in UTF-8 ("" = nobody, time stands still)
        Control = 10,      // save transfer, as ASCII text. Server to bridges: HOLD|1/0, ASK|count|names|again, SAVE. HOUSEHOLD|id|name. Bridges to server: JOIN|yes/no/wait, SAVED|file, SAVEFAIL|why, RESYNC, LOADED, CLAIM|id|name
                           // new households: server to bridges HHFAIL|why (client); host to server HHDONE|player|id|name, HHFAIL|player|why
                           // leaving: server to bridges END|text (the host left, the session is over); bridge to server BYE|why (before it closes)
        HouseholdBegin = 11,   // a new household's file. Client to server: "size|lotId|funds|ext|name". Server to host: "size|player|lotId|funds|ext|name"
        HouseholdChunk = 12,   // the next piece of it
        HouseholdEnd = 13      // that was all of it
    }

    // Every message on the wire: [length: int32][type: byte][payload]. The length counts type + payload.
    public static class Protocol
    {
        public const int DefaultPort = 41300;
        public const int MaxMessageSize = 65536;   // 64 KB: room for a save piece, anything bigger is broken or hostile
        public const int ChunkSize = 32768;        // how much of the save goes into one message
        public const long MaxSaveSize = 1024L * 1024 * 1024;   // 1 GB, far bigger than any real save
        public const int MaxNameLength = 32;
        public const int MaxChatLength = 96;       // fits the mailbox text space
        public const int MaxActionLength = 200;    // fits the mailbox action space
        public const int MaxHouseholdSize = 64 * 1024 * 1024;   // 64 MB, a household export is a few MB at most

        public static void Write(Stream stream, MessageType type, string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            Write(stream, type, payload, payload.Length);
        }

        // Sends the first "count" bytes of payload.
        public static void Write(Stream stream, MessageType type, byte[] payload, int count)
        {
            if (count < 0 || count > payload.Length || 1 + count > MaxMessageSize)
                throw new ArgumentException("Message too big: " + count + " bytes");

            byte[] frame = new byte[4 + 1 + count];
            BitConverter.GetBytes(1 + count).CopyTo(frame, 0);
            frame[4] = (byte)type;
            Array.Copy(payload, 0, frame, 5, count);
            stream.Write(frame, 0, frame.Length);
        }

        // Text version: returns false when the other side closed the connection. Throws on anything malformed.
        public static bool TryRead(Stream stream, out MessageType type, out string text)
        {
            text = "";
            if (!TryRead(stream, out type, out byte[] payload)) return false;
            text = Encoding.UTF8.GetString(payload);
            return true;
        }

        // Byte version: the same, but gives you the raw payload.
        public static bool TryRead(Stream stream, out MessageType type, out byte[] payload)
        {
            type = 0;
            payload = Array.Empty<byte>();

            byte[] header = new byte[4];
            if (!ReadExactly(stream, header)) return false;

            int length = BitConverter.ToInt32(header, 0);
            if (length < 1 || length > MaxMessageSize)
                throw new InvalidDataException("Bad message length " + length);

            byte[] body = new byte[length];
            if (!ReadExactly(stream, body)) return false;

            type = (MessageType)body[0];
            payload = new byte[length - 1];
            Array.Copy(body, 1, payload, 0, length - 1);
            return true;
        }

        // Sends a whole file in pieces: begin ("size|header"), chunks, end. Locks "gate" per piece, so a chat line or a state
        // can slip in between (every message has its own frame, so that's fine).
        public static void WriteFile(Stream stream, object gate, MessageType begin, MessageType chunk, MessageType end, string header, byte[] data)
        {
            lock (gate) Write(stream, begin, data.Length + "|" + header);
            byte[] piece = new byte[ChunkSize];
            for (int at = 0; at < data.Length; at += ChunkSize)
            {
                int count = Math.Min(ChunkSize, data.Length - at);
                Array.Copy(data, at, piece, 0, count);
                lock (gate) Write(stream, chunk, piece, count);
            }
            lock (gate) Write(stream, end, "");
        }

        public const int StateSize = 10;

        public static void WriteState(Stream stream, long ticks, int speed, int flags)
        {
            byte[] payload = new byte[StateSize];
            BitConverter.GetBytes(ticks).CopyTo(payload, 0);
            payload[8] = (byte)speed;
            payload[9] = (byte)flags;
            Write(stream, MessageType.State, payload, payload.Length);
        }

        // False for anything that isn't a sane state, so a broken or hostile sender can't push garbage.
        public static bool TryParseState(byte[] payload, out long ticks, out int speed, out int flags)
        {
            ticks = 0; speed = 0; flags = 0;
            if (payload.Length != StateSize) return false;
            ticks = BitConverter.ToInt64(payload, 0);
            speed = payload[8];
            flags = payload[9];
            return ticks >= 0 && speed <= 4;
        }

        public static void WriteAuthority(Stream stream, string name, bool itsYou)
        {
            byte[] text = Encoding.UTF8.GetBytes(name);
            byte[] payload = new byte[1 + text.Length];
            payload[0] = (byte)(itsYou ? 1 : 0);
            text.CopyTo(payload, 1);
            Write(stream, MessageType.Authority, payload, payload.Length);
        }

        public static bool TryParseAuthority(byte[] payload, out string name, out bool itsYou)
        {
            name = ""; itsYou = false;
            if (payload.Length < 1 || payload.Length > 1 + MaxNameLength * 4) return false;
            itsYou = payload[0] == 1;
            name = Encoding.UTF8.GetString(payload, 1, payload.Length - 1);
            return true;
        }

        // TCP may deliver a message in pieces, so keep reading until we have all of it.
        static bool ReadExactly(Stream stream, byte[] buffer)
        {
            int got = 0;
            while (got < buffer.Length)
            {
                int n = stream.Read(buffer, got, buffer.Length - got);
                if (n == 0) return false;   // connection closed
                got += n;
            }
            return true;
        }
    }
}