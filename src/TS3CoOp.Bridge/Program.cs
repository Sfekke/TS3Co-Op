using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using TS3CoOp.Net;

namespace TS3CoOp.Bridge
{
    internal class Program
    {
        // Must match Mailbox.cs in the mod
        static readonly byte[] Marker = Encoding.ASCII.GetBytes("TS3COOP!MAILBOX1");
        const int MailboxVersion = 7;
        const int VersionOffset = 16;
        const int CounterOffset = 20;
        const int CommandOffset = 24;
        const int LengthOffset = 28;
        const int SessionOffset = 32;
        const int AckOffset = 36;         // the mod writes the last command it showed here
        const int StateSeqOffset = 40;    // game state, written by the mod
        const int TicksLowOffset = 44;
        const int TicksHighOffset = 48;
        const int SpeedOffset = 52;
        const int FlagsOffset = 56;
        const int HeaderSize = 64;        // everything before the text
        const int TextOffset = 64;
        const int MaxText = 96;
        const int FlagClockPaused = 1;
        const int FlagGamePaused = 2;
        const int FlagAway = 16;              // the game is in build/buy, CAS or a menu: its clock is stopped
        const int FlagBuildBuy = 32;
        const int FlagCas = 64;
        const int SyncModeOffset = 60;        // what the mod's clock correction is doing, written by the mod
        const double TicksPerSimMinute = 37.5;
        const int FollowSeqOffset = 160;      // what the host's game is doing, written by us for the mod
        const int FollowTicksLowOffset = 164;
        const int FollowTicksHighOffset = 168;
        const int FollowSpeedOffset = 172;
        const int SaveSeqOffset = 176;        // the loaded save's name, written by the mod
        const int SaveLengthOffset = 180;     // in characters
        const int SaveTextOffset = 184;       // UTF-16
        const int MaxSaveChars = 64;
        const int OutSeqOffset = 312;         // outbox: an interaction our player started, written by the mod
        const int OutAckOffset = 316;         // we write the last outbox seq we took
        const int OutLengthOffset = 320;
        const int OutTextOffset = 324;        // ASCII
        const int InSeqOffset = 524;          // inbox: an interaction the other player started, written by us for the mod
        const int InAckOffset = 528;          // the mod writes the last inbox seq it took
        const int InLengthOffset = 532;
        const int InTextOffset = 536;         // ASCII
        const int MaxActionText = 200;
        const int MailboxSize = 736;          // the whole mailbox

        // Messages waiting to go into the game. The network thread adds them, the main loop delivers them.
        static readonly ConcurrentQueue<string> inbox = new ConcurrentQueue<string>();

        // Interactions from the other player, waiting for the mailbox's inbox slot. Same idea as the chat inbox.
        static readonly ConcurrentQueue<string> actionInbox = new ConcurrentQueue<string>();

        // The last state the host sent us. The network thread swaps in a whole new one, so we never see half an update.
        record HostState(long Ticks, int Speed, int Flags);
        static volatile HostState? hostState;

        static void Main(string[] args)
        {
            string? server = GetArg(args, "--server");   // "host" or "host:port"; leave it out to play offline
            string name = GetArg(args, "--name") ?? Environment.UserName;
            bool isHost = Array.IndexOf(args, "--host") >= 0;   // this game is the one everyone else follows

            NetworkStream? net = null;
            if (server != null)
            {
                net = Connect(server, name);
                if (net == null) return;
            }

            // Every process the game could be running as. The right one is whichever has our mailbox.
            string[] names = { "TS3W", "TS3", "Sims3Launcher" };

            IntPtr game = IntPtr.Zero;
            long address = 0;
            foreach (string processName in names)
            {
                foreach (Process p in Process.GetProcessesByName(processName))
                {
                    IntPtr handle = Win32.OpenProcess(Win32.PROCESS_QUERY_INFORMATION | Win32.PROCESS_VM_READ
                        | Win32.PROCESS_VM_WRITE | Win32.PROCESS_VM_OPERATION, false, p.Id);
                    if (handle == IntPtr.Zero) continue;   // can't open this one, try the next

                    Console.WriteLine("Checking " + processName + ".exe (pid " + p.Id + ")...");
                    address = FindMailbox(handle);
                    if (address != 0) { game = handle; break; }
                    Win32.CloseHandle(handle);             // no mailbox in here, let it go
                }
                if (game != IntPtr.Zero) break;
            }

            if (game == IntPtr.Zero) { Console.WriteLine("No running game with a mailbox found. Is a save loaded?"); return; }
            Console.WriteLine("Mailbox at 0x" + address.ToString("X8") + ". Press M to chat (Ctrl+C to stop):");

            byte[] box = new byte[MailboxSize];
            int session = 0;
            int lastSent = 0;   // the command number we last wrote into the mailbox
            int lastSeq = 0;    // the last game state we sent to the server
            int lastSaveSeq = 0;   // the last save name we showed
            int followSeq = 0;  // goes up every time we tell the mod what to follow
            HostState? lastFollowed = null;   // the last host state we passed on
            int lastOutSeq = 0;   // the last outbox message we took from the mod
            int lastActionSent = 0;   // the last inbox number we wrote into the mailbox
            long lastStatusAt = 0;    // when we last redrew the status line
            string lastLogged = "";   // the last state we wrote to the crash log, so we only log changes
            while (true)
            {
                // Re-read the mailbox. If the marker is gone, the world was reloaded, so search again.
                if (!Read(game, address, box) || !StartsWithMarker(box, 0))
                {
                    Log("Mailbox lost, rescanning... (if the game just closed, the lines above are what happened before)");
                    address = FindMailbox(game);
                    if (address == 0) Thread.Sleep(2000);
                    continue;   // always start over, so we read the new mailbox before using it
                }

                int current = BitConverter.ToInt32(box, SessionOffset);
                if (current != session)
                {
                    session = current;
                    lastSent = BitConverter.ToInt32(box, CommandOffset);   // a new mailbox starts its own count
                    lastSaveSeq = 0;                                        // and its own save name count
                    lastOutSeq = BitConverter.ToInt32(box, OutAckOffset);    // anything already acked was sent before
                    lastActionSent = BitConverter.ToInt32(box, InSeqOffset);
                    Console.WriteLine("\nSession " + session.ToString("X8") + " (new world load)");
                }
                // The game's state: the time is split over two ints, low half first.
                long ticks = (long)BitConverter.ToUInt32(box, TicksLowOffset) | ((long)BitConverter.ToInt32(box, TicksHighOffset) << 32);
                int speed = BitConverter.ToInt32(box, SpeedOffset);
                int flags = BitConverter.ToInt32(box, FlagsOffset);
                int seq = BitConverter.ToInt32(box, StateSeqOffset);

                // The mod tells us which save is loaded. Show it whenever it changes.
                int saveSeq = BitConverter.ToInt32(box, SaveSeqOffset);
                if (saveSeq != 0 && saveSeq != lastSaveSeq)
                {
                    lastSaveSeq = saveSeq;
                    Console.WriteLine("\nSave: " + ReadSaveName(box));
                }

                // The host sends every new state. Seq 0 means the mod hasn't written one yet.
                if (isHost && net != null && seq != 0 && seq != lastSeq)
                {
                    lastSeq = seq;
                    try { Protocol.WriteState(net, ticks, speed, flags); }
                    catch (Exception e) { Console.WriteLine("\nCan't send the state: " + e.Message); net = null; }
                }

                int syncMode = BitConverter.ToInt32(box, SyncModeOffset);   // what the mod's clock correction is doing
                string status = "Me: " + FormatTicks(ticks) + " " + SpeedName(speed) + Paused(flags) + AwayText(flags);
                HostState? host = hostState;

                // On a client, pass every new host state to the mod, so our game follows the host.
                // ReferenceEquals: every message is a new object, so even an identical state gets sent again.
                // That way, if a player unpauses on their own, the host's pause wins again within a fraction of a second.
                if (!isHost && host != null && !ReferenceEquals(host, lastFollowed))
                {
                    lastFollowed = host;
                    followSeq++;
                    SendFollow(game, address, host.Ticks, host.Speed, host.Flags, followSeq);
                }
                if (host != null)
                {
                    status += "  Host: " + FormatTicks(host.Ticks) + " " + SpeedName(host.Speed) + Paused(host.Flags) + AwayText(host.Flags);
                    if (!isHost) status += "  " + DriftText(ticks, host, flags, syncMode);
                }
                // Crash log (clients): a new line, with the real time, whenever our speed, the correction or the host's state changes.
                // Unlike the status line these stay in the window, so after a crash we can read what happened just before.
                if (!isHost && host != null)
                {
                    string state = "me " + SpeedName(speed) + AwayText(flags) + " sync " + SyncName(syncMode)
                        + " | host " + SpeedName(host.Speed) + AwayText(host.Flags);
                    if (state != lastLogged)
                    {
                        lastLogged = state;
                        Log(state + " | " + DriftText(ticks, host, flags, syncMode) + " | me " + FormatTicks(ticks) + ", host " + FormatTicks(host.Ticks));
                    }
                }

                // We look at the mailbox many times a second now, but the console can't keep up with that, so redraw ten times a second.
                if (Environment.TickCount64 - lastStatusAt >= 100)
                {
                    lastStatusAt = Environment.TickCount64;
                    Console.Write("\r" + status + "  #" + seq + "                    ");
                }
                // Deliver the next waiting message, but only once the mod has shown the previous one.
                if (BitConverter.ToInt32(box, AckOffset) == lastSent && inbox.TryDequeue(out string? line))
                {
                    lastSent++;
                    SendMessage(game, address, line, lastSent);
                }

                // The mod has a new interaction for the other player: send it, then ack so the mod can write the next one.
                int outSeq = BitConverter.ToInt32(box, OutSeqOffset);
                if (outSeq != 0 && outSeq != lastOutSeq)
                {
                    lastOutSeq = outSeq;
                    string action = ReadAction(box);
                    if (net != null && action.Length > 0)
                    {
                        try { Protocol.Write(net, MessageType.Action, action); Console.WriteLine("\nSent: " + action); }
                        catch (Exception e) { Console.WriteLine("\nCan't send the action: " + e.Message); net = null; }
                    }
                    else Console.WriteLine("\nOffline, not sent: " + action);
                    Write(game, address + OutAckOffset, BitConverter.GetBytes(outSeq));
                }

                // Deliver the next interaction from the other player, but only once the mod has taken the previous one.
                if (BitConverter.ToInt32(box, InAckOffset) == lastActionSent && actionInbox.TryDequeue(out string? incoming))
                {
                    lastActionSent++;
                    SendAction(game, address, incoming, lastActionSent);
                    Log("To the mod: " + incoming);
                }

                // M to chat. 0-3 is a test: pretend the host switched to pause, 1x, 3x or 10x.
                if (Console.KeyAvailable)
                {
                    ConsoleKeyInfo key = Console.ReadKey(true);
                    if (key.Key == ConsoleKey.M)
                    {
                        Console.Write("\nMessage: ");
                        string text = Console.ReadLine() ?? "";
                        if (net != null) Protocol.Write(net, MessageType.Chat, text);   // to everyone else
                        else inbox.Enqueue(text);                                       // offline: into our own game
                    }
                    else if (key.KeyChar >= '0' && key.KeyChar <= '3')
                    {
                        int testSpeed = key.KeyChar - '0';
                        followSeq++;
                        SendFollow(game, address, ticks, testSpeed, 0, followSeq);
                        Console.WriteLine("\nTest: following " + SpeedName(testSpeed));
                    }
                }
                Thread.Sleep(10);   // Windows rounds this to about 15 ms. Reading 736 bytes from the game should be doable
            }
        }

        // Connects to the server and says hello. Returns null if it can't connect.
        static NetworkStream? Connect(string server, string name)
        {
            string host = server;
            int port = Protocol.DefaultPort;
            int colon = server.LastIndexOf(':');
            if (colon > 0 && int.TryParse(server.Substring(colon + 1), out int parsed))
            {
                host = server.Substring(0, colon);
                port = parsed;
            }

            try
            {
                TcpClient tcp = new TcpClient(host, port);
                tcp.NoDelay = true;   // send small messages right away, instead of letting Windows batch them
                NetworkStream stream = tcp.GetStream();
                Protocol.Write(stream, MessageType.Hello, name);
                Console.WriteLine("Connected to " + host + ":" + port + " as " + name);
                new Thread(() => Listen(stream)) { IsBackground = true }.Start();
                return stream;
            }
            catch (Exception e)
            {
                Console.WriteLine("Can't connect to " + server + ": " + e.Message);
                return null;
            }
        }

        // Runs on its own thread: everything the server sends goes into the queue for the game.
        static void Listen(NetworkStream stream)
        {
            try
            {
                while (Protocol.TryRead(stream, out MessageType type, out byte[] payload))
                {
                    if (type == MessageType.Chat)
                    {
                        string text = Encoding.UTF8.GetString(payload);
                        Console.WriteLine("\n" + text);
                        inbox.Enqueue(text);
                    }
                    else if (type == MessageType.Action)
                    {
                        string action = Encoding.ASCII.GetString(payload);
                        Console.WriteLine("\nReceived: " + action);
                        actionInbox.Enqueue(action);
                    }
                    else if (type == MessageType.State && Protocol.TryParseState(payload, out long ticks, out int speed, out int flags))
                    {
                        hostState = new HostState(ticks, speed, flags);
                    }
                }
            }
            catch (Exception e)
            {
                Console.WriteLine("\nConnection error: " + e.Message);
            }
            Console.WriteLine("\nDisconnected from the server.");
        }

        // Walk through the game's memory one region at a time and search the readable ones.
        static long FindMailbox(IntPtr game)
        {
            long address = 0;
            Win32.MEMORY_BASIC_INFORMATION info;
            while (Win32.VirtualQueryEx(game, (IntPtr)address, out info, (IntPtr)Marshal.SizeOf(typeof(Win32.MEMORY_BASIC_INFORMATION))) != IntPtr.Zero)
            {
                long size = (long)info.RegionSize;
                bool readable = info.State == Win32.MEM_COMMIT
                    && (info.Protect & (Win32.PAGE_READWRITE | Win32.PAGE_EXECUTE_READWRITE)) != 0
                    && (info.Protect & Win32.PAGE_GUARD) == 0;

                if (readable)
                {
                    byte[] region = new byte[size];
                    if (Read(game, address, region))
                    {
                        for (int i = 0; i + 24 <= region.Length; i++)
                        {
                            if (StartsWithMarker(region, i) && BitConverter.ToInt32(region, i + VersionOffset) == MailboxVersion)
                                return address + i;
                        }
                    }
                }
                address += size; // on to the next region
            }
            return 0;
        }

        // Text first, then the length, then the command number last, so the mod never sees half a message.
        static void SendMessage(IntPtr game, long address, string text, int command)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);   // the mailbox is ASCII, so letters like å become ?
            if (bytes.Length > MaxText) Array.Resize(ref bytes, MaxText);

            Write(game, address + TextOffset, bytes);
            Write(game, address + LengthOffset, BitConverter.GetBytes(bytes.Length));
            Write(game, address + CommandOffset, BitConverter.GetBytes(command));
        }

        // 37.5 game ticks make one sim minute.
        // Tells the mod what the host's game is doing. Seq last, so the mod never acts on half an update.
        // The host's flags ride along in the second byte of the speed number: speed | flags << 8.
        static void SendFollow(IntPtr game, long address, long ticks, int speed, int flags, int seq)
        {
            Write(game, address + FollowTicksLowOffset, BitConverter.GetBytes((int)(ticks & 0xFFFFFFFF)));
            Write(game, address + FollowTicksHighOffset, BitConverter.GetBytes((int)(ticks >> 32)));
            Write(game, address + FollowSpeedOffset, BitConverter.GetBytes(speed | (flags << 8)));
            Write(game, address + FollowSeqOffset, BitConverter.GetBytes(seq));
        }

        // Text first, then the length, then the number last, so the mod never sees half a message.
        static void SendAction(IntPtr game, long address, string text, int seq)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            if (bytes.Length > MaxActionText) Array.Resize(ref bytes, MaxActionText);   // the server already caps it, this is just in case

            Write(game, address + InTextOffset, bytes);
            Write(game, address + InLengthOffset, BitConverter.GetBytes(bytes.Length));
            Write(game, address + InSeqOffset, BitConverter.GetBytes(seq));
        }

        static string ReadAction(byte[] box)
        {
            int length = BitConverter.ToInt32(box, OutLengthOffset);
            if (length < 0 || length > MaxActionText) return "";   // never trust what comes in from outside
            return Encoding.ASCII.GetString(box, OutTextOffset, length);
        }

        static string ReadSaveName(byte[] box)
        {
            int length = BitConverter.ToInt32(box, SaveLengthOffset);
            if (length < 0 || length > MaxSaveChars) return "?";   // never trust what comes in from outside
            return length == 0 ? "(none)" : Encoding.Unicode.GetString(box, SaveTextOffset, length * 2);
        }

        static string FormatTicks(long ticks)
        {
            long minutes = (long)(ticks / 37.5);
            return "day " + (minutes / 1440) + " " + (minutes / 60 % 24).ToString("00") + ":" + (minutes % 60).ToString("00");
        }

        static string Paused(int flags)
        {
            string text = (flags & FlagClockPaused) != 0 ? " paused" : "";
            if ((flags & FlagGamePaused) != 0) text += " (game paused)";
            return text;
        }

        // A line that stays: the real time (to the millisecond), then the text.
        static void Log(string text)
        {
            Console.WriteLine("\n" + DateTime.Now.ToString("HH:mm:ss.fff") + "  " + text);
        }

        static string SyncName(int syncMode)
        {
            switch (syncMode)
            {
                case 0: return "in step";
                case 1: return "holding";
                case 2: return "catching up";
                case 3: return "too far";
                case 4: return "host away";
                case 5: return "we're away";
                default: return "?" + syncMode;
            }
        }

        // " [away: build/buy]" when that game's clock is stopped by build/buy, CAS or a menu.
        static string AwayText(int flags)
        {
            if ((flags & FlagAway) == 0) return "";
            if ((flags & FlagBuildBuy) != 0) return " [away: build/buy]";
            if ((flags & FlagCas) != 0) return " [away: CAS]";
            return " [away: menu]";
        }

        // How far we are from the host in sim minutes, and what the mod is doing about it. Only a client has a drift.
        static string DriftText(long ticks, HostState host, int flags, int syncMode)
        {
            if ((host.Flags & FlagAway) != 0) return "drift n/a";
            double minutes = (ticks - host.Ticks) / TicksPerSimMinute;
            string text = "drift " + minutes.ToString("+0.0;-0.0;0.0", System.Globalization.CultureInfo.InvariantCulture) + " min";
            if ((flags & FlagAway) != 0 || syncMode == 5) return text + " [we're away]";
            if (syncMode == 1) return text + " [holding]";
            if (syncMode == 2) return text + " [catching up]";
            if (syncMode == 3) return text + " [too far]";
            return text;
        }

        static string SpeedName(int speed)
        {
            string[] names = { "pause", "1x", "3x", "10x", "skip" };
            return speed >= 0 && speed < names.Length ? names[speed] : "?";   // never trust a number from outside
        }
        static bool StartsWithMarker(byte[] data, int at)
        {
            for (int i = 0; i < Marker.Length; i++)
                if (data[at + i] != Marker[i]) return false;
            return true;
        }

        static bool Read(IntPtr game, long address, byte[] into)
        {
            IntPtr read;
            return Win32.ReadProcessMemory(game, (IntPtr)address, into, (IntPtr)into.Length, out read)
                && (long)read == into.Length;
        }

        static bool Write(IntPtr game, long address, byte[] data)
        {
            IntPtr written;
            return Win32.WriteProcessMemory(game, (IntPtr)address, data, (IntPtr)data.Length, out written);
        }

        // Finds "--name value" in the arguments, or null if it isn't there.
        static string? GetArg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == name) return args[i + 1];
            return null;
        }
    }
}