using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TS3CoOp.Bridge
{
    internal class Program
    {
        // Must match Mailbox.cs in the mod
        static readonly byte[] Marker = Encoding.ASCII.GetBytes("TS3COOP!MAILBOX1");
        const int MailboxVersion = 3;
        const int VersionOffset = 16;
        const int CounterOffset = 20;
        const int CommandOffset = 24;
        const int LengthOffset = 28;
        const int SessionOffset = 32;
        const int HeaderSize = 36;   // everything up to and including the session ID
        const int TextOffset = 64;
        const int MaxText = 96;

        static void Main(string[] args)
        {
            // Every process the game could be running as. The right one is whichever has our mailbox.
            string[] names = { "TS3W", "TS3", "Sims3Launcher" };

            IntPtr game = IntPtr.Zero;
            long address = 0;
            foreach (string name in names)
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    IntPtr handle = Win32.OpenProcess(Win32.PROCESS_QUERY_INFORMATION | Win32.PROCESS_VM_READ
                        | Win32.PROCESS_VM_WRITE | Win32.PROCESS_VM_OPERATION, false, p.Id);
                    if (handle == IntPtr.Zero) continue;   // can't open this one, try the next

                    Console.WriteLine("Checking " + name + ".exe (pid " + p.Id + ")...");
                    address = FindMailbox(handle);
                    if (address != 0) { game = handle; break; }
                    Win32.CloseHandle(handle);             // no mailbox in here, let it go
                }
                if (game != IntPtr.Zero) break;
            }

            if (game == IntPtr.Zero) { Console.WriteLine("No running game with a mailbox found. Is a save loaded?"); return; }
            Console.WriteLine("Mailbox at 0x" + address.ToString("X8") + ". Press M to send a message (Ctrl+C to stop):");

            byte[] box = new byte[HeaderSize];
            int session = 0;
            while (true)
            {
                // Re-read the mailbox. If the marker is gone, the world was reloaded, so search again.
                // Re-read the mailbox. If the marker is gone, the world was reloaded, so search again.
                if (!Read(game, address, box) || !StartsWithMarker(box, 0))
                {
                    Console.WriteLine("Mailbox lost, rescanning...");
                    address = FindMailbox(game);
                    if (address == 0) Thread.Sleep(2000);
                    continue;   // always start over, so we read the new mailbox before using it
                }

                int current = BitConverter.ToInt32(box, SessionOffset);
                if (current != session)
                {
                    session = current;
                    Console.WriteLine("\nSession " + session.ToString("X8") + " (new world load)");
                }
                Console.Write("\rCounter: " + BitConverter.ToInt32(box, CounterOffset) + "      ");

                // Press M to type a message for the game
                if (Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.M)
                {
                    Console.Write("\nMessage: ");
                    string text = Console.ReadLine() ?? "";
                    SendMessage(game, address, text, BitConverter.ToInt32(box, CommandOffset));
                }
                Thread.Sleep(500);
            }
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
        static void SendMessage(IntPtr game, long address, string text, int lastCommand)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            if (bytes.Length > MaxText) Array.Resize(ref bytes, MaxText);

            Write(game, address + TextOffset, bytes);
            Write(game, address + LengthOffset, BitConverter.GetBytes(bytes.Length));
            Write(game, address + CommandOffset, BitConverter.GetBytes(lastCommand + 1));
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
    }
}