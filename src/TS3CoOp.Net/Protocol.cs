using System;
using System.IO;
using System.Text;

namespace TS3CoOp.Net
{
    public enum MessageType : byte { Hello = 1, Chat = 2 }

    // Every message on the wire: [length: int32][type: byte][payload]. The length counts type + payload.
    public static class Protocol
    {
        public const int DefaultPort = 41300;
        public const int MaxMessageSize = 4096;   // anything bigger is a broken or hostile client
        public const int MaxNameLength = 32;
        public const int MaxChatLength = 96;      // fits the mailbox text space

        public static void Write(Stream stream, MessageType type, string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            byte[] frame = new byte[4 + 1 + payload.Length];
            BitConverter.GetBytes(1 + payload.Length).CopyTo(frame, 0);
            frame[4] = (byte)type;
            payload.CopyTo(frame, 5);
            stream.Write(frame, 0, frame.Length);
        }

        // Returns false when the other side closed the connection. Throws on anything malformed.
        public static bool TryRead(Stream stream, out MessageType type, out string text)
        {
            type = 0;
            text = "";

            byte[] header = new byte[4];
            if (!ReadExactly(stream, header)) return false;

            int length = BitConverter.ToInt32(header, 0);
            if (length < 1 || length > MaxMessageSize)
                throw new InvalidDataException("Bad message length " + length);

            byte[] body = new byte[length];
            if (!ReadExactly(stream, body)) return false;

            type = (MessageType)body[0];
            text = Encoding.UTF8.GetString(body, 1, length - 1);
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